using System.Security.Cryptography;

namespace XeonV3Control.Core;

/// <summary>Replaces only the descriptor-defined Intel Engine region inside a complete BIOS image.</summary>
public static class IntelEngineImageUpdater
{
    public static async Task<BiosImage> ReplaceRegionFileAsync(
        string sourcePath,
        string destinationPath,
        BiosImage sourceImage,
        ReadOnlyMemory<byte> engineRegion,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(sourceImage);
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, sourceImage.Sha256, OperationError.FlashSourceChanged);
        byte[] updated = ReplaceRegion(source, sourceImage, engineRegion.Span, token);
        BiosImage inspected = BiosImageLoader.Analyze(updated, Path.GetFullPath(destinationPath), token);
        BiosImageLoader.EnsureValidBiosImage(inspected);
        if (!string.Equals(inspected.IntelEngineFirmware.RegionSha256,
                Convert.ToHexString(SHA256.HashData(engineRegion.Span)), StringComparison.Ordinal))
        {
            throw new InvalidDataException(OperationError.IntelMeRegionInvalid);
        }
        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(destinationPath, updated, token);
        return inspected;
    }

    public static byte[] ReplaceRegion(
        ReadOnlySpan<byte> sourceBytes,
        BiosImage sourceImage,
        ReadOnlySpan<byte> engineRegion,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(sourceImage);
        token.ThrowIfCancellationRequested();
        FlashRegion? region = sourceImage.Regions.SingleOrDefault(item =>
            item.Kind == FlashRegionKind.ME && item.WithinImage && item.Offset >= 0 && item.Length > 0);
        if (region is null || sourceBytes.Length != sourceImage.Size ||
            region.Offset + region.Length > sourceBytes.Length ||
            engineRegion.Length != region.Length)
        {
            throw new InvalidDataException(OperationError.IntelMeRegionInvalid);
        }
        IntelEngineVerification verification = IntelEngineRegionVerifier.Verify(engineRegion, token);
        if (!verification.Valid || verification.Report.Family == IntelEngineFirmwareFamily.Unknown)
        {
            throw new InvalidDataException(OperationError.IntelMeRegionInvalid,
                new InvalidDataException(string.Join(Environment.NewLine, verification.Issues)));
        }
        byte[] updated = sourceBytes.ToArray();
        engineRegion.CopyTo(updated.AsSpan(checked((int)region.Offset)));
        return updated;
    }
}
