using System.Buffers.Binary;
using System.Security.Cryptography;

namespace XeonV3Control.Core;

public readonly record struct TurboPowerLimits(int Pl1Watts, int Pl2Watts)
{
    public const int MaximumWatts = 4095;
    internal const ushort DefaultPl1Watts = 250;
    internal const ushort DefaultPl2Watts = 300;
    internal static TurboPowerLimits UnlockDefaults => new(DefaultPl1Watts, DefaultPl2Watts);

    public bool IsValid => Pl1Watts is >= 0 and <= MaximumWatts && Pl2Watts is >= 0 and <= MaximumWatts &&
        (Pl1Watts == 0 || Pl2Watts == 0 || Pl1Watts <= Pl2Watts);

    internal bool IsCompletePair => IsValid && (Pl1Watts == 0) == (Pl2Watts == 0);
}

internal static class TurboPowerLimitsProfile
{
    private static ReadOnlySpan<byte> Marker => "SLIMRG_PWR_DEF1\0"u8;

    public static bool TryRead(ReadOnlySpan<byte> module, out int offset, out TurboPowerLimits limits)
    {
        limits = default;
        int marker = module.IndexOf(Marker);
        offset = marker + Marker.Length;
        if (marker < 0 || offset > module.Length - sizeof(uint) || marker != module.LastIndexOf(Marker))
            return false;
        limits = new(BinaryPrimitives.ReadUInt16LittleEndian(module[offset..]),
            BinaryPrimitives.ReadUInt16LittleEndian(module[(offset + sizeof(ushort))..]));
        return limits.IsCompletePair;
    }

    public static void Write(Span<byte> module, TurboPowerLimits limits)
    {
        if (!TryRead(module, out int offset, out var template) || template != default || !limits.IsCompletePair)
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        BinaryPrimitives.WriteUInt16LittleEndian(module[offset..], (ushort)limits.Pl1Watts);
        BinaryPrimitives.WriteUInt16LittleEndian(module[(offset + sizeof(ushort))..], (ushort)limits.Pl2Watts);
    }
}

public sealed record TurboBoostSetupPlan(
    string SourceImageSha256,
    int CpuPatchCount,
    int RemovableCpuPatchCount,
    TurboCheckDriverPlan DriverPlan,
    TurboBoostCStateDefaults CStateDefaults,
    string Reason)
{
    public int IccMax { get; init; } = 2048;
    public AmiSetupEditState SetupState { get; init; } = AmiSetupEditState.Unsupported;
    public bool? TStatesDisabled { get; init; }
    public string? PowerTechnology { get; init; }
    public bool RemovesCpuPatch => CpuPatchCount != 0;
    public bool UpdatesCStates => CStateDefaults == TurboBoostCStateDefaults.NeedsUpdate;
    public bool UpdatesSetup => SetupState == AmiSetupEditState.NeedsUpdate;

    public bool CanExecute =>
        string.Equals(Reason, TurboCheckDriverReason.None, StringComparison.Ordinal) &&
        (RemovesCpuPatch || DriverPlan.CanExecute || UpdatesCStates || UpdatesSetup);
}

/// <summary>
/// Atomically removes every supported Xeon E5 v3 CPU patch and ensures that the owned TurboBoost
/// UEFI driver is current and the standard C-state defaults are configured. Commits a verified copy.
/// </summary>
public static class TurboBoostSetupImageUpdater
{
    /// <summary>Updates AMI defaults and the installed Turbo Unlock in a new BIOS image.</summary>
    public static async Task<BiosImage> ApplyPowerLimitsFileAsync(
        string sourcePath, string destinationPath, string expectedSourceSha256, TurboPowerLimits limits,
        CancellationToken token = default)
    {
        string destination = Path.GetFullPath(destinationPath);
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, expectedSourceSha256, TurboCheckDriverReason.SourceChanged);
        BiosImage image = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        if (!HasCompleteAnalysis(image)) throw new InvalidDataException(TurboCheckDriverReason.Incomplete);
        if (image.CStateDefaults != TurboBoostCStateDefaults.Configured)
            throw new InvalidDataException(TurboBoostUnlockImageUpdater.PreparationRequired);

        TurboPowerLimits existing = image.SetupPowerLimits ?? throw new InvalidDataException(OperationError.TurboPowerLimitsUnsupported);
        var expected = new TurboPowerLimits(
            limits.Pl1Watts == 0 ? existing.Pl1Watts : limits.Pl1Watts,
            limits.Pl2Watts == 0 ? existing.Pl2Watts : limits.Pl2Watts);
        if (!expected.IsCompletePair) throw new InvalidDataException(OperationError.TurboPowerLimitsInvalid);
        byte[] output = AmiCStateDefaultsEditor.ApplyPowerLimits(source, image, limits, token);
        BiosImage verified = BiosImageLoader.Analyze(output, cancellationToken: token);
        (output, verified) = TurboBoostUnlockImageUpdater.SynchronizePowerLimits(output, verified, token);
        ValidatePreparationStage(source, image, output, verified);
        if (verified.SetupPowerLimits != expected || verified.CStateDefaults != image.CStateDefaults)
            throw new InvalidDataException(OperationError.TurboBoostCStateOutputInvalid);

        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(destination, output, token);
        return verified with { FilePath = destination };
    }

    public static bool IsPrepared(BiosImage image) => HasCompleteAnalysis(image) &&
        !image.TurboBoostUnlock.HasXeonE5V3CpuPatch &&
        image.NestedTurboDxe is not { Unlock.HasXeonE5V3CpuPatch: true } &&
        image.CStateDefaults == TurboBoostCStateDefaults.Configured &&
        TurboCheckDriverImageUpdater.AnalysisHasCurrentInstallation(image);

    /// <summary>Setup settings the preparation rewrites, by their HII prompt names.</summary>
    public static IReadOnlyList<string> ManagedSettings => AmiCStateDefaultsEditor.ManagedSettings;

    public static TurboBoostSetupPlan Plan(
        ReadOnlySpan<byte> source,
        BiosImage image,
        CancellationToken token = default,
        int iccMax = 2048,
        bool? tStatesDisabled = true,
        string? powerTechnology = "Custom")
    {
        token.ThrowIfCancellationRequested();
        TurboCheckDriverPlan driverPlan = TurboCheckDriverImageUpdater.Plan(
            source,
            image,
            TurboCheckDriverRequest.EnsureCurrent,
            token);
        int patchCount = image.TurboBoostUnlock.XeonE5V3CpuPatches.Count;
        int removablePatchCount = image.TurboBoostUnlock.RemovableXeonE5V3CpuPatchCount;

        if (!HasCompleteAnalysis(image))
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

        AmiSetupEditState setupState = AmiSetupEditor.Inspect(source, image, token);
        string reason = patchCount == 0 && !driverPlan.CanExecute &&
            image.CStateDefaults == TurboBoostCStateDefaults.Configured &&
            setupState != AmiSetupEditState.NeedsUpdate
            ? TurboCheckDriverReason.AlreadyCurrent
            : TurboCheckDriverReason.None;
        return new(image.Sha256, patchCount, removablePatchCount, driverPlan, image.CStateDefaults, reason)
        {
            IccMax = iccMax,
            TStatesDisabled = tStatesDisabled,
            PowerTechnology = powerTechnology,
            SetupState = setupState
        };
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
        if (!HasCompleteAnalysis(sourceImage))
            throw new InvalidDataException(TurboCheckDriverReason.Incomplete);
        TurboBoostSetupPlan fresh = Plan(source, sourceImage, token,
            requestedPlan.IccMax, requestedPlan.TStatesDisabled, requestedPlan.PowerTechnology);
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
            ValidatePreparationStage(source, sourceImage, updated, updatedImage);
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
            ValidatePreparationStage(source, sourceImage, updated, updatedImage);
        }
        else if (!string.Equals(driverPlan.Reason, TurboCheckDriverReason.AlreadyCurrent, StringComparison.Ordinal))
        {
            throw new InvalidDataException(driverPlan.Reason);
        }

        if (updatedImage.CStateDefaults == TurboBoostCStateDefaults.NeedsUpdate)
        {
            updated = AmiCStateDefaultsEditor.Apply(updated, updatedImage, token, requestedPlan.IccMax,
                requestedPlan.TStatesDisabled, requestedPlan.PowerTechnology);
            updatedImage = BiosImageLoader.Analyze(updated, cancellationToken: token);
            ValidatePreparationStage(source, sourceImage, updated, updatedImage);
        }
        if (AmiSetupEditor.Inspect(updated, updatedImage, token) == AmiSetupEditState.NeedsUpdate)
        {
            updated = AmiSetupEditor.Apply(updated, updatedImage, token);
            updatedImage = BiosImageLoader.Analyze(updated, cancellationToken: token);
            ValidatePreparationStage(source, sourceImage, updated, updatedImage);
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

    internal static bool HasCompleteAnalysis(BiosImage image) =>
        !image.TurboBoostUnlock.Incomplete && !image.UefiDrivers.Incomplete &&
        image.NestedTurboDxe is not { Incomplete: true };

    // Preparation changes existing content in the BIOS payload. A structurally
    // incomplete scan must never be passed to the next mutation or saved.
    internal static void ValidatePreparationStage(
        ReadOnlySpan<byte> source, BiosImage sourceImage,
        ReadOnlySpan<byte> updated, BiosImage updatedImage)
    {
        BiosImageLoader.EnsureValidBiosImage(updatedImage);
        if (!HasCompleteAnalysis(updatedImage) ||
            updated.Length != source.Length || updatedImage.Size != updated.Length ||
            updatedImage.Kind != sourceImage.Kind ||
            !sourceImage.Regions.SequenceEqual(updatedImage.Regions) ||
            !sourceImage.Volumes.SequenceEqual(updatedImage.Volumes) ||
            (sourceImage.NestedTurboDxe is not null && updatedImage.NestedTurboDxe is null))
        {
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        }

        FlashRegion? bios = sourceImage.Regions.FirstOrDefault(region => region.Kind == FlashRegionKind.BIOS);
        if (bios is not null)
        {
            int start = checked((int)bios.Offset);
            int end = checked((int)(bios.Offset + bios.Length));
            if (start < 0 || end < start || end > source.Length ||
                !source[..start].SequenceEqual(updated[..start]) ||
                !source[end..].SequenceEqual(updated[end..]))
            {
                throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
            }
        }
    }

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
