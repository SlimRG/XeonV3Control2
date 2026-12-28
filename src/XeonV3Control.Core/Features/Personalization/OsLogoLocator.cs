namespace XeonV3Control.Core;

/// <summary>Validates a logo path configured in Windows OEMInformation.</summary>
public static class OsLogoLocator
{
    private static readonly HashSet<string> SupportedExtensions =
        new([".bmp", ".png", ".jpg", ".jpeg", ".gif", ".tif", ".tiff"], StringComparer.OrdinalIgnoreCase);

    public static string? FindConfigured(string? configuredLogoPath) =>
        IsUsableImage(configuredLogoPath) ? Path.GetFullPath(configuredLogoPath!) : null;

    private static bool IsUsableImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !SupportedExtensions.Contains(Path.GetExtension(path))) return false;
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                                          NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }
}
