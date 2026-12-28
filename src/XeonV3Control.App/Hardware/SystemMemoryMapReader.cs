using System.Runtime.InteropServices;
using XeonV3Control.Core;

namespace XeonV3Control.App.Hardware;

/// <summary>Reads the host's reserved-memory/MMIO resource list from Windows.</summary>
internal static class SystemMemoryMapReader
{
    private const string SubKey = @"HARDWARE\RESOURCEMAP\System Resources\Loader Reserved";
    private const int KeyRead = 0x20019;
    private const uint RegResourceList = 8;

    public static IReadOnlyList<MemoryMapRange> Read()
    {
        IntPtr key = IntPtr.Zero;
        try
        {
            if (RegOpenKeyExW(new IntPtr(unchecked((int)0x80000002)), SubKey, 0, KeyRead, out key) != 0)
                return [];
            uint size = 0;
            int status = RegQueryValueExW(key, ".Raw", IntPtr.Zero, out uint type, null, ref size);
            if (status is not (0 or 234) || type != RegResourceList || size < 20 || size > 16 * 1024 * 1024)
                return [];
            byte[] data = new byte[size];
            if (RegQueryValueExW(key, ".Raw", IntPtr.Zero, out type, data, ref size) != 0 ||
                type != RegResourceList || size != data.Length)
                return [];
            return MemoryResourceMapParser.TryParse(data, out IReadOnlyList<MemoryMapRange> ranges)
                ? ranges : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                          System.Security.SecurityException or ArgumentException)
        {
            AppLog.Error(error);
            return [];
        }
        finally
        {
            if (key != IntPtr.Zero) RegCloseKey(key);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyExW(IntPtr key, string subKey, int options, int desiredAccess, out IntPtr result);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(IntPtr key, string valueName, IntPtr reserved, out uint type,
        byte[]? data, ref uint size);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr key);
}
