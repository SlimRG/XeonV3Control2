using System.Security.Cryptography;
using System.Text;

namespace XeonV3Control.Core;

/// <summary>
/// Immutable identity of the bundled full EDK2/Clover NvmExpressDxe_5 module and helpers that
/// build erase-polarity specific FFS templates. Every load re-verifies the SHA-256 pin.
/// </summary>
public static class NvmeCatalog
{
    public const string ResourceFileName = "NvmExpressDxe_5.ffs";
    public const string ResourceFolder = "Firmware.Nvme";
    public const string LicenseResourceFileName = "LICENSE.txt";
    public const string ExpectedSha256 =
        "33454439907BC0CD2E9A57FE716C41A3E492481EAD63279D95F44FFFC2A8BC8E";
    public const int ExpectedSize = 17984;
    public const byte FfsType = UefiPiCode.FfsDriver;
    public const byte FfsAttributes = 0x40;
    public const string DisplayName = "NvmExpressDxe_5";

    // The smaller NvmExpressDxe_Small variant from the same guide is deliberately not bundled:
    // it omits NvmExpressDxe functionality and is only a space-constrained fallback.
    public static readonly Guid FileGuid = new("5be3bdf4-53cf-46a3-a6a9-73c34a6e5ee3");

    // AMI Aptio X99 native NVMe stack (see Firmware/x99-driver-updates.json) plus the SMM helper
    // observed next to it. Name-based detection below catches other vendors and EDK2 variants.
    private static readonly HashSet<Guid> KnownNativeNvmeGuids =
    [
        new("634e8db5-c432-43be-a653-9ca2922cc458"), // AMI NVMe DXE
        new("c9a6de36-fdff-4faf-8343-85d9e3470f43"), // AMI NVMe Int13
        new("668706b2-bcfc-4ad4-a185-75e79f3fe169"), // AMI NVMe Dynamic Setup
        new("e5e2c9d9-5bf5-497e-8860-94f81a09ade0")  // AMI NvmeSmm
    ];

    private static readonly Lazy<byte[]> PinnedTemplate = new(LoadPinnedTemplate,
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<(string High, string Low)> TemplateHashes = new(
        () => (Hash(CreateTemplateCore(PinnedTemplate.Value, byte.MaxValue)),
               Hash(CreateTemplateCore(PinnedTemplate.Value, byte.MinValue))),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Bundled provenance and BSD-2-Clause-Patent license text.</summary>
    public static string LicenseText()
    {
        using Stream stream = typeof(NvmeCatalog).Assembly.GetManifestResourceStream(
                EmbeddedResourceNames.File(ResourceFolder, LicenseResourceFileName))
            ?? throw new InvalidDataException(OperationError.UefiDriverUpdateUnsupported);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>Returns a fresh copy of the pinned, uncompressed NvmExpressDxe_5 FFS file.</summary>
    internal static byte[] LoadTemplate() => PinnedTemplate.Value.ToArray();

    internal static byte[] CreateTemplate(byte eraseByte)
    {
        if (eraseByte is not (byte.MinValue or byte.MaxValue))
        {
            throw new InvalidDataException(OperationError.UefiDriverUpdateUnsupported);
        }
        byte[] candidate = CreateTemplateCore(PinnedTemplate.Value, eraseByte);
        if (!UefiFfsFileParser.TryRead(candidate, 0, candidate.Length, eraseByte, out FfsFileHeaderInfo header) ||
            header.Guid != FileGuid || header.Type != FfsType || header.Attributes != FfsAttributes ||
            header.Size != candidate.Length || header.State != FfsFileState.DataValid ||
            candidate.Length != ExpectedSize)
        {
            throw new InvalidDataException(OperationError.UefiDriverUpdateUnsupported);
        }
        return candidate;
    }

    internal static bool MatchesTemplate(ReadOnlySpan<byte> ffs, byte eraseByte) =>
        ffs.Length == ExpectedSize && ffs.SequenceEqual(CreateTemplate(eraseByte));

    internal static bool MatchesTemplateHash(string? sha256)
    {
        if (string.IsNullOrEmpty(sha256))
        {
            return false;
        }
        (string high, string low) = TemplateHashes.Value;
        return string.Equals(sha256, high, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sha256, low, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsNativeNvmeDriver(UefiDriverInfo driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        if (driver.FileGuid == FileGuid)
        {
            return false;
        }
        return KnownNativeNvmeGuids.Contains(driver.FileGuid) || IsNvmeName(driver.Name);
    }

    internal static bool IsNvmeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        var normalized = new StringBuilder(name.Length);
        foreach (char value in name)
        {
            if (char.IsLetterOrDigit(value))
            {
                normalized.Append(char.ToLowerInvariant(value));
            }
        }
        string text = normalized.ToString();
        return text.Contains("nvme", StringComparison.Ordinal) ||
            text.Contains("nvmexpress", StringComparison.Ordinal);
    }

    private static byte[] CreateTemplateCore(byte[] template, byte eraseByte)
    {
        byte[] candidate = template.ToArray();
        byte logicalState = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        candidate[AmiSecureBootSpecification.FfsStateOffset] = eraseByte == byte.MaxValue
            ? unchecked((byte)~logicalState)
            : logicalState;
        if (!UefiFfsChecksum.TryRecalculate(candidate, AmiSecureBootSpecification.FfsFileHeaderBytes))
        {
            throw new InvalidDataException(OperationError.UefiDriverUpdateUnsupported);
        }
        return candidate;
    }

    private static byte[] LoadPinnedTemplate()
    {
        string resourceName = EmbeddedResourceNames.File(ResourceFolder, ResourceFileName);
        using Stream stream = typeof(NvmeCatalog).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException(OperationError.UefiDriverUpdateUnsupported);
        using var memory = new MemoryStream(ExpectedSize);
        stream.CopyTo(memory);
        byte[] bytes = memory.ToArray();
        if (bytes.Length != ExpectedSize ||
            !string.Equals(Hash(bytes), ExpectedSha256, StringComparison.Ordinal) ||
            !UefiFfsFileParser.TryRead(bytes, 0, bytes.Length, byte.MaxValue, out FfsFileHeaderInfo header) ||
            header.Guid != FileGuid || header.Type != FfsType || header.Attributes != FfsAttributes ||
            header.Size != bytes.Length || header.State != FfsFileState.DataValid)
        {
            throw new InvalidDataException(OperationError.UefiDriverUpdateUnsupported);
        }
        return bytes;
    }

    private static string Hash(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data));
}
