using static XeonV3Control.Core.TpmRouteFixPackageInspector;

namespace XeonV3Control.Core;

internal enum TpmDebugDriverMutation
{
    None,
    Install,
    Remove
}

internal enum TpmDebugDriverDisposition
{
    NotInstalled,
    Installed,
    Duplicate,
    InstallBlocked,
    AnalysisIncomplete
}

internal sealed record TpmDebugDriverPlan(
    TpmDebugDriverDisposition Disposition,
    TpmDebugDriverMutation Mutation,
    string Reason,
    string SourceImageSha256,
    long? VolumeOffset,
    long? FileOffset,
    int DriverSize)
{
    internal bool CanExecute => Mutation != TpmDebugDriverMutation.None &&
        string.Equals(Reason, TpmDebugDriverReason.None, StringComparison.Ordinal);
}

internal static class LegacyTpmPackageBuilder
{
    public static TpmDebugDriverPlan Plan(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token = default)
    {
        UefiDriverMutationPlanner.EnsureImageMatches(source, image);
        if (image.UefiDrivers.Incomplete)
        {
            return new(TpmDebugDriverDisposition.AnalysisIncomplete, TpmDebugDriverMutation.None,
                TpmDebugDriverReason.Incomplete, image.Sha256, null, null, EmbeddedTemplate().Length);
        }

        TpmRouteFixPackageReport package = InspectInstallation(source, image, token);
        UefiDriverInfo[] existing = image.UefiDrivers.Drivers
            .Where(driver => driver.FileGuid == TpmFirmwareInspector.LegacyDiagnosticFileGuid)
            .ToArray();
        if (existing.Length == 0 && package.AnyComponentPresent)
        {
            return new(TpmDebugDriverDisposition.Duplicate, TpmDebugDriverMutation.None,
                TpmDebugDriverReason.Duplicate, image.Sha256, null, null, EmbeddedTemplate().Length);
        }
        if (existing.Length > 1)
        {
            return new(TpmDebugDriverDisposition.Duplicate, TpmDebugDriverMutation.None,
                TpmDebugDriverReason.Duplicate, image.Sha256, null, null, EmbeddedTemplate().Length);
        }
        UefiDriverInfo[] getsecExisting = image.UefiDrivers.Drivers
            .Where(driver => driver.FileGuid == TpmTxtGetsecProbePackage.ProbeFileGuid)
            .ToArray();
        if (getsecExisting.Length > 1)
        {
            return new(TpmDebugDriverDisposition.Duplicate, TpmDebugDriverMutation.None,
                TpmDebugDriverReason.Duplicate, image.Sha256, null, null, EmbeddedTemplate().Length);
        }
        if (existing.Length == 1)
        {
            UefiDriverInfo driver = existing[0];
            return new(TpmDebugDriverDisposition.Installed, TpmDebugDriverMutation.Remove,
                TpmDebugDriverReason.None, image.Sha256, driver.VolumeOffset, driver.FileOffset, driver.FileSize);
        }

        // A companion without the owner debug DXE indicates an incomplete/foreign mutation.
        // Do not silently stack a new package on top of that state.
        if (getsecExisting.Length == 1)
        {
            return new(TpmDebugDriverDisposition.Duplicate, TpmDebugDriverMutation.None,
                TpmDebugDriverReason.Duplicate, image.Sha256, null, null, EmbeddedTemplate().Length);
        }

        byte[] template = EmbeddedTemplate();
        UefiDriverMutationPlan? best = null;
        int bestDriverCount = -1;
        foreach (FirmwareVolume volume in image.Volumes.OrderByDescending(volume => volume.Length))
        {
            token.ThrowIfCancellationRequested();
            if (!UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout))
            {
                continue;
            }
            byte[] candidate = AdaptPhysicalState(template, layout.EraseByte);
            UefiDriverMutationPlan mutation = UefiDriverMutationPlanner.PlanAdd(source, image, volume.Offset, candidate, token);
            if (mutation.Feasibility == UefiDriverMutationFeasibility.InPlace && mutation.DestinationOffset is long destination)
            {
                int previewOffset = checked((int)destination);
                if (previewOffset > source.Length - candidate.Length ||
                    source.Slice(previewOffset, candidate.Length).IndexOfAnyExcept(layout.EraseByte) >= 0)
                {
                    continue;
                }

                // Stage 47 packages the GETSEC query as a separate minimal ReadyToBoot DXE.
                // The owner DXE is itself appended at the FV tail, so the companion's
                // exact post-owner position can be proven without reparsing the image.
                if (!LegacyTxtGetsecPackage.CanFitAfterTail(source, layout, destination, candidate.Length))
                {
                    continue;
                }

                int driverCount = image.UefiDrivers.Drivers.Count(driver => driver.VolumeOffset == volume.Offset);
                // Prefer the FV that already hosts the active DXE population; only then minimize unused tail space.
                if (best is null || driverCount > bestDriverCount ||
                    (driverCount == bestDriverCount && mutation.AvailableBytes < best.AvailableBytes))
                {
                    best = mutation;
                    bestDriverCount = driverCount;
                }
            }
        }

        return best is null
            ? new(TpmDebugDriverDisposition.InstallBlocked, TpmDebugDriverMutation.None,
                TpmDebugDriverReason.NoSpace, image.Sha256, null, null, template.Length)
            : new(TpmDebugDriverDisposition.NotInstalled, TpmDebugDriverMutation.Install,
                TpmDebugDriverReason.None, image.Sha256, best.VolumeOffset, best.DestinationOffset, best.NewFileSize);
    }

    public static byte[] Apply(ReadOnlySpan<byte> source, TpmDebugDriverPlan requestedPlan, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(requestedPlan);
        token.ThrowIfCancellationRequested();
        FirmwareMutationFileIo.VerifySha256(source, requestedPlan.SourceImageSha256, TpmDebugDriverReason.SourceChanged);

        BiosImage sourceImage = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(sourceImage);
        TpmDebugDriverPlan fresh = Plan(source, sourceImage, token);
        if (!fresh.CanExecute || fresh.Mutation != requestedPlan.Mutation || fresh.VolumeOffset != requestedPlan.VolumeOffset ||
            fresh.FileOffset != requestedPlan.FileOffset || fresh.DriverSize != requestedPlan.DriverSize)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }

        byte[] output = requestedPlan.Mutation switch
        {
            TpmDebugDriverMutation.Install => Install(source, sourceImage, fresh, token),
            TpmDebugDriverMutation.Remove => Remove(source, sourceImage, fresh, token),
            _ => throw new InvalidDataException(TpmDebugDriverReason.SourceChanged)
        };
        ValidateOutput(source, output, sourceImage, requestedPlan.Mutation, token);
        return output;
    }

    private static byte[] Install(ReadOnlySpan<byte> source, BiosImage image, TpmDebugDriverPlan plan, CancellationToken token)
    {
        FirmwareVolume volume = image.Volumes.Single(item => item.Offset == plan.VolumeOffset);
        if (!UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout))
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }
        byte[] candidate = AdaptPhysicalState(EmbeddedTemplate(), layout.EraseByte);
        UefiDriverMutationPlan mutation = UefiDriverMutationPlanner.PlanAdd(source, image, volume.Offset, candidate, token);
        if (mutation.Feasibility != UefiDriverMutationFeasibility.InPlace || mutation.DestinationOffset is not long destination ||
            destination != plan.FileOffset || candidate.Length != plan.DriverSize)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }

        int offset = checked((int)destination);
        if (offset > source.Length - candidate.Length || source.Slice(offset, candidate.Length).IndexOfAnyExcept(layout.EraseByte) >= 0)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }
        byte[] output = source.ToArray();
        candidate.CopyTo(output.AsSpan(offset));

        BiosImage withDxe = BiosImageLoader.Analyze(output, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(withDxe);
        output = LegacyTxtGetsecPackage.InstallOnVolume(output, withDxe, volume.Offset, token);

        BiosImage withGetsec = BiosImageLoader.Analyze(output, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(withGetsec);
        return LegacyTpmPeiPackage.InstallIfCompatible(output, withGetsec, token);
    }

    private static byte[] Remove(ReadOnlySpan<byte> source, BiosImage image, TpmDebugDriverPlan plan, CancellationToken token)
    {
        // Remove the Stage 47 companion first so a tail file is never stranded beyond
        // an erased owner-DXE slot in old AMI FV layouts. Older packages legitimately
        // have no companion and pass through unchanged.
        byte[] output = LegacyTxtGetsecPackage.RemoveIfInstalled(source, image, token);
        BiosImage withoutGetsec = BiosImageLoader.Analyze(output, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(withoutGetsec);

        UefiDriverInfo driver = withoutGetsec.UefiDrivers.Drivers.Single(item =>
            item.FileGuid == TpmFirmwareInspector.LegacyDiagnosticFileGuid &&
            item.VolumeOffset == plan.VolumeOffset && item.FileOffset == plan.FileOffset);
        var target = new UefiFfsRemovalTarget(driver.FileGuid, driver.VolumeOffset, driver.FileOffset,
            driver.FileSize, driver.FfsType, driver.Sha256);
        UefiFfsRemovalPreflight preflight = UefiFfsMutationPlanner.PlanRemoveExact(output, withoutGetsec, target, token);
        if (!preflight.IsReady)
        {
            throw new InvalidDataException(TpmDebugDriverReason.SourceChanged);
        }
        output.AsSpan(preflight.File.Offset, preflight.File.Size).Fill(preflight.Layout.EraseByte);

        BiosImage withoutDxe = BiosImageLoader.Analyze(output, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(withoutDxe);
        return LegacyTpmPeiPackage.RemoveIfInstalled(output, withoutDxe, token);
    }

    private static void ValidateOutput(
        ReadOnlySpan<byte> source,
        ReadOnlySpan<byte> output,
        BiosImage sourceImage,
        TpmDebugDriverMutation mutation,
        CancellationToken token)
    {
        if (output.Length != source.Length)
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }
        BiosImage result = BiosImageLoader.Analyze(output, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(result);
        int sourceCount = sourceImage.UefiDrivers.Drivers.Count(d => d.FileGuid == TpmFirmwareInspector.LegacyDiagnosticFileGuid);
        int resultCount = result.UefiDrivers.Drivers.Count(d => d.FileGuid == TpmFirmwareInspector.LegacyDiagnosticFileGuid);
        int expected = mutation == TpmDebugDriverMutation.Install ? sourceCount + 1 : sourceCount - 1;
        if (resultCount != expected || result.UefiDrivers.Incomplete ||
            !sourceImage.Regions.SequenceEqual(result.Regions) || !sourceImage.Volumes.SequenceEqual(result.Volumes))
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }

        TpmPeiDiagnosticPackage.State sourcePei = TpmPeiDiagnosticPackage.Inspect(source, sourceImage, token);
        TpmPeiDiagnosticPackage.State resultPei = TpmPeiDiagnosticPackage.Inspect(output, result, token);
        if (sourcePei.Compatible || resultPei.Compatible)
        {
            bool expectedPeiInstalled = mutation == TpmDebugDriverMutation.Install;
            if (!resultPei.Compatible || resultPei.Installed != expectedPeiInstalled ||
                (expectedPeiInstalled && !resultPei.Current))
            {
                throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
            }
        }

        TpmTxtGetsecProbePackage.State resultGetsec = TpmTxtGetsecProbePackage.Inspect(output, result);
        bool expectedGetsecInstalled = mutation == TpmDebugDriverMutation.Install;
        if (resultGetsec.Installed != expectedGetsecInstalled ||
            (expectedGetsecInstalled && (!resultGetsec.Current || resultGetsec.VolumeOffset != result.UefiDrivers.Drivers
                .Single(d => d.FileGuid == TpmFirmwareInspector.LegacyDiagnosticFileGuid).VolumeOffset)))
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }

        var sourceOther = sourceImage.UefiDrivers.Drivers
            .Where(d => d.FileGuid != TpmFirmwareInspector.LegacyDiagnosticFileGuid &&
                d.FileGuid != TpmPeiDiagnosticPackage.ObserverFileGuid &&
                d.FileGuid != TpmTxtGetsecProbePackage.ProbeFileGuid)
            .Select(DriverIdentity).OrderBy(v => v, StringComparer.Ordinal).ToArray();
        var resultOther = result.UefiDrivers.Drivers
            .Where(d => d.FileGuid != TpmFirmwareInspector.LegacyDiagnosticFileGuid &&
                d.FileGuid != TpmPeiDiagnosticPackage.ObserverFileGuid &&
                d.FileGuid != TpmTxtGetsecProbePackage.ProbeFileGuid)
            .Select(DriverIdentity).OrderBy(v => v, StringComparer.Ordinal).ToArray();
        if (!sourceOther.SequenceEqual(resultOther, StringComparer.Ordinal))
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }
    }

    private static string DriverIdentity(UefiDriverInfo d) =>
        $"{d.FileGuid:D}|{d.VolumeOffset:X}|{d.FileOffset:X}|{d.FileSize:X}|{d.FfsType:X2}|{d.Sha256}";
}
