namespace XeonV3Control.Core;

/// <summary>Builds manifest-resource names from the assembly namespace instead of duplicating it in each subsystem.</summary>
internal static class EmbeddedResourceNames
{
    internal const string LocalizationFolder = "Localization";
    internal const string CertificatesFolder = "Certificates";
    internal const string FirmwareFolder = "Firmware";

    private static readonly string RootNamespace = typeof(EmbeddedResourceNames).Namespace
        ?? throw new InvalidOperationException("Core namespace is unavailable.");

    internal static string FolderPrefix(string folder)
    {
        ValidateFolder(folder);
        return RootNamespace + "." + folder + ".";
    }

    internal static string File(string folder, string file)
    {
        ValidateFileName(file);
        return FolderPrefix(folder) + file;
    }

    private static void ValidateFolder(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (!string.Equals(folder, folder.Trim(), StringComparison.Ordinal) ||
            folder.Contains('/') || folder.Contains('\\') ||
            folder.Any(char.IsControl) ||
            folder.Split('.').Any(segment => segment.Length == 0 || segment.Any(char.IsWhiteSpace)))
        {
            throw new ArgumentException("Resource folder must be dot-separated namespace segments.", nameof(folder));
        }
    }

    private static void ValidateFileName(string file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        if (!string.Equals(file, file.Trim(), StringComparison.Ordinal) ||
            file is "." or ".." ||
            file.Contains('/') || file.Contains('\\') ||
            file.Any(char.IsControl) || file.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("Resource file must be a plain file name.", nameof(file));
        }
    }
}
