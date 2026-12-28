using System.ComponentModel;
using System.Runtime.InteropServices;

namespace XeonV3Control.App.Hardware;

/// <summary>
/// Reads UEFI variables published by the firmware. The process must run elevated
/// and enable SeSystemEnvironmentPrivilege; any failure means "unavailable".
/// </summary>
internal static class FirmwareVariableReader
{
    public static byte[]? Read(string name, string guid, int capacity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(guid);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        try
        {
            if (!EnablePrivilege()) return null;
            byte[] buffer = new byte[capacity];
            uint length = GetFirmwareEnvironmentVariable(name, guid, buffer, (uint)buffer.Length);
            if (length == 0 || length > buffer.Length) return null;
            return buffer.AsSpan(0, (int)length).ToArray();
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
