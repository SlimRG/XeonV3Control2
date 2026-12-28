using System.Security.Cryptography;

namespace XeonV3Control.Core;

public enum StartupLogoStatus
{
    NotFound,
    Unsupported,
    Present,
    Blanked
}

public sealed record StartupLogoInfo(
    StartupLogoStatus Status,
    int Width = 0,
    int Height = 0,
    int BitsPerPixel = 0,
    int Size = 0)
{
    public static StartupLogoInfo Missing => new(StartupLogoStatus.NotFound);
    public static StartupLogoInfo Unsupported => new(StartupLogoStatus.Unsupported);
}

/// <summary>Fail-closed AMI startup-logo replacement for the recognized Logo FFS.</summary>
public static class StartupLogoImageUpdater
{
    // AMI Logo FFS: a guided LZMA stream holding a RAW section with Logo.bmp and its UI section.
    public static readonly Guid LogoFileGuid = new("7bb28b99-61bb-11d5-9a5d-0090273fc14d");
    private const byte RawSectionType = 0x19;

    public static async Task<StartupLogoInfo> InspectAsync(BiosImage image, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(image.FilePath, token);
        FirmwareMutationFileIo.VerifySha256(source, image.Sha256, OperationError.PersonalizationSourceChanged);
        return Inspect(source, image, token);
    }

    public static async Task<byte[]> ReadAsync(BiosImage image, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(image.FilePath, token);
        FirmwareMutationFileIo.VerifySha256(source, image.Sha256, OperationError.PersonalizationSourceChanged);
        if (!TryReadLogo(source, image, token, out _, out byte[] bmp, out _))
        {
            throw new InvalidDataException(OperationError.PersonalizationUnsupported);
        }
        return bmp;
    }

    public static Task<BiosImage> ReplaceAsync(
        string sourcePath,
        string destinationPath,
        BiosImage sourceImage,
        ReadOnlyMemory<byte> bmp,
        CancellationToken token = default) => MutateAsync(sourcePath, destinationPath, sourceImage, bmp, null, 0, 0, token);

    public static Task<BiosImage> ReplacePixelsAsync(
        string sourcePath,
        string destinationPath,
        BiosImage sourceImage,
        ReadOnlyMemory<byte> bgra,
        int width,
        int height,
        CancellationToken token = default) => MutateAsync(sourcePath, destinationPath, sourceImage, null, bgra, width, height, token);

    public static Task<BiosImage> RemoveAsync(
        string sourcePath,
        string destinationPath,
        BiosImage sourceImage,
        CancellationToken token = default) => MutateAsync(sourcePath, destinationPath, sourceImage, null, null, 0, 0, token);

    internal static StartupLogoInfo Inspect(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token)
    {
        TryReadLogo(source, image, token, out _, out _, out StartupLogoInfo info);
        return info;
    }

    private static async Task<BiosImage> MutateAsync(
        string sourcePath,
        string destinationPath,
        BiosImage sourceImage,
        ReadOnlyMemory<byte>? bmp,
        ReadOnlyMemory<byte>? bgra,
        int width,
        int height,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(sourceImage);

        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, sourceImage.Sha256, OperationError.PersonalizationSourceChanged);
        if (!TryReadLogo(source, sourceImage, token, out AmiLzmaFfsEditor.LocatedFile located, out byte[] current, out StartupLogoInfo info))
        {
            throw new InvalidDataException(OperationError.PersonalizationUnsupported);
        }

        byte[] replacement;
        if (bmp is { } input)
        {
            // Only RemoveAsync can blank the logo. An empty or malformed import is an error.
            if (input.Length != current.Length)
                throw new InvalidDataException(OperationError.PersonalizationInvalidLogo);
            replacement = input.ToArray();
        }
        else if (bgra is { } pixels)
        {
            replacement = StartupLogoBitmap.Render(current, pixels.Span, width, height, token);
        }
        else
        {
            replacement = StartupLogoBitmap.Blank(current);
        }
        if (!StartupLogoBitmap.TryRead(replacement, out StartupLogoInfo imported) || imported != info)
            throw new InvalidDataException(OperationError.PersonalizationInvalidLogo);

        // Fixed-size BMP replacement preserves all other sections and their original padding.
        // If the recompressed LZMA stream grows beyond the original slot, relocate only this
        // non-fixed logo FFS into erased tail space of the same volume instead of failing.
        byte[] candidate;
        bool relocate = false;
        try
        {
            candidate = AmiLzmaFfsEditor.RewriteExpandedSectionStreamCandidates(
                source.AsSpan(located.File.Offset, located.File.Size), expanded =>
                {
                    if (!TryReadRawLogo(expanded, out int offset, out int length) || length != replacement.Length)
                        throw new InvalidDataException(OperationError.PersonalizationUnsupported);
                    replacement.CopyTo(expanded, offset);
                    return [expanded];
                }, token, exhaustive: false);
        }
        catch (InvalidDataException error) when (error.Message == OperationError.PersonalizationSpace)
        {
            candidate = AmiLzmaFfsEditor.RepackExpandedSectionStreamForRelocation(
                source.AsSpan(located.File.Offset, located.File.Size), expanded =>
                {
                    if (!TryReadRawLogo(expanded, out int offset, out int length) || length != replacement.Length)
                        throw new InvalidDataException(OperationError.PersonalizationUnsupported);
                    replacement.CopyTo(expanded, offset);
                    return expanded;
                }, token);
            relocate = true;
        }

        byte[] updated = relocate
            ? UefiFirmwareVolumeRebuilder.RelocateReplacement(
                source, sourceImage,
                new UefiDriverMutationTarget(located.File.Guid, located.Volume.Offset,
                    located.File.Offset, located.Sha256),
                candidate, token)
            : ApplyReplacement(source, sourceImage, located, candidate, token);
        BiosImage inspected = BiosImageLoader.Analyze(updated, Path.GetFullPath(destinationPath), token);
        BiosImageLoader.EnsureValidBiosImage(inspected);
        if (!TryReadLogo(updated, inspected, token, out _, out byte[] verified, out _) ||
            !verified.AsSpan().SequenceEqual(replacement))
            throw new InvalidDataException(OperationError.PersonalizationOutputInvalid);

        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(destinationPath, updated, token);
        return inspected;
    }

    private static bool TryReadLogo(
        ReadOnlySpan<byte> source,
        BiosImage image,
        CancellationToken token,
        out AmiLzmaFfsEditor.LocatedFile located,
        out byte[] bmp,
        out StartupLogoInfo info)
    {
        located = default;
        bmp = [];
        info = StartupLogoInfo.Missing;
        if (!AmiLzmaFfsEditor.TryLocateUniqueFile(source, image, LogoFileGuid, token, out located))
        {
            return false;
        }
        byte[] ffs = source.Slice(located.File.Offset, located.File.Size).ToArray();
        if (!AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
                ffs, token, out byte[] expanded, out _, out _, out _) ||
            !TryReadRawLogo(expanded, out int offset, out int length))
        {
            info = StartupLogoInfo.Unsupported;
            return false;
        }
        ReadOnlySpan<byte> raw = expanded.AsSpan(offset, length);
        if (!StartupLogoBitmap.TryRead(raw, out info)) return false;
        if (StartupLogoBitmap.IsBlank(raw)) info = info with { Status = StartupLogoStatus.Blanked };
        bmp = raw.ToArray();
        return true;
    }

    internal static bool TryReadRawLogo(ReadOnlySpan<byte> expanded, out int offset, out int length)
    {
        offset = length = 0;
        int cursor = 0;
        while (cursor < expanded.Length)
        {
            ReadOnlySpan<byte> section = expanded[cursor..];
            if (section.Length < 4) return false;
            int size = section[0] | section[1] << 8 | section[2] << 16;
            if (size < 4 || size > section.Length || size == 0xffffff) return false;
            if (section[3] == RawSectionType)
            {
                if (offset != 0) return false;
                offset = cursor + 4;
                length = size - 4;
            }
            cursor += (size + 3) & ~3;
        }
        return length > 0;
    }

    private static byte[] ApplyReplacement(
        ReadOnlySpan<byte> source,
        BiosImage sourceImage,
        AmiLzmaFfsEditor.LocatedFile located,
        ReadOnlySpan<byte> candidate,
        CancellationToken token)
    {
        UefiDriverMutationPlanner.EnsureImageMatches(source, sourceImage);
        token.ThrowIfCancellationRequested();
        if (!UefiFfsVolumeScanner.TryGetLayout(source, located.Volume, out UefiFfsVolumeLayout layout) ||
            !UefiFfsVolumeScanner.TryReadFiles(
                source, located.Volume, token,
                out UefiFfsVolumeLayout sourceLayout,
                out IReadOnlyList<UefiFfsFileLocation> sourceFiles) ||
            !sourceFiles.Contains(located.File) ||
            sourceLayout != layout ||
            !UefiFfsFileParser.TryRead(candidate, 0, candidate.Length, layout.EraseByte, out FfsFileHeaderInfo candidateHeader) ||
            candidateHeader.Size != candidate.Length ||
            candidateHeader.State != FfsFileState.DataValid ||
            candidateHeader.Guid != located.File.Guid ||
            candidateHeader.Type != located.File.Type ||
            candidateHeader.Attributes != located.File.Attributes ||
            candidateHeader.HeaderSize != located.File.HeaderSize)
        {
            throw new InvalidDataException(OperationError.PersonalizationUnsupported);
        }
        string sourceTargetSha = Convert.ToHexString(SHA256.HashData(source.Slice(located.File.Offset, located.File.Size)));
        if (!string.Equals(sourceTargetSha, located.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(OperationError.PersonalizationSourceChanged);
        }
        if (candidate.Length > located.File.NextOffset - located.File.Offset ||
            located.File.NextOffset > layout.End)
        {
            throw new InvalidDataException(OperationError.PersonalizationSpace);
        }
        // Local to the original FFS allocation: no neighbouring file moves.
        byte[] output = source.ToArray();
        candidate.CopyTo(output.AsSpan(located.File.Offset));
        output.AsSpan(
                located.File.Offset + candidate.Length,
                located.File.NextOffset - located.File.Offset - candidate.Length)
            .Fill(layout.EraseByte);
        return output;
    }
}
