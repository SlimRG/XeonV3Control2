using System.Text.Json;

namespace XeonV3Control.Core;

/// <summary>Immutable identity metadata for a bundled binary whose exact bytes are security-sensitive.</summary>
public sealed record BinaryIntegrityManifest(string FileName, string Sha256, string SignerCertificateSha256)
{
    public const int Sha256ByteCount = Sha256Identity.ByteCount;

    public static BinaryIntegrityManifest Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        BinaryIntegrityManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BinaryIntegrityManifest>(stream)
                ?? throw new InvalidDataException(OperationError.IntegrityManifest);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(OperationError.IntegrityManifest, error);
        }

        string fileName = ValidateFileName(manifest.FileName);
        string binaryHash = NormalizeSha256(manifest.Sha256);
        string signerHash = NormalizeSha256(manifest.SignerCertificateSha256);
        return new(fileName, binaryHash, signerHash);
    }

    public byte[] GetSha256Bytes() => Convert.FromHexString(Sha256);
    public byte[] GetSignerCertificateSha256Bytes() => Convert.FromHexString(SignerCertificateSha256);

    private static string ValidateFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) ||
            fileName is "." or ".." ||
            fileName.EndsWith(' ') || fileName.EndsWith('.') ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            fileName.Any(char.IsControl) ||
            IsReservedDeviceName(fileName))
        {
            throw new InvalidDataException(OperationError.IntegrityManifest);
        }

        return fileName;
    }

    private static bool IsReservedDeviceName(string fileName)
    {
        int dot = fileName.IndexOf('.');
        string stem = dot < 0 ? fileName : fileName[..dot];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            (stem[3] is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3');
    }

    private static string NormalizeSha256(string? value) =>
        Sha256Identity.Normalize(value, OperationError.IntegrityManifest);
}
