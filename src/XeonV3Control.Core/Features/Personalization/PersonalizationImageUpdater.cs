using System.Security.Cryptography;

namespace XeonV3Control.Core;

/// <summary>Fail-closed startup-beeper mutation for recognized AMI X99 layouts.</summary>
public static class PersonalizationImageUpdater
{
    public static async Task<BiosImage> SetStartupBeeperDisabledAsync(
        string sourcePath,
        string destinationPath,
        BiosImage sourceImage,
        bool disabled,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(sourceImage);

        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, sourceImage.Sha256, OperationError.PersonalizationSourceChanged);
        if (!PersonalizationInspector.TryLocateBeeperFunction(
                source,
                sourceImage,
                token,
                out AmiLzmaFfsEditor.LocatedFile located,
                out AmiLzmaFfsEditor.SectionInfo peSection,
                out byte[] sourceExpanded,
                out int functionOffset,
                out StartupBeeperStatus currentStatus) ||
            currentStatus is not (StartupBeeperStatus.Enabled or StartupBeeperStatus.Disabled or StartupBeeperStatus.LegacyPatch) ||
            (currentStatus == StartupBeeperStatus.LegacyPatch && disabled))
        {
            throw new InvalidDataException(OperationError.PersonalizationBeeperUnsupported);
        }
        if (currentStatus == (disabled ? StartupBeeperStatus.Disabled : StartupBeeperStatus.Enabled))
        {
            throw new InvalidDataException(OperationError.PersonalizationBeeperAlreadySet);
        }

        int targetOffset = functionOffset;
        IReadOnlyList<byte[]> patches;
        if (disabled)
        {
            if (!PersonalizationInspector.TryBuildBeeperDisablePatches(
                    sourceExpanded, peSection, functionOffset, out patches))
            {
                throw new InvalidDataException(OperationError.PersonalizationBeeperUnsupported);
            }
        }
        else
        {
            if (!PersonalizationInspector.TryBuildBeeperEnablePatch(
                    sourceExpanded, peSection, functionOffset, out targetOffset, out byte[] restore))
            {
                throw new InvalidDataException(OperationError.PersonalizationBeeperUnsupported);
            }
            patches = [restore];
        }

        int patchOffset = checked(peSection.Offset + peSection.HeaderSize + targetOffset);
        byte[] candidate = AmiLzmaFfsEditor.RewriteExpandedSectionStreamCandidates(
            source.AsSpan(located.File.Offset, located.File.Size),
            expanded =>
            {
                if (!expanded.AsSpan().SequenceEqual(sourceExpanded))
                {
                    throw new InvalidDataException(OperationError.PersonalizationSourceChanged);
                }
                var variants = new List<byte[]>(patches.Count);
                foreach (byte[] patch in patches)
                {
                    token.ThrowIfCancellationRequested();
                    byte[] rewritten = expanded.ToArray();
                    patch.CopyTo(rewritten, patchOffset);
                    variants.Add(rewritten);
                }
                return variants;
            },
            token, exhaustive: false);

        byte[] updated = ApplyReplacement(source, sourceImage, located, candidate, token);
        BiosImage inspected = BiosImageLoader.Analyze(updated, Path.GetFullPath(destinationPath), token);
        BiosImageLoader.EnsureValidBiosImage(inspected);
        StartupBeeperStatus expectedStatus = disabled ? StartupBeeperStatus.Disabled : StartupBeeperStatus.Enabled;
        if (inspected.Personalization.Beeper.Status != expectedStatus)
        {
            throw new InvalidDataException(OperationError.PersonalizationOutputInvalid);
        }

        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(destinationPath, updated, token);
        BiosImage diskImage = await BiosImageLoader.LoadValidatedAsync(destinationPath, token);
        if (!string.Equals(diskImage.Sha256, inspected.Sha256, StringComparison.OrdinalIgnoreCase) ||
            diskImage.Personalization.Beeper.Status != expectedStatus)
        {
            throw new InvalidDataException(OperationError.PersonalizationOutputInvalid);
        }
        return diskImage;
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
                source,
                located.Volume,
                token,
                out UefiFfsVolumeLayout sourceLayout,
                out IReadOnlyList<UefiFfsFileLocation> sourceFiles) ||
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

        string sourceTargetSha = Convert.ToHexString(
            SHA256.HashData(source.Slice(located.File.Offset, located.File.Size)));
        if (!string.Equals(sourceTargetSha, located.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(OperationError.PersonalizationSourceChanged);
        }

        int candidateNext = UefiFfsVolumeScanner.Align(
            layout.Start,
            checked(located.File.Offset + candidate.Length),
            AmiSecureBootSpecification.FfsAlignmentBytes);
        if (candidateNext != located.File.NextOffset ||
            located.File.NextOffset > layout.End ||
            candidate.Length > located.File.NextOffset - located.File.Offset)
        {
            throw new InvalidDataException(OperationError.PersonalizationSpace);
        }

        // This mutation is intentionally local to the original FFS allocation. No neighbouring file
        // moves, no DXE dispatch order changes, and no opaque/freeform file needs to be reclassified.
        byte[] output = source.ToArray();
        candidate.CopyTo(output.AsSpan(located.File.Offset));
        output.AsSpan(
                located.File.Offset + candidate.Length,
                located.File.NextOffset - located.File.Offset - candidate.Length)
            .Fill(layout.EraseByte);

        if (!source[..located.File.Offset].SequenceEqual(output.AsSpan(0, located.File.Offset)) ||
            !source[located.File.NextOffset..].SequenceEqual(output.AsSpan(located.File.NextOffset)))
        {
            throw new InvalidDataException(OperationError.PersonalizationOutputInvalid);
        }

        if (!UefiFfsVolumeScanner.TryReadFiles(
                output,
                located.Volume,
                token,
                out UefiFfsVolumeLayout outputLayout,
                out IReadOnlyList<UefiFfsFileLocation> outputFiles) ||
            outputLayout != layout ||
            sourceFiles.Count != outputFiles.Count)
        {
            throw new InvalidDataException(OperationError.PersonalizationOutputInvalid);
        }

        bool targetValidated = false;
        for (int index = 0; index < sourceFiles.Count; index++)
        {
            UefiFfsFileLocation before = sourceFiles[index];
            UefiFfsFileLocation after = outputFiles[index];
            bool target = before.Offset == located.File.Offset && before.Guid == located.File.Guid;
            if (target)
            {
                if (targetValidated ||
                    after.Offset != before.Offset ||
                    after.NextOffset != before.NextOffset ||
                    after.Guid != before.Guid ||
                    after.Type != before.Type ||
                    after.Attributes != before.Attributes ||
                    after.HeaderSize != before.HeaderSize ||
                    after.State != FfsFileState.DataValid ||
                    after.Size != candidate.Length ||
                    !output.AsSpan(after.Offset, after.Size).SequenceEqual(candidate))
                {
                    throw new InvalidDataException(OperationError.PersonalizationOutputInvalid);
                }
                targetValidated = true;
                continue;
            }

            if (after != before ||
                !source.Slice(before.Offset, before.Size).SequenceEqual(output.AsSpan(after.Offset, after.Size)))
            {
                throw new InvalidDataException(OperationError.PersonalizationOutputInvalid);
            }
        }

        if (!targetValidated)
        {
            throw new InvalidDataException(OperationError.PersonalizationOutputInvalid);
        }
        return output;
    }

}
