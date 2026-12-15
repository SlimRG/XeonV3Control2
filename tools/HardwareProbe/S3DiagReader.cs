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

    private const int PageWordCount = 10;
    private const int StageOffset = 8;
    private const int FailOffset = 9;
    private const int DetailOffset = 10;
    private const int ScriptOffset = 16;
    private const int PowerOffset = 12;
    private const int PowerAfterOffset = 20;
    private const int LateOffset = 24;
    private const int LateAfterOffset = 28;
    private const int StackOffset = 32;
    private const int ReturnOffset = 36;
    private const uint ScriptMarker = 0x53424447; // "SBDG", written by the S3 boot script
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

    internal static S3DiagReading Read(ThrottleStopDriver driver)
    {
        ulong address = ReadVariableAddress();
        byte[] page = new byte[PageWordCount * 4];
        for (int word = 0; word < PageWordCount; ++word)
        {
            uint value = driver.ReadPhysicalDword(address + (uint)(word * 4));
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(word * 4), value);
        }

        byte stage = page[StageOffset];
        byte fail = page[FailOffset];
        uint script = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(ScriptOffset));
        uint power = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(PowerOffset));
        uint powerAfter = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(PowerAfterOffset));
        uint late = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(LateOffset));
        uint lateAfter = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(LateAfterOffset));
        return new S3DiagReading(
            string.Create(CultureInfo.InvariantCulture, $"0x{address:X}"),
            Encoding.ASCII.GetString(page, 0, Magic.Length) == Magic,
            Name(StageNames, stage),
            fail == 0 ? null : Name(FailNames, fail),
            fail == 0 ? null : page[DetailOffset],
            script == ScriptMarker ? "written" : string.Create(CultureInfo.InvariantCulture, $"0x{script:X8}"),
            string.Create(CultureInfo.InvariantCulture,
                $"PL1 {(power & 0x7FFF) / 8.0:0.#} W, PL2 {((power >> 32) & 0x7FFF) / 8.0:0.#} W"),
            string.Create(CultureInfo.InvariantCulture, $"PL1 {(powerAfter & 0x7FFF) / 8.0:0.#} W"),
            string.Create(CultureInfo.InvariantCulture, $"late PL1 {(late & 0x7FFF) / 8.0:0.#} W"),
            string.Create(CultureInfo.InvariantCulture, $"late after PL1 {(lateAfter & 0x7FFF) / 8.0:0.#} W"),
            string.Create(CultureInfo.InvariantCulture,
                $"esp=0x{BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(StackOffset)):X8} " +
                $"ret=0x{BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(ReturnOffset)):X8}"),
            Convert.ToHexString(page));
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

    private static ulong ReadVariableAddress()
    {
        EnableEnvironmentPrivilege();
        byte[] buffer = new byte[8];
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
                string.Create(CultureInfo.InvariantCulture, $"XV3S3Diag size {length} != 8."));
        }

        ulong address = BinaryPrimitives.ReadUInt64LittleEndian(buffer);
        if (address == 0 || address > uint.MaxValue - 0xFFF)
        {
            throw new InvalidDataException(
                string.Create(CultureInfo.InvariantCulture, $"XV3S3Diag address 0x{address:X} is not a page below 4 GB."));
        }

        return address;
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
    string Address, bool MagicOk, string Stage, string? Fail, byte? Detail, string Script, string Power,
    string PowerAfter, string Late, string LateAfter, string Context, string Page);
