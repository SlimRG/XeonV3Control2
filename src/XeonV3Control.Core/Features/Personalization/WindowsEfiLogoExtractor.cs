using System.Runtime.InteropServices;

namespace XeonV3Control.Core;

/// <summary>
/// Extracts the Windows EFI boot logo (winlogo5.bmp / largest winlogo) from
/// %SystemRoot%\Boot\Resources\bootres.dll. The DLL embeds a WIM image as
/// RCDATA resource 10/1; the WIM is applied into a caller-owned temporary directory.
/// </summary>
public static class WindowsEfiLogoExtractor
{
    private const uint LoadLibraryAsDataFile = 0x00000002;
    private const int RtRcData = 10;
    private const int ResourceId = 1;
    private const uint GenericRead = 0x80000000;
    private const uint WimOpenExisting = 3;

    public static bool TryExtract(string windowsDirectory, string workDirectory, out string? logoPath)
    {
        logoPath = null;
        if (string.IsNullOrWhiteSpace(windowsDirectory) || string.IsNullOrWhiteSpace(workDirectory)) return false;
        string bootRes = Path.Combine(windowsDirectory, "Boot", "Resources", "bootres.dll");
        if (!File.Exists(bootRes)) return false;
        string wimPath = Path.Combine(workDirectory, "bootres.wim");
        string wimTemp = Path.Combine(workDirectory, "wim-temp");
        string imageDir = Path.Combine(workDirectory, "image");
        IntPtr wim = IntPtr.Zero;
        IntPtr image = IntPtr.Zero;
        try
        {
            Directory.CreateDirectory(wimTemp);
            Directory.CreateDirectory(imageDir);
            if (!TryReadRcData(bootRes, out byte[] wimBytes) ||
                wimBytes.Length < 8 || !wimBytes.AsSpan(0, 5).SequenceEqual("MSWIM"u8))
                return false;
            File.WriteAllBytes(wimPath, wimBytes);

            wim = WIMCreateFile(wimPath, GenericRead, WimOpenExisting, 0, 0, out _);
            if (wim == IntPtr.Zero) return false;
            if (!WIMSetTemporaryPath(wim, wimTemp)) return false;
            image = WIMLoadImage(wim, 1);
            if (image == IntPtr.Zero) return false;
            if (!WIMApplyImage(image, imageDir, 0)) return false;
            string? best = null;
            long bestLength = -1;
            foreach (string file in Directory.EnumerateFiles(imageDir, "winlogo*.bmp"))
            {
                long length = new FileInfo(file).Length;
                if (length > bestLength)
                {
                    best = file;
                    bestLength = length;
                }
            }
            if (best is null) return false;
            logoPath = best;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                          ArgumentException or DllNotFoundException or EntryPointNotFoundException)
        {
            logoPath = null;
            return false;
        }
        finally
        {
            if (image != IntPtr.Zero) WIMCloseHandle(image);
            if (wim != IntPtr.Zero) WIMCloseHandle(wim);
        }
    }

    private static bool TryReadRcData(string path, out byte[] data)
    {
        data = [];
        IntPtr library = LoadLibraryExW(path, IntPtr.Zero, LoadLibraryAsDataFile);
        if (library == IntPtr.Zero) return false;
        try
        {
            IntPtr resource = FindResourceW(library, new IntPtr(ResourceId), new IntPtr(RtRcData));
            if (resource == IntPtr.Zero)
                resource = FindResourceExW(library, new IntPtr(RtRcData), new IntPtr(ResourceId), 0x409);
            if (resource == IntPtr.Zero) return false;
            uint size = SizeofResource(library, resource);
            if (size == 0 || size > 16 * 1024 * 1024) return false;
            IntPtr loaded = LoadResource(library, resource);
            if (loaded == IntPtr.Zero) return false;
            IntPtr pointer = LockResource(loaded);
            if (pointer == IntPtr.Zero) return false;
            data = new byte[size];
            Marshal.Copy(pointer, data, 0, checked((int)size));
            return true;
        }
        finally
        {
            FreeLibrary(library);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindResourceW(IntPtr module, IntPtr name, IntPtr type);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindResourceExW(IntPtr module, IntPtr type, IntPtr name, ushort language);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr module, IntPtr resource);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LockResource(IntPtr resource);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WIMCreateFile(string path, uint desiredAccess, uint creationDisposition,
        uint compressionType, uint flags, out uint creationResult);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WIMSetTemporaryPath(IntPtr wim, string path);

    [DllImport("wimgapi.dll", SetLastError = true)]
    private static extern IntPtr WIMLoadImage(IntPtr wim, uint imageIndex);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WIMApplyImage(IntPtr image, string path, uint flags);

    [DllImport("wimgapi.dll", SetLastError = true)]
    private static extern bool WIMCloseHandle(IntPtr handle);
}
