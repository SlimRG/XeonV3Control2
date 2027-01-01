using System.Buffers.Binary;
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
    private const uint WimNoDirectoryAcl = 0x00000010;
    private const uint WimNoFileAcl = 0x00000020;
    private const int MaximumResourceBytes = 16 * 1024 * 1024;
    private const string PreferredLogo = "winlogo5.bmp";

    public static bool TryExtract(string windowsDirectory, string workDirectory, out string? logoPath)
    {
        logoPath = null;
        if (string.IsNullOrWhiteSpace(windowsDirectory) || string.IsNullOrWhiteSpace(workDirectory)) return false;
        string bootRes = Path.Combine(windowsDirectory, "Boot", "Resources", "bootres.dll");
        if (!File.Exists(bootRes)) return false;
        string wimPath = Path.Combine(workDirectory, "bootres.wim");
        string wimTemp = Path.Combine(workDirectory, "wim-temp");
        string imageDir = Path.Combine(workDirectory, "image");
        try
        {
            Directory.CreateDirectory(workDirectory);
            if (!TryReadRcData(bootRes, out byte[] wimBytes) ||
                !wimBytes.AsSpan().StartsWith("MSWIM\0\0\0"u8))
                return false;
            File.WriteAllBytes(wimPath, wimBytes);
            return TryExtractWimLogo(wimPath, wimTemp, imageDir, out logoPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                          ArgumentException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal static bool TryExtractWimLogo(string wimPath, string wimTemp, string imageDir, out string? logoPath)
    {
        logoPath = null;
        IntPtr wim = IntPtr.Zero;
        IntPtr image = IntPtr.Zero;
        try
        {
            Directory.CreateDirectory(wimTemp);
            Directory.CreateDirectory(imageDir);
            wim = WIMCreateFile(wimPath, GenericRead, WimOpenExisting, 0, 0, out _);
            if (wim == IntPtr.Zero) return false;
            if (!WIMSetTemporaryPath(wim, wimTemp)) return false;
            image = WIMLoadImage(wim, 1);
            if (image == IntPtr.Zero) return false;
            if (TryReadPreferredLogo(image, out byte[] bitmap))
            {
                string preferredPath = Path.Combine(imageDir, PreferredLogo);
                File.WriteAllBytes(preferredPath, bitmap);
                logoPath = preferredPath;
                return true;
            }

            // The caller owns this temporary directory. Only extract pixels, keeping its inherited ACLs.
            if (!WIMApplyImage(image, imageDir, WimNoDirectoryAcl | WimNoFileAcl)) return false;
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

    private static bool TryReadPreferredLogo(IntPtr image, out byte[] bitmap)
    {
        const int bmpHeaderBytes = 14;
        const int chunkBytes = 64 * 1024;
        bitmap = [];
        IntPtr file = IntPtr.Zero;
        try
        {
            file = WIMCreateImageFile(image, @"\" + PreferredLogo, GenericRead, WimOpenExisting, 0);
            if (file == IntPtr.Zero || file == new IntPtr(-1)) return false;

            var position = new WimReadPosition();
            byte[] buffer = new byte[chunkBytes];
            if (!WIMReadImageFile(file, buffer, bmpHeaderBytes, out uint read, ref position) ||
                read != bmpHeaderBytes || !buffer.AsSpan().StartsWith("BM"u8))
                return false;

            int length = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(2, 4));
            if (length < bmpHeaderBytes || length > MaximumResourceBytes) return false;
            byte[] extracted = new byte[length];
            buffer.AsSpan(0, bmpHeaderBytes).CopyTo(extracted);
            int offset = bmpHeaderBytes;
            while (offset < length)
            {
                position = new WimReadPosition { Offset = (uint)offset };
                uint requested = (uint)Math.Min(buffer.Length, length - offset);
                if (!WIMReadImageFile(file, buffer, requested, out read, ref position) || read != requested)
                    return false;
                buffer.AsSpan(0, (int)read).CopyTo(extracted.AsSpan(offset));
                offset += (int)read;
            }
            bitmap = extracted;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            // Older WIMGAPI builds can still use the full image apply path.
            return false;
        }
        finally
        {
            if (file != IntPtr.Zero && file != new IntPtr(-1)) WIMCloseHandle(file);
        }
    }

    // OVERLAPPED, used by WIMGAPI as the byte position for a synchronous image file read.
    [StructLayout(LayoutKind.Sequential)]
    private struct WimReadPosition
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr Event;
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
            if (size == 0 || size > MaximumResourceBytes) return false;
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
    private static extern IntPtr WIMCreateImageFile(IntPtr image, string imagePath, uint desiredAccess,
        uint creationDisposition, uint flags);

    [DllImport("wimgapi.dll", SetLastError = true)]
    private static extern bool WIMReadImageFile(IntPtr file, [Out] byte[] buffer, uint bytesToRead,
        out uint bytesRead, ref WimReadPosition position);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WIMApplyImage(IntPtr image, string path, uint flags);

    [DllImport("wimgapi.dll", SetLastError = true)]
    private static extern bool WIMCloseHandle(IntPtr handle);
}
