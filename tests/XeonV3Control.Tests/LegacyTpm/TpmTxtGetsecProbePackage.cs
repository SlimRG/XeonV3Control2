namespace XeonV3Control.Core;

/// <summary>Recognizes the archived GETSEC DXE companion that runs at ReadyToBoot.</summary>
internal static class TpmTxtGetsecProbePackage
{
    internal static readonly Guid ProbeFileGuid = new("2e877599-03cb-4eff-b0fe-afee617bae0a");

    private const string ResourceFolder = "Firmware.TpmDebug";
    private const string ResourceFile = "XeonV3TxtGetsecProbe.ffs";

    internal readonly record struct State(bool Installed, bool Current, long? VolumeOffset, long? FileOffset, int FileSize);

    internal static State Inspect(ReadOnlySpan<byte> source, BiosImage image)
    {
        UefiDriverMutationPlanner.EnsureImageMatches(source, image);
        UefiDriverInfo[] matches = image.UefiDrivers.Drivers
            .Where(driver => driver.FileGuid == ProbeFileGuid)
            .ToArray();
        if (matches.Length != 1)
        {
            return new(matches.Length != 0, false, null, null, 0);
        }

        UefiDriverInfo driver = matches[0];
        FirmwareVolume? volume = image.Volumes.SingleOrDefault(item => item.Offset == driver.VolumeOffset);
        if (volume is null || !UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout))
        {
            return new(true, false, driver.VolumeOffset, driver.FileOffset, driver.FileSize);
        }

        byte[] current = AdaptPhysicalState(EmbeddedTemplate(), layout.EraseByte);
        bool exact = driver.FileOffset >= 0 && driver.FileSize == current.Length &&
            driver.FileOffset <= source.Length - driver.FileSize &&
            source.Slice(checked((int)driver.FileOffset), driver.FileSize).SequenceEqual(current);
        return new(true, exact, driver.VolumeOffset, driver.FileOffset, driver.FileSize);
    }

    internal static byte[] CurrentTemplateForEraseByte(byte eraseByte) =>
        AdaptPhysicalState(EmbeddedTemplate(), eraseByte);

    private static byte[] EmbeddedTemplate()
    {
        string resourceName = EmbeddedResourceNames.File(ResourceFolder, ResourceFile);
        using Stream stream = typeof(TpmTxtGetsecProbePackage).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static byte[] AdaptPhysicalState(ReadOnlySpan<byte> template, byte eraseByte)
    {
        byte[] candidate = template.ToArray();
        byte logical = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        candidate[AmiSecureBootSpecification.FfsStateOffset] = eraseByte == byte.MaxValue
            ? unchecked((byte)~logical)
            : logical;
        if (!UefiFfsChecksum.TryRecalculate(candidate, AmiSecureBootSpecification.FfsFileHeaderBytes) ||
            !UefiFfsFileParser.TryRead(candidate, 0, candidate.Length, eraseByte, out FfsFileHeaderInfo header) ||
            header.Guid != ProbeFileGuid || header.Type != UefiPiCode.FfsDriver || header.State != FfsFileState.DataValid)
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }
        return candidate;
    }
}
