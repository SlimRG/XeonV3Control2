using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using XeonV3Control.App.Hardware;

// Reads the S3 resume stage page armed by TurboUnlockDxe. The DXE driver
// publishes the ACPI NVS page address in the XV3S3Diag variable; the resume
// PEIM records its stage there. Both are read back here after wake-up.
internal static class S3DiagReader
{
    internal const string VariableName = "XV3S3Diag";
    internal const string VariableGuid = "{7B2C4E19-5D83-4A6F-9127-D46E385BA0C7}";

    private const int PageWordCount = 256;
    private const int StageOffset = 8;
    private const int FailOffset = 9;
    private const int DetailOffset = 10;
    private const int TokenOffset = 128;
    private const int PageSize = 4096;
    private const ulong DiagnosticAddress = 0x7AA66000UL;
    private const int ErrorEnvironmentVariableNotFound = 203;
    private const int ErrorPrivilegeNotHeld = 1314;
    private const int ErrorNotAllAssigned = 1300;
    private const string Magic = "XV3SDIAG";

    private static readonly Dictionary<byte, string> StageNames = new()
    {
        [0xA0] = "resume",
        [0xA1] = "settings",
        [0xA2] = "packages",
        [0xA3] = "probed",
        [0xA4] = "previous",
        [0xA5] = "applied",
        [0xAF] = "done",
    };

    private static readonly Dictionary<byte, string> FailNames = new()
    {
        [0xB1] = "settings",
        [0xB2] = "packages",
        [0xB3] = "probe",
        [0xB4] = "select",
        [0xB5] = "previous",
        [0xB6] = "apply",
    };

    internal readonly record struct S3DiagTarget(ulong Address, ulong Token);

    internal static S3DiagTarget Prepare()
    {
        (ulong address, ulong token) = ReadVariablePointer();
        int pageBytes = PageWordCount * 4;
        if (address != DiagnosticAddress || !IsReadableRam(address, pageBytes) ||
            !IsLoaderReserved(address, pageBytes) || !IsSratMemory(address, pageBytes))
        {
            throw new InvalidDataException(
                string.Create(CultureInfo.InvariantCulture,
                    $"XV3S3Diag address 0x{address:X} is not the reserved diagnostic buffer in firmware-reserved DRAM."));
        }
        return new S3DiagTarget(address, token);
    }

    internal static S3DiagReading Read(ThrottleStopDriver driver) => Read(driver, Prepare());

    internal static S3DiagReading Read(ThrottleStopDriver driver, S3DiagTarget target)
    {
        ulong address = target.Address;
        ulong token = target.Token;
        int pageBytes = PageWordCount * 4;
        byte[] page = new byte[pageBytes];
        for (int word = 0; word < PageWordCount; ++word)
        {
            uint value = driver.ReadPhysicalDword(address + (uint)(word * 4));
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(word * 4), value);
        }

        if (Encoding.ASCII.GetString(page, 0, Magic.Length) != Magic)
        {
            throw new InvalidDataException(
                string.Create(CultureInfo.InvariantCulture,
                    $"XV3S3Diag page 0x{address:X} has no diagnostic magic."));
        }
        ulong pageToken = BinaryPrimitives.ReadUInt64LittleEndian(page.AsSpan(TokenOffset));
        if (pageToken != token)
        {
            throw new InvalidDataException(
                string.Create(CultureInfo.InvariantCulture,
                    $"XV3S3Diag page 0x{address:X} token 0x{pageToken:X16} != 0x{token:X16}."));
        }

        byte stage = page[StageOffset];
        byte fail = page[FailOffset];
        // Fixed trace slots (see TurboS3Pei DiagTrace): value/completion/OC_LOCK.
        string trace = string.Join(" ", new[] { 16, 24, 32, 40, 48, 56 }.Select(slot =>
            $"0x{slot:X2}=0x{BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(slot)):X8}/" +
            $"{page[slot + 4]:X2}/{(page[slot + 5] != 0 ? 1 : 0)}"));
        return new S3DiagReading(
            string.Create(CultureInfo.InvariantCulture, $"0x{address:X}"),
            Encoding.ASCII.GetString(page, 0, Magic.Length) == Magic,
            Name(StageNames, stage),
            fail == 0 ? null : Name(FailNames, fail),
            fail == 0 ? null : page[DetailOffset],
            trace,
            ReadS3Tables(),
            Convert.ToHexString(page));
    }

    // Mailbox and uncore rows of the S3 restore tables, dumped by the DXE driver.
    private static string[] ReadS3Tables()
    {
        byte[] buffer = new byte[800];
        uint length = GetFirmwareEnvironmentVariable(
            "XV3S3Tables", "{9C41A7E2-3B6D-4F58-8E21-7AC4550D9136}", buffer, (uint)buffer.Length);
        if (length == 0) return [$"<missing {Marshal.GetLastWin32Error()}>"];
        if (length < 8) return [$"<short {length}>"];
        int count = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(buffer), 32u);
        List<string> rows = Enumerable.Range(0, count).Select(n =>
        {
            ReadOnlySpan<byte> entry = buffer.AsSpan(8 + n * 24, 24);
            return $"T{BinaryPrimitives.ReadUInt32LittleEndian(entry)}:" +
                $"0x{BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]):X3}:" +
                $"b{entry[8]}/{entry[9]}=0x{BinaryPrimitives.ReadUInt64LittleEndian(entry[16..]):X16}";
        }).ToList();
        if (length >= 800)
        {
            // Effective inputs the driver saw: Setup mode and SA, profile SA per socket.
            rows.Add($"setup mode={BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(776))} " +
                $"sa={BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(780))} " +
                $"profileSa=[{string.Join(",", Enumerable.Range(0, 4).Select(s =>
                    BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(784 + s * 4))))}]");
        }
        return rows.ToArray();
    }

    internal static FanSensorsReading ReadFanSensors()
    {
        EnableEnvironmentPrivilege();
        byte[] buffer = new byte[20];
        uint length = GetFirmwareEnvironmentVariable(
            "XV3FanSensors", "{2F6A1D83-4C57-4E8B-A914-7E6235D8B190}", buffer, (uint)buffer.Length);
        if (length == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (length != buffer.Length)
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"XV3FanSensors size {length} != 20."));
        return new FanSensorsReading(
            BinaryPrimitives.ReadUInt32LittleEndian(buffer),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4)),
            (sbyte)buffer[8], (sbyte)buffer[9], (sbyte)buffer[10], buffer[11] != 0,
            BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(12)),
            BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(14)),
            BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(16)),
            BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(18)));
    }

    private static string Name(IReadOnlyDictionary<byte, string> names, byte code) =>
        names.TryGetValue(code, out string? name)
            ? name
            : string.Create(CultureInfo.InvariantCulture, $"0x{code:X2}");

    private static bool IsReadableRam(ulong address, int length)
    {
        byte[]? table = ReadSmbiosTable();
        if (table is null || length <= 0) return false;
        // Validate the complete SMBIOS table and resolve Type 20 -> Type 19 -> Type 16
        // before trusting any physical range as system DRAM.
        var handles = new HashSet<ushort>();
        var memoryArrays = new Dictionary<ushort, byte>();
        var memoryDevices = new HashSet<ushort>();
        var mappedArrays = new Dictionary<ushort, (ushort ArrayHandle, ulong Start, ulong EndExclusive)>();
        var deviceRanges = new List<(ushort MappedArrayHandle, ushort DeviceHandle, ulong Start, ulong EndExclusive)>();
        int offset = 0;
        bool terminated = false;
        while (offset + 4 <= table.Length)
        {
            byte type = table[offset];
            int structureLength = table[offset + 1];
            if (structureLength < 4 || offset + structureLength > table.Length) return false;
            ushort handle = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(offset + 2));
            if (!handles.Add(handle)) return false;
            if (type == 16)
            {
                if (structureLength < 0x0F || !memoryArrays.TryAdd(handle, table[offset + 5]))
                    return false;
            }
            else if (type == 19)
            {
                if (structureLength < 0x0F || !TryParseMappedRange(table, offset, structureLength,
                        0x0F, 0x17, 0x1F, 0x0F, out ulong start, out ulong endExclusive))
                    return false;
                ushort arrayHandle = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(offset + 0x0C));
                mappedArrays.Add(handle, (arrayHandle, start, endExclusive));
            }
            else if (type == 17)
            {
                if (structureLength < 0x1B) return false;
                memoryDevices.Add(handle);
            }
            else if (type == 20)
            {
                if (structureLength < 0x13 || !TryParseMappedRange(table, offset, structureLength,
                        0x13, 0x1B, 0x23, 0x13, out ulong start, out ulong endExclusive))
                    return false;
                ushort deviceHandle = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(offset + 0x0C));
                ushort mappedHandle = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(offset + 0x0E));
                deviceRanges.Add((mappedHandle, deviceHandle, start, endExclusive));
            }

            int next = offset + structureLength;
            while (next + 1 < table.Length && (table[next] != 0 || table[next + 1] != 0)) ++next;
            if (next + 1 >= table.Length) return false;
            offset = next + 2;
            if (type == 127)
            {
                terminated = true;
                break;
            }
        }
        if (!terminated || offset != table.Length || memoryArrays.Count == 0 ||
            memoryDevices.Count == 0 || mappedArrays.Count == 0 || deviceRanges.Count == 0)
            return false;
        foreach ((ushort arrayHandle, ulong start, ulong endExclusive) in mappedArrays.Values)
        {
            if (!memoryArrays.ContainsKey(arrayHandle) || start >= endExclusive) return false;
        }
        bool matched = false;
        foreach ((ushort mappedHandle, ushort deviceHandle, ulong start, ulong endExclusive) in deviceRanges)
        {
            if (!memoryDevices.Contains(deviceHandle) ||
                !mappedArrays.TryGetValue(mappedHandle, out var mapped) ||
                start < mapped.Start || endExclusive > mapped.EndExclusive ||
                !memoryArrays.TryGetValue(mapped.ArrayHandle, out byte use))
                return false;
            if (use != 0x03) continue;
            if (address >= start && address < endExclusive &&
                (ulong)length <= endExclusive - address)
            {
                matched = true;
            }
        }
        return matched;
    }

    private static bool TryParseMappedRange(byte[] table, int offset, int structureLength,
        int extendedStartOffset, int extendedEndOffset, int extendedLength, int minimumLength,
        out ulong start, out ulong endExclusive)
    {
        start = 0;
        endExclusive = 0;
        if (structureLength < minimumLength) return false;
        uint start32 = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(offset + 4));
        uint end32 = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(offset + 8));
        if (start32 == 0xFFFFFFFFU || end32 == 0xFFFFFFFFU)
        {
            if (start32 != 0xFFFFFFFFU || end32 != 0xFFFFFFFFU || structureLength < extendedLength)
                return false;
            start = BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(offset + extendedStartOffset));
            ulong inclusiveEnd = BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(offset + extendedEndOffset));
            if (inclusiveEnd < start) return false;
            endExclusive = inclusiveEnd == ulong.MaxValue ? ulong.MaxValue : inclusiveEnd + 1;
            return true;
        }
        if (end32 < start32) return false;
        start = (ulong)start32 << 10;
        endExclusive = ((ulong)end32 + 1) << 10;
        return true;
    }

    private static bool IsLoaderReserved(ulong address, int length)
    {
        IntPtr key = IntPtr.Zero;
        if (RegOpenKeyExW(new IntPtr(unchecked((int)0x80000002)), // HKEY_LOCAL_MACHINE
                @"HARDWARE\RESOURCEMAP\System Resources\Loader Reserved",
                0, 0x20019 /* KEY_READ */, out key) != 0)
        {
            return false;
        }
        byte[]? data = null;
        try
        {
            uint size = 0;
            int status = RegQueryValueExW(key, ".Raw", IntPtr.Zero, out uint type, null, ref size);
            if (status is not (0 or 234) || type != 8 /* REG_RESOURCE_LIST */ || size < 20)
                return false;
            data = new byte[size];
            if (RegQueryValueExW(key, ".Raw", IntPtr.Zero, out type, data, ref size) != 0 ||
                type != 8 || size != data.Length)
                return false;
        }
        finally
        {
            RegCloseKey(key);
        }
        if (read32(0) == 0 || read32(0) > 64) return false;
        int offset = 4;
        bool matched = false;
        for (uint segment = 0; segment < read32(0); ++segment)
        {
            if (offset < 0 || offset > data.Length - 16) return false;
            uint count = read32(offset + 12);
            offset += 16;
            if (count > (uint)((data.Length - offset) / 20)) return false;
            int deviceSpecificBytes = 0;
            for (uint index = 0; index < count; ++index)
            {
                int descriptor = offset + (int)index * 20;
                if (data[descriptor] == 5 /* CmResourceTypeDeviceSpecific */)
                {
                    uint extra = read32(descriptor + 4);
                    if (extra > int.MaxValue - deviceSpecificBytes) return false;
                    deviceSpecificBytes += (int)extra;
                }
                else if (data[descriptor] == 3 /* CmResourceTypeMemory */)
                {
                    ulong start = read64(descriptor + 4);
                    uint rangeLength = read32(descriptor + 12);
                    if (rangeLength != 0 && address >= start &&
                        address - start < rangeLength &&
                        (ulong)length <= rangeLength - (address - start))
                    {
                        matched = true;
                    }
                }
            }
            offset += (int)count * 20;
            if (deviceSpecificBytes > data.Length - offset) return false;
            offset += deviceSpecificBytes;
        }
        return offset == data.Length && matched;

        uint read32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));
        ulong read64(int at) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(at));
    }

    private static bool IsSratMemory(ulong address, int length)
    {
        byte[]? srat = ReadAcpiTable("SRAT");
        // ACPI SRAT header: standard 36-byte header + 4-byte Reserved1 + 8-byte Reserved2.
        if (srat is null || srat.Length < 48 ||
            BinaryPrimitives.ReadUInt32LittleEndian(srat.AsSpan(4)) != (uint)srat.Length)
            return false;
        int tableLength = srat.Length;
        int offset = 48;
        bool sawMemory = false;
        bool matched = false;
        while (offset < tableLength)
        {
            if (offset + 2 > tableLength) return false;
            byte type = srat[offset];
            int entryLength = srat[offset + 1];
            if (entryLength < 2 || offset + entryLength > tableLength) return false;
            if (type == 1)
            {
                if (entryLength < 40) return false;
                ulong start = BinaryPrimitives.ReadUInt32LittleEndian(srat.AsSpan(offset + 8)) |
                    ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(srat.AsSpan(offset + 12)) << 32);
                ulong rangeLength = BinaryPrimitives.ReadUInt32LittleEndian(srat.AsSpan(offset + 16)) |
                    ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(srat.AsSpan(offset + 20)) << 32);
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(srat.AsSpan(offset + 28));
                if ((flags & 1U) != 0 && rangeLength != 0)
                {
                    sawMemory = true;
                    if (address >= start && address - start < rangeLength &&
                        (ulong)length <= rangeLength - (address - start))
                    {
                        matched = true;
                    }
                }
            }
            offset += entryLength;
        }
        return offset == tableLength && sawMemory && matched;
    }

    private static byte[]? ReadAcpiTable(string signature)
    {
        const uint providerAcpi = 0x41435049; // "ACPI"
        uint tableId = (uint)signature[0] | ((uint)signature[1] << 8) |
            ((uint)signature[2] << 16) | ((uint)signature[3] << 24);
        uint size = GetSystemFirmwareTable(providerAcpi, tableId, null, 0);
        if (size < 36 || size > 16 * 1024 * 1024) return null;
        byte[] buffer = new byte[size];
        uint written = GetSystemFirmwareTable(providerAcpi, tableId, buffer, size);
        if (written < 36 || written != size) return null;
        uint checksum = 0;
        for (int i = 0; i < (int)written; ++i) checksum += buffer[i];
        if ((checksum & 0xFF) != 0) return null;
        for (int i = 0; i < 4; ++i)
            if (buffer[i] != (byte)signature[i]) return null;
        return buffer;
    }

    private static byte[]? ReadSmbiosTable()
    {
        const uint providerRsmb = 0x52534D42; // "RSMB"
        uint size = GetSystemFirmwareTable(providerRsmb, 0, null, 0);
        if (size <= 8) return null;
        byte[] buffer = new byte[size];
        uint written = GetSystemFirmwareTable(providerRsmb, 0, buffer, size);
        if (written <= 8) return null;
        int declared = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(4));
        if (written != size || declared <= 0 || declared != (int)size - 8) return null;
        return buffer.AsSpan(8, declared).ToArray();
    }

    private static (ulong Address, ulong Token) ReadVariablePointer()
    {
        EnableEnvironmentPrivilege();
        byte[] buffer = new byte[16];
        uint length = GetFirmwareEnvironmentVariable(
            VariableName, VariableGuid, buffer, (uint)buffer.Length);
        if (length == 0)
        {
            int error = Marshal.GetLastWin32Error();
            throw error == ErrorEnvironmentVariableNotFound
                ? new InvalidOperationException(
                    "XV3S3Diag is missing: S3 was not configured on the last boot " +
                    "or the diagnostic version of the driver is not installed.")
                : new Win32Exception(error);
        }

        if (length != buffer.Length)
        {
            throw new InvalidDataException(
                string.Create(CultureInfo.InvariantCulture, $"XV3S3Diag size {length} != 16."));
        }

        ulong address = BinaryPrimitives.ReadUInt64LittleEndian(buffer);
        ulong token = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(8));
        if (address == 0 || address > uint.MaxValue - (PageSize - 1) ||
            (address & (PageSize - 1)) != 0 || token == 0)
        {
            throw new InvalidDataException(
                string.Create(CultureInfo.InvariantCulture,
                    $"XV3S3Diag address 0x{address:X} token 0x{token:X16} is invalid."));
        }

        return (address, token);
    }

    // Reading a UEFI variable from Windows requires SeSystemEnvironmentPrivilege.
    private static void EnableEnvironmentPrivilege()
    {
        const uint tokenQuery = 0x0008;
        const uint tokenAdjustPrivileges = 0x0020;
        const uint privilegeEnabled = 0x00000002;
        if (!OpenProcessToken(GetCurrentProcess(), tokenQuery | tokenAdjustPrivileges, out IntPtr token))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            if (!LookupPrivilegeValue(null, "SeSystemEnvironmentPrivilege", out Luid luid))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var privileges = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = privilegeEnabled,
            };
            if (!AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            int error = Marshal.GetLastWin32Error();
            if (error is ErrorPrivilegeNotHeld or ErrorNotAllAssigned)
            {
                throw new Win32Exception(error);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr token, bool disableAllPrivileges, ref TokenPrivileges newState,
        uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFirmwareEnvironmentVariable(
        string name, string guid, byte[] buffer, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint provider, uint table, byte[]? buffer, uint size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyExW(IntPtr key, string subKey, uint options, int samDesired, out IntPtr result);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryValueExW(IntPtr key, string valueName, IntPtr reserved, out uint type,
        byte[]? data, ref uint dataSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int RegCloseKey(IntPtr key);
}

internal sealed record FanSensorsReading(
    uint Magic, uint Version, int Cpu, int System, int Peci, bool Valid, int CpuRpm, int SysRpm,
    int CpuTach, int SysTach)
{
    // 1350000 / tach count, the NCT5532D formula for a 13-bit counter.
    public int? CpuRpmFromTach => CpuTach == 0 ? null : 1350000 / CpuTach;
    public int? SysRpmFromTach => SysTach == 0 ? null : 1350000 / SysTach;
}

internal sealed record S3DiagReading(
    string Address, bool MagicOk, string Stage, string? Fail, byte? Detail, string Trace, string[] Tables, string Page);
