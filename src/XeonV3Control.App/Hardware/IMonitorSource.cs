using System.ComponentModel;
using System.Runtime.InteropServices;

namespace XeonV3Control.App.Hardware;

/// <summary>
/// Board monitor source: the SuperIO board sensor and the fan tachometers.
/// Every value can be null ("unavailable") and the UI shows that state.
/// </summary>
internal interface IMonitorSource
{
    int? BoardTemperatureCelsius { get; }
    int? FanRpm(int channel);
}

/// <summary>No Windows port I/O path is available, so nothing can be read.</summary>
internal sealed class UnavailableMonitorSource : IMonitorSource
{
    public int? BoardTemperatureCelsius => null;
    public int? FanRpm(int channel) => null;
}

/// <summary>
/// Boot-time snapshot published by the SmartFan DXE driver in the
/// XV3FanSensors UEFI variable (NCT5532D reads need port I/O, which the
/// Windows driver does not expose).
/// </summary>
internal sealed class FirmwareMonitorSource : IMonitorSource
{
    private const string VariableName = "XV3FanSensors";
    private const string VariableGuid = "{2F6A1D83-4C57-4E8B-A914-7E6235D8B190}";
    private const uint Magic = 0x53335856; // "XV3S"
    private const int PayloadLength = 20;
    private const int SystemOffset = 9, ValidOffset = 11, CpuRpmOffset = 12, SysRpmOffset = 14,
        CpuTachOffset = 16, SysTachOffset = 18;

    private readonly byte[]? payload;

    public FirmwareMonitorSource() => payload = Read();

    public int? BoardTemperatureCelsius => Field(SystemOffset);

    public int? FanRpm(int channel)
    {
        int? direct = channel switch { 0 => Word(CpuRpmOffset), 1 => Word(SysRpmOffset), _ => null };
        if (direct is > 0) return direct;
        int? tach = channel switch { 0 => Word(CpuTachOffset), 1 => Word(SysTachOffset), _ => null };
        // 0x1FFF means no tach pulses (no fan attached): never derive a fake RPM.
        return tach is > 0 and < 0x1FF8 ? 1350000 / tach : direct;
    }

    private int? Field(int offset) => payload is { } data ? (sbyte)data[offset] : null;

    private int? Word(int offset) => payload is { } data
        ? data[offset] | data[offset + 1] << 8
        : null;

    private static byte[]? Read()
    {
        try
        {
            if (!EnablePrivilege()) return null;
            byte[] buffer = new byte[PayloadLength];
            uint length = GetFirmwareEnvironmentVariable(VariableName, VariableGuid, buffer, (uint)buffer.Length);
            if (length != buffer.Length || BitConverter.ToUInt32(buffer, 0) != Magic || buffer[ValidOffset] == 0)
                return null;
            return buffer;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    private static bool EnablePrivilege()
    {
        const uint tokenQuery = 0x0008, tokenAdjustPrivileges = 0x0020, privilegeEnabled = 0x00000002;
        if (!OpenProcessToken(GetCurrentProcess(), tokenQuery | tokenAdjustPrivileges, out IntPtr token))
            return false;
        try
        {
            if (!LookupPrivilegeValue(null, "SeSystemEnvironmentPrivilege", out Luid luid))
                return false;
            var privileges = new TokenPrivileges { PrivilegeCount = 1, Luid = luid, Attributes = privilegeEnabled };
            return AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero) &&
                Marshal.GetLastWin32Error() == 0;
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

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFirmwareEnvironmentVariable(string name, string guid, byte[] buffer, uint size);
}
