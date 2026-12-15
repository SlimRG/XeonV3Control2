using static XeonV3Control.Core.TpmTxtGetsecProbePackage;

namespace XeonV3Control.Core;

internal static class LegacyTxtGetsecPackage
{
    internal static bool CanFitAfterTail(ReadOnlySpan<byte> source, UefiFfsVolumeLayout layout, long ownerDestination, int ownerSize)
    {
        int ownerOffset = checked((int)ownerDestination);
        int companionOffset = UefiFfsVolumeScanner.Align(
            layout.Start,
            checked(ownerOffset + ownerSize),
            AmiSecureBootSpecification.FfsAlignmentBytes);
        byte[] candidate = CurrentTemplateForEraseByte(layout.EraseByte);
        return companionOffset <= layout.End - candidate.Length &&
            companionOffset <= source.Length - candidate.Length &&
            source.Slice(companionOffset, candidate.Length).IndexOfAnyExcept(layout.EraseByte) < 0;
    }

    internal static byte[] InstallOnVolume(ReadOnlySpan<byte> source, BiosImage image, long volumeOffset, CancellationToken token = default)
    {
        State state = Inspect(source, image);
        if (state.Installed)
        {
            if (state.Current && state.VolumeOffset == volumeOffset)
            {
                return source.ToArray();
            }
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }

        FirmwareVolume volume = image.Volumes.Single(item => item.Offset == volumeOffset);
        if (!UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout))
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }
        byte[] candidate = CurrentTemplateForEraseByte(layout.EraseByte);
        UefiDriverMutationPlan plan = UefiDriverMutationPlanner.PlanAdd(source, image, volumeOffset, candidate, token);
        if (plan.Feasibility != UefiDriverMutationFeasibility.InPlace || plan.DestinationOffset is not long destination)
        {
            throw new InvalidDataException(TpmDebugDriverReason.NoSpace);
        }

        int offset = checked((int)destination);
        if (offset > source.Length - candidate.Length || source.Slice(offset, candidate.Length).IndexOfAnyExcept(layout.EraseByte) >= 0)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }
        byte[] output = source.ToArray();
        candidate.CopyTo(output.AsSpan(offset));
        return output;
    }

    internal static byte[] RemoveIfInstalled(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token = default)
    {
        State state = Inspect(source, image);
        if (!state.Installed)
        {
            return source.ToArray();
        }
        if (state.VolumeOffset is not long volumeOffset || state.FileOffset is not long fileOffset || state.FileSize <= 0)
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }

        UefiDriverInfo driver = image.UefiDrivers.Drivers.Single(item => item.FileGuid == ProbeFileGuid);
        var target = new UefiFfsRemovalTarget(driver.FileGuid, volumeOffset, fileOffset, state.FileSize, driver.FfsType, driver.Sha256);
        UefiFfsRemovalPreflight preflight = UefiFfsMutationPlanner.PlanRemoveExact(source, image, target, token);
        if (!preflight.IsReady)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }
        byte[] output = source.ToArray();
        output.AsSpan(preflight.File.Offset, preflight.File.Size).Fill(preflight.Layout.EraseByte);
        return output;
    }
}
