using static XeonV3Control.Core.TpmPeiDiagnosticPackage;

namespace XeonV3Control.Core;

internal static class LegacyTpmPeiPackage
{
    internal static byte[] InstallIfCompatible(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token = default)
    {
        State sourceState = Inspect(source, image, token);
        if (!sourceState.Compatible)
        {
            return source.ToArray();
        }
        if (sourceState.Installed && sourceState.Current)
        {
            return source.ToArray();
        }

        byte[] baseline = source.ToArray();
        BiosImage baselineImage = image;
        int sourceObserverSpan = sourceState.Installed ? sourceState.ObserverSpan : 0;

        if (sourceState.Installed)
        {
            baseline = RestoreCleanObserverArea(source, sourceState);
            baselineImage = BiosImageLoader.Analyze(baseline, cancellationToken: token);
            BiosImageLoader.EnsureValidBiosImage(baselineImage);

            State cleaned = Inspect(baseline, baselineImage, token);
            if (!cleaned.Compatible || cleaned.Installed)
            {
                throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
            }
        }

        State cleanState = Inspect(baseline, baselineImage, token);
        if (!cleanState.Compatible || cleanState.Installed)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }

        FirmwareVolume peiVolume = baselineImage.Volumes.Single(volume => volume.Offset == ExpectedPeiVolumeOffset);
        if (!UefiFfsVolumeScanner.TryGetLayout(baseline, peiVolume, out UefiFfsVolumeLayout layout) || layout.EraseByte != byte.MaxValue)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }

        byte[] observer = AdaptPhysicalState(EmbeddedObserver(), layout.EraseByte);
        byte[] output = baseline.ToArray();

        ObserverFileGuid.TryWriteBytes(output.AsSpan(ExpectedAprioriSlotGuidOffset, 16));

        int observerSpan = cleanState.ObserverSpan;
        int newPadOffset = ExpectedObserverOffset + observerSpan;
        int newPadSize = ExpectedOriginalPadSize - observerSpan;
        int carveEnd = newPadOffset + AmiSecureBootSpecification.FfsFileHeaderBytes;
        if (baseline.AsSpan(ExpectedObserverOffset + AmiSecureBootSpecification.FfsFileHeaderBytes,
                carveEnd - (ExpectedObserverOffset + AmiSecureBootSpecification.FfsFileHeaderBytes)).IndexOfAnyExcept(byte.MaxValue) >= 0)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }

        output.AsSpan(ExpectedObserverOffset, carveEnd - ExpectedObserverOffset).Fill(byte.MaxValue);
        observer.CopyTo(output.AsSpan(ExpectedObserverOffset));
        CreatePadHeader(newPadSize, layout.EraseByte).CopyTo(output.AsSpan(newPadOffset));

        ValidateTransition(source, output, image, sourceObserverSpan, expectedInstalled: true, token);
        return output;
    }

    internal static byte[] RemoveIfInstalled(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token = default)
    {
        State state = Inspect(source, image, token);
        if (!state.Compatible || !state.Installed)
        {
            return source.ToArray();
        }

        byte[] output = RestoreCleanObserverArea(source, state);
        ValidateTransition(source, output, image, state.ObserverSpan, expectedInstalled: false, token);
        return output;
    }

    private static byte[] RestoreCleanObserverArea(ReadOnlySpan<byte> source, State state)
    {
        if (!state.Compatible || !state.Installed || state.ObserverSpan <= 0 ||
            state.ObserverSpan >= ExpectedOriginalPadSize)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }

        byte[] output = source.ToArray();
        PeiRamBootGuid.TryWriteBytes(output.AsSpan(ExpectedAprioriSlotGuidOffset, 16));

        int clearLength = state.ObserverSpan + AmiSecureBootSpecification.FfsFileHeaderBytes;
        if (ExpectedObserverOffset > output.Length - clearLength)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }

        output.AsSpan(ExpectedObserverOffset, clearLength).Fill(byte.MaxValue);
        CreatePadHeader(ExpectedOriginalPadSize, byte.MaxValue).CopyTo(output.AsSpan(ExpectedObserverOffset));
        return output;
    }

    private static void ValidateTransition(
        ReadOnlySpan<byte> source,
        ReadOnlySpan<byte> output,
        BiosImage sourceImage,
        int sourceObserverSpan,
        bool expectedInstalled,
        CancellationToken token)
    {
        if (source.Length != output.Length || !OnlyExpectedPrefixChange(source, output))
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }

        int currentObserverSpan = Align(EmbeddedObserver().Length, AmiSecureBootSpecification.FfsAlignmentBytes);
        int observerMutationEnd = ExpectedObserverOffset +
            Math.Max(sourceObserverSpan, currentObserverSpan) + AmiSecureBootSpecification.FfsFileHeaderBytes;
        for (int index = 0; index < source.Length; index++)
        {
            if (source[index] == output[index])
            {
                continue;
            }
            bool apriori = index >= ExpectedAprioriSlotGuidOffset && index < ExpectedAprioriSlotGuidOffset + 16;
            bool observer = index >= ExpectedObserverOffset && index < observerMutationEnd;
            if (!apriori && !observer)
            {
                throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
            }
        }

        if (!source.Slice(ExpectedFixedDataStart, source.Length - ExpectedFixedDataStart)
            .SequenceEqual(output.Slice(ExpectedFixedDataStart, output.Length - ExpectedFixedDataStart)))
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }

        BiosImage result = BiosImageLoader.Analyze(output, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(result);
        if (!sourceImage.Regions.SequenceEqual(result.Regions) || !sourceImage.Volumes.SequenceEqual(result.Volumes))
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }

        State state = Inspect(output, result, token);
        if (!state.Compatible || state.Installed != expectedInstalled ||
            (expectedInstalled && !state.Current))
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }
    }

    private static bool OnlyExpectedPrefixChange(ReadOnlySpan<byte> source, ReadOnlySpan<byte> output)
    {
        if (source.Length != output.Length)
        {
            return false;
        }
        for (int index = 0; index < ExpectedObserverOffset; index++)
        {
            if (source[index] != output[index] &&
                (index < ExpectedAprioriSlotGuidOffset || index >= ExpectedAprioriSlotGuidOffset + 16))
            {
                return false;
            }
        }
        return true;
    }

    private static byte[] CreatePadHeader(int size, byte eraseByte)
    {
        if (eraseByte != byte.MaxValue || size < AmiSecureBootSpecification.FfsFileHeaderBytes || size >= 0xFFFFFF)
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }

        byte[] header = new byte[AmiSecureBootSpecification.FfsFileHeaderBytes];
        header.AsSpan().Fill(eraseByte);
        header[AmiSecureBootSpecification.FfsHeaderChecksumOffset] = 0;
        header[AmiSecureBootSpecification.FfsFileChecksumOffset] = 0xAA;
        header[AmiSecureBootSpecification.FfsTypeOffset] = UefiPiCode.FfsPad;
        header[AmiSecureBootSpecification.FfsAttributesOffset] = 0;
        header[AmiSecureBootSpecification.FfsSizeOffset] = (byte)size;
        header[AmiSecureBootSpecification.FfsSizeOffset + 1] = (byte)(size >> 8);
        header[AmiSecureBootSpecification.FfsSizeOffset + 2] = (byte)(size >> 16);
        header[AmiSecureBootSpecification.FfsStateOffset] = 0xF8;
        if (!UefiFfsChecksum.TryRecalculate(header, AmiSecureBootSpecification.FfsFileHeaderBytes) ||
            !UefiFfsFileParser.TryRead(header, 0, header.Length, eraseByte, out FfsFileHeaderInfo parsed) ||
            parsed.Guid != PadFileGuid || parsed.Type != UefiPiCode.FfsPad || parsed.Size != size)
        {
            // Parser cannot validate a header without its full payload. Validate the header checksum directly instead.
            if (!HeaderChecksumIsValid(header))
            {
                throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
            }
        }
        return header;
    }

    private static bool HeaderChecksumIsValid(ReadOnlySpan<byte> header)
    {
        int sum = 0;
        for (int index = 0; index < header.Length; index++)
        {
            if (index == AmiSecureBootSpecification.FfsFileChecksumOffset || index == AmiSecureBootSpecification.FfsStateOffset)
            {
                continue;
            }
            sum = (sum + header[index]) & byte.MaxValue;
        }
        return sum == 0;
    }
}
