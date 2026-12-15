using System.Security.Cryptography;

namespace XeonV3Control.Core;

public sealed record TurboBoostSetupPlan(
    string SourceImageSha256,
    int CpuPatchCount,
    int RemovableCpuPatchCount,
    TurboCheckDriverPlan DriverPlan,
    TurboBoostCStateDefaults CStateDefaults,
    string Reason)
{
    public bool RemovesCpuPatch => CpuPatchCount != 0;
    public bool UpdatesCStates => CStateDefaults == TurboBoostCStateDefaults.NeedsUpdate;

    public bool CanExecute =>
        string.Equals(Reason, TurboCheckDriverReason.None, StringComparison.Ordinal) &&
        (RemovesCpuPatch || DriverPlan.CanExecute || UpdatesCStates);
}

/// <summary>
/// Atomically removes every supported Xeon E5 v3 CPU patch and ensures that the owned TurboBoost
/// UEFI driver is current and the standard C-state defaults are configured. Commits a verified copy.
/// </summary>
public static class TurboBoostSetupImageUpdater
{
    public static bool IsPrepared(BiosImage image) =>
        !image.TurboBoostUnlock.Incomplete &&
        !image.UefiDrivers.Incomplete &&
        !image.TurboBoostUnlock.HasXeonE5V3CpuPatch &&
        image.NestedTurboDxe is not { Incomplete: true } and not { Unlock.HasXeonE5V3CpuPatch: true } &&
        image.CStateDefaults == TurboBoostCStateDefaults.Configured &&
        TurboCheckDriverImageUpdater.AnalysisHasCurrentInstallation(image);

    public static TurboBoostSetupPlan Plan(
        ReadOnlySpan<byte> source,
        BiosImage image,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        TurboCheckDriverPlan driverPlan = TurboCheckDriverImageUpdater.Plan(
            source,
            image,
            TurboCheckDriverRequest.EnsureCurrent,
            token);
        int patchCount = image.TurboBoostUnlock.XeonE5V3CpuPatches.Count;
        int removablePatchCount = image.TurboBoostUnlock.RemovableXeonE5V3CpuPatchCount;

        if (image.TurboBoostUnlock.Incomplete)
        {
            return Blocked(image, patchCount, removablePatchCount, driverPlan, TurboCheckDriverReason.Incomplete);
        }
        if (image.NestedTurboDxe is { Unlock.HasXeonE5V3CpuPatch: true })
        {
            return Blocked(image, patchCount, removablePatchCount, driverPlan, OperationError.CpuPatchRemovalUnsupported);
        }
        if (patchCount != removablePatchCount)
        {
            CpuPatchRemovalPlan? blocked = image.TurboBoostUnlock.CpuPatchRemovalPlans
                .FirstOrDefault(item => !item.CanApply);
            string blockedReason = blocked is null
                ? OperationError.CpuPatchRemovalUnsupported
                : "CpuPatchRemovalReason" + blocked.Reason;
            return Blocked(image, patchCount, removablePatchCount, driverPlan, blockedReason);
        }
        if (!driverPlan.CanExecute &&
            !string.Equals(driverPlan.Reason, TurboCheckDriverReason.AlreadyCurrent, StringComparison.Ordinal))
        {
            return Blocked(image, patchCount, removablePatchCount, driverPlan, driverPlan.Reason);
        }

        if (image.CStateDefaults == TurboBoostCStateDefaults.Unsupported)
        {
            return Blocked(image, patchCount, removablePatchCount, driverPlan, OperationError.TurboBoostCStateUnsupported);
        }

        string reason = patchCount == 0 && !driverPlan.CanExecute &&
            image.CStateDefaults == TurboBoostCStateDefaults.Configured
            ? TurboCheckDriverReason.AlreadyCurrent
            : TurboCheckDriverReason.None;
        return new(image.Sha256, patchCount, removablePatchCount, driverPlan, image.CStateDefaults, reason);
    }

    /// <summary>Returns a modified copy. The input span is never mutated.</summary>
    public static byte[] Apply(
        ReadOnlySpan<byte> source,
        TurboBoostSetupPlan requestedPlan,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(requestedPlan);
        token.ThrowIfCancellationRequested();
        FirmwareMutationFileIo.VerifySha256(
            source,
            requestedPlan.SourceImageSha256,
            TurboCheckDriverReason.SourceChanged);

        BiosImage sourceImage = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(sourceImage);
        TurboBoostSetupPlan fresh = Plan(source, sourceImage, token);
        if (!fresh.CanExecute || fresh != requestedPlan)
        {
            throw new InvalidDataException(
                string.Equals(fresh.Reason, TurboCheckDriverReason.None, StringComparison.Ordinal)
                    ? TurboCheckDriverReason.SourceChanged
                    : fresh.Reason);
        }

        byte[] updated = source.ToArray();
        BiosImage updatedImage = sourceImage;
        int remaining = requestedPlan.CpuPatchCount;
        while (remaining != 0)
        {
            token.ThrowIfCancellationRequested();
            CpuPatchRemovalPlan patchPlan = updatedImage.TurboBoostUnlock.CpuPatchRemovalPlans
                .FirstOrDefault(item => item.CanApply)
                ?? throw new InvalidDataException(OperationError.CpuPatchRemovalUnsupported);
            updated = CpuPatchImageUpdater.Remove(updated, patchPlan, token);
            updatedImage = BiosImageLoader.Analyze(updated, cancellationToken: token);
            BiosImageLoader.EnsureValidBiosImage(updatedImage);
            int next = updatedImage.TurboBoostUnlock.XeonE5V3CpuPatches.Count;
            if (next >= remaining)
            {
                throw new InvalidDataException(OperationError.CpuPatchOutputInvalid);
            }
            remaining = next;
        }

        TurboCheckDriverPlan driverPlan = TurboCheckDriverImageUpdater.Plan(
            updated,
            updatedImage,
            TurboCheckDriverRequest.EnsureCurrent,
            token);
        if (driverPlan.CanExecute)
        {
            updated = TurboCheckDriverImageUpdater.Apply(updated, driverPlan, token);
            updatedImage = BiosImageLoader.Analyze(updated, cancellationToken: token);
            BiosImageLoader.EnsureValidBiosImage(updatedImage);
        }
        else if (!string.Equals(driverPlan.Reason, TurboCheckDriverReason.AlreadyCurrent, StringComparison.Ordinal))
        {
            throw new InvalidDataException(driverPlan.Reason);
        }

        if (updatedImage.CStateDefaults == TurboBoostCStateDefaults.NeedsUpdate)
        {
            updated = AmiCStateDefaultsEditor.Apply(updated, updatedImage, token);
            updatedImage = BiosImageLoader.Analyze(updated, cancellationToken: token);
            BiosImageLoader.EnsureValidBiosImage(updatedImage);
        }
        ValidateResult(source, updated, updatedImage);
        return updated;
    }

    public static async Task<BiosImage> ApplyFileAsync(
        string sourcePath,
        string destinationPath,
        TurboBoostSetupPlan plan,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(plan);

        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        byte[] updated = Apply(source, plan, token);
        string expectedSha256 = Convert.ToHexString(SHA256.HashData(updated));
        bool committed = false;
        try
        {
            await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(destinationPath, updated, token);
            committed = true;
            BiosImage result = await BiosImageLoader.LoadValidatedAsync(destinationPath, token);
            if (result.Size != updated.LongLength ||
                !string.Equals(result.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase) ||
                !IsPrepared(result) ||
                !TurboCheckDriverImageUpdater.IsCurrentInstallation(updated, result))
            {
                throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
            }
            return result;
        }
        catch
        {
            if (committed)
            {
                _ = FileSystemCleanup.TryDeleteFile(destinationPath, out _);
            }
            throw;
        }
    }

    private static TurboBoostSetupPlan Blocked(
        BiosImage image,
        int patchCount,
        int removablePatchCount,
        TurboCheckDriverPlan driverPlan,
        string reason) =>
        new(image.Sha256, patchCount, removablePatchCount, driverPlan, image.CStateDefaults, reason);

    private static void ValidateResult(
        ReadOnlySpan<byte> source,
        ReadOnlySpan<byte> updated,
        BiosImage updatedImage)
    {
        if (updated.Length != source.Length ||
            updatedImage.Size != updated.Length ||
            !IsPrepared(updatedImage) ||
            !TurboCheckDriverImageUpdater.IsCurrentInstallation(updated, updatedImage))
        {
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        }
    }
}
