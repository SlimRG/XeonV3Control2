using System.ComponentModel;
using System.Runtime.InteropServices;

namespace XeonV3Control.App.Hardware;

/// <summary>
/// Writes non-authenticated UEFI variables (e.g. resident-config authorization and
/// ReBAR library state) from the elevated desktop process. Every write is read back.
/// </summary>
internal static class FirmwareVariableWriter
{
    public const uint NonVolatile = 0x00000001;
    public const uint BootServiceAccess = 0x00000002;
    public const uint RuntimeAccess = 0x00000004;
    public const uint NvBsRt = NonVolatile | BootServiceAccess | RuntimeAccess;

    public static bool WriteVerified(string name, string guid, byte[] data, uint attributes, out string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(guid);
        ArgumentNullException.ThrowIfNull(data);
        error = string.Empty;
        try
        {
            if (!EnablePrivilege())
            {
                error = "privilege";
                return false;
            }
            if (!SetFirmwareEnvironmentVariableEx(name, guid, data, (uint)data.Length, attributes))
            {
                error = Marshal.GetLastWin32Error().ToString(System.Globalization.CultureInfo.InvariantCulture);
                return false;
            }
            byte[]? read = FirmwareVariableReader.Read(name, guid, Math.Max(64, data.Length + 16));
            if (read is null || !read.AsSpan().SequenceEqual(data))
            {
                error = "readback";
                return false;
            }
            return true;
        }
        catch (Win32Exception ex)
        {
            error = ex.NativeErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return false;
        }
    }

    public static bool DeleteVerified(string name, string guid, out string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(guid);
        error = string.Empty;
        try
        {
            if (!EnablePrivilege())
            {
                error = "privilege";
                return false;
            }
            // UEFI variable deletion is a SetVariable with DataSize == 0.
            if (!SetFirmwareEnvironmentVariableEx(name, guid, null, 0, NvBsRt) &&
                Marshal.GetLastWin32Error() is not (2 or 1168)) // not found already deleted
            {
                error = Marshal.GetLastWin32Error().ToString(System.Globalization.CultureInfo.InvariantCulture);
                return false;
            }
            return FirmwareVariableReader.Read(name, guid, 64) is null;
        }
        catch (Win32Exception ex)
        {
            error = ex.NativeErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return false;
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
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAllPrivileges,
        ref TokenPrivileges newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetFirmwareEnvironmentVariableEx(string name, string guid,
        byte[]? buffer, uint size, uint attributes);
}
