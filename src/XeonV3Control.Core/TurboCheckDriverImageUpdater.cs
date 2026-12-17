using System.Security.Cryptography;

namespace XeonV3Control.Core;

public enum TurboCheckDriverMutation
{
    None,
    Install,
    Update,
    Remove
}

public enum TurboCheckDriverRequest
{
    EnsureCurrent,
    Remove
}

public enum TurboCheckDriverDisposition
{
    NotInstalled,
    Current,
    Outdated,
    Duplicate,
    MutationBlocked,
    AnalysisIncomplete
}

public sealed record TurboCheckDriverPlan(
    TurboCheckDriverDisposition Disposition,
    TurboCheckDriverMutation Mutation,
    string Reason,
    string SourceImageSha256,
    long? VolumeOffset,
    long? FileOffset,
    int DriverSize,
    long? ExistingFileOffset,
    int ExistingDriverSize)
{
    /// <summary>Volume and file offsets in this plan refer to a decompressed DXE volume.</summary>
    public bool IsNested { get; init; }

    public bool CanExecute => Mutation != TurboCheckDriverMutation.None &&
        string.Equals(Reason, TurboCheckDriverReason.None, StringComparison.Ordinal);
}

public static class TurboCheckDriverReason
{
    public const string None = "TurboCheckNone";
    public const string AlreadyCurrent = "TurboCheckAlreadyCurrent";
    public const string NotInstalled = "TurboCheckNotInstalled";
    public const string Duplicate = "TurboCheckDuplicate";
    public const string Incomplete = "TurboCheckIncomplete";
    public const string NoSpace = "TurboCheckNoSpace";
    public const string SourceChanged = "TurboCheckSourceChanged";
    public const string OutputInvalid = "TurboCheckOutputInvalid";
}

/// <summary>Installs, updates, or removes the owned TurboBoost UEFI driver FFS.</summary>
public static class TurboCheckDriverImageUpdater
{
    public static readonly Guid FileGuid = new("0d8a3f2e-73ec-4f71-9cf6-59b0e984d25b");
    private static readonly EmbeddedTurboDriver Driver = new(FileGuid, "Firmware.TurboCheck", "XeonV3TurboCheck.ffs");

    public static int InstalledCopies(BiosImage image) => Driver.InstalledCopies(image);
    public static bool CanRemove(BiosImage image) =>
        !image.UefiDrivers.Incomplete && InstalledCopies(image) == 1 &&
        (image.NestedTurboDxe is null ||
            !image.NestedTurboDxe.Incomplete && TurboBoostUnlockImageUpdater.InstalledUnlockCopies(image) == 0);
    internal static bool AnalysisHasCurrentInstallation(BiosImage image) => Driver.AnalysisHasCurrentInstallation(image);
    public static bool IsCurrentInstallation(ReadOnlySpan<byte> source, BiosImage image) => Driver.IsCurrentInstallation(source, image);

    public static TurboCheckDriverPlan Plan(ReadOnlySpan<byte> source, BiosImage image,
        TurboCheckDriverRequest request, CancellationToken token = default, bool preferNested = true) =>
        Driver.Plan(source, image, request, token, preferNested);

    public static byte[] Apply(ReadOnlySpan<byte> source, TurboCheckDriverPlan plan, CancellationToken token = default) =>
        Driver.Apply(source, plan, token);

    public static Task<BiosImage> ApplyFileAsync(string sourcePath, string destinationPath,
        TurboCheckDriverPlan plan, CancellationToken token = default) => Driver.ApplyFileAsync(sourcePath, destinationPath, plan, token);
}

internal sealed class EmbeddedTurboDriver
{
    private readonly Guid fileGuid;
    private readonly Guid? placementAnchor;
    private readonly byte[] template;
    private readonly string highEraseHash;
    private readonly string lowEraseHash;
    private readonly byte ffsType;

    internal EmbeddedTurboDriver(Guid fileGuid, string folder, string fileName, Guid? placementAnchor = null,
        byte ffsType = UefiPiCode.FfsDriver)
        : this(fileGuid, ReadTemplate(folder, fileName), placementAnchor, ffsType) { }

    internal EmbeddedTurboDriver(Guid fileGuid, byte[] bytes, Guid? placementAnchor = null,
        byte ffsType = UefiPiCode.FfsDriver)
    {
        this.fileGuid = fileGuid;
        this.placementAnchor = placementAnchor;
        this.ffsType = ffsType;
        template = bytes.ToArray();
        highEraseHash = Convert.ToHexString(SHA256.HashData(AdaptPhysicalState(template, byte.MaxValue)));
        lowEraseHash = Convert.ToHexString(SHA256.HashData(AdaptPhysicalState(template, 0)));
    }

    internal byte[] TemplateBytes => template.ToArray();

    private static byte[] ReadTemplate(string folder, string fileName)
    {
        string resourceName = EmbeddedResourceNames.File(folder, fileName);
        using Stream stream = typeof(EmbeddedTurboDriver).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    internal int InstalledCopies(BiosImage image) =>
        AllDrivers(image).Count(driver => driver.FileGuid == fileGuid);

    internal static IEnumerable<UefiDriverInfo> AllDrivers(BiosImage image) =>
        image.UefiDrivers.Drivers.Concat(image.NestedTurboDxe?.Drivers.Drivers ?? []);

    internal bool AnalysisHasCurrentInstallation(BiosImage image)
    {
        UefiDriverInfo[] drivers = AllDrivers(image).Where(driver => driver.FileGuid == fileGuid).ToArray();
        return drivers.Length == 1 && IsAtSupportedLocation(image, drivers[0]) &&
            MatchesTemplate(drivers[0].FileGuid, drivers[0].Sha256);
    }

    internal bool IsAtSupportedLocation(BiosImage image, UefiDriverInfo driver)
    {
        IReadOnlyList<UefiDriverInfo> drivers = image.NestedTurboDxe?.Drivers.Drivers is { } nested &&
            nested.Contains(driver) ? nested : image.UefiDrivers.Drivers;
        return drivers.Any(item => item.VolumeOffset == driver.VolumeOffset &&
            (placementAnchor is Guid anchor ? item.FileGuid == anchor : IsFirmwareDxeDriver(item)));
    }

    internal bool MatchesTemplate(Guid guid, string hash) => guid == fileGuid &&
        (string.Equals(hash, highEraseHash, StringComparison.Ordinal) || string.Equals(hash, lowEraseHash, StringComparison.Ordinal));

    internal bool IsCurrentInstallation(ReadOnlySpan<byte> source, BiosImage image)
    {
        UefiDriverMutationPlanner.EnsureImageMatches(source, image);
        UefiDriverInfo[] existing = AllDrivers(image).Where(driver => driver.FileGuid == fileGuid).ToArray();
        if (existing.Length != 1 || !IsAtSupportedLocation(image, existing[0]))
        {
            return false;
        }

        UefiDriverInfo driver = existing[0];
        if (image.NestedTurboDxe?.Drivers.Drivers.Contains(driver) == true)
        {
            return LzmaFirmwareVolume.TryOpen(source, image, default, out var nested) &&
                UefiFfsVolumeScanner.TryGetLayout(nested.Expanded, nested.Volume, out var nestedLayout) &&
                nested.Expanded.AsSpan(checked((int)driver.FileOffset), driver.FileSize)
                    .SequenceEqual(AdaptPhysicalState(template, nestedLayout.EraseByte));
        }
        FirmwareVolume? volume = image.Volumes.SingleOrDefault(item => item.Offset == driver.VolumeOffset);
        if (volume is null || !UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout))
        {
            return false;
        }

        byte[] current = AdaptPhysicalState(template, layout.EraseByte);
        return driver.FileOffset >= 0 && driver.FileSize == current.Length &&
            driver.FileOffset <= source.Length - driver.FileSize &&
            source.Slice(checked((int)driver.FileOffset), driver.FileSize).SequenceEqual(current);
    }

    internal TurboCheckDriverPlan Plan(
        ReadOnlySpan<byte> source,
        BiosImage image,
        TurboCheckDriverRequest request,
        CancellationToken token = default,
        bool preferNested = true)
    {
        UefiDriverMutationPlanner.EnsureImageMatches(source, image);
        if (preferNested && image.NestedTurboDxe is { } nested)
        {
            return PlanNested(source, image, nested, request, token);
        }
        int templateSize = template.Length;
        if (image.UefiDrivers.Incomplete)
        {
            return Blocked(TurboCheckDriverDisposition.AnalysisIncomplete, TurboCheckDriverReason.Incomplete,
                image.Sha256, templateSize);
        }

        UefiDriverInfo[] existing = OwnedDrivers(image);
        if (existing.Length > 1)
        {
            return Blocked(TurboCheckDriverDisposition.Duplicate, TurboCheckDriverReason.Duplicate,
                image.Sha256, templateSize);
        }

        if (existing.Length == 0)
        {
            if (request == TurboCheckDriverRequest.Remove)
            {
                return Blocked(TurboCheckDriverDisposition.NotInstalled, TurboCheckDriverReason.NotInstalled,
                    image.Sha256, templateSize);
            }
            InstallLocation? location = FindInstallLocation(source, image, null, token);
            return location is null
                ? Blocked(TurboCheckDriverDisposition.MutationBlocked, TurboCheckDriverReason.NoSpace,
                    image.Sha256, templateSize)
                : new(TurboCheckDriverDisposition.NotInstalled, TurboCheckDriverMutation.Install,
                    TurboCheckDriverReason.None, image.Sha256, location.VolumeOffset, location.FileOffset,
                    location.DriverSize, null, 0);
        }

        UefiDriverInfo owned = existing[0];
        if (request == TurboCheckDriverRequest.Remove)
        {
            return new(IsCurrentInstallation(source, image)
                    ? TurboCheckDriverDisposition.Current
                    : TurboCheckDriverDisposition.Outdated,
                TurboCheckDriverMutation.Remove, TurboCheckDriverReason.None, image.Sha256,
                owned.VolumeOffset, owned.FileOffset, owned.FileSize, owned.FileOffset, owned.FileSize);
        }
        if (IsCurrentInstallation(source, image))
        {
            return new(TurboCheckDriverDisposition.Current, TurboCheckDriverMutation.None,
                TurboCheckDriverReason.AlreadyCurrent, image.Sha256, owned.VolumeOffset, owned.FileOffset,
                owned.FileSize, owned.FileOffset, owned.FileSize);
        }

        byte[] erased = RemoveOwned(source, image, owned, token, reclaimTail: true);
        BiosImage erasedImage = BiosImageLoader.Analyze(erased, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(erasedImage);
        InstallLocation? replacement = FindInstallLocation(erased, erasedImage, owned.VolumeOffset, token);
        return replacement is null
            ? Blocked(TurboCheckDriverDisposition.Outdated, TurboCheckDriverReason.NoSpace,
                image.Sha256, templateSize, owned)
            : new(TurboCheckDriverDisposition.Outdated, TurboCheckDriverMutation.Update,
                TurboCheckDriverReason.None, image.Sha256, replacement.VolumeOffset, replacement.FileOffset,
                replacement.DriverSize, owned.FileOffset, owned.FileSize);
    }

    private TurboCheckDriverPlan PlanNested(
        ReadOnlySpan<byte> source, BiosImage image, NestedTurboDxe report, TurboCheckDriverRequest request,
        CancellationToken token)
    {
        if (image.UefiDrivers.Incomplete || report.Incomplete ||
            image.UefiDrivers.Drivers.Any(item => item.FileGuid == TurboCheckDriverImageUpdater.FileGuid ||
                item.FileGuid == TurboBoostUnlockImageUpdater.FileGuid))
        {
            return Blocked(TurboCheckDriverDisposition.AnalysisIncomplete, TurboCheckDriverReason.Incomplete,
                image.Sha256, template.Length);
        }
        UefiDriverInfo[] copies = report.Drivers.Drivers.Where(item => item.FileGuid == fileGuid).ToArray();
        if (copies.Length > 1)
        {
            return Blocked(TurboCheckDriverDisposition.Duplicate, TurboCheckDriverReason.Duplicate,
                image.Sha256, template.Length);
        }
        UefiDriverInfo? existing = copies.SingleOrDefault();
        bool remove = request == TurboCheckDriverRequest.Remove;
        if (remove && existing is null)
        {
            return Blocked(TurboCheckDriverDisposition.NotInstalled, TurboCheckDriverReason.NotInstalled,
                image.Sha256, template.Length);
        }
        bool current = existing is not null && IsAtSupportedLocation(image, existing) &&
            MatchesTemplate(fileGuid, existing.Sha256);
        TurboCheckDriverDisposition disposition = existing is null ? TurboCheckDriverDisposition.NotInstalled :
            current ? TurboCheckDriverDisposition.Current : TurboCheckDriverDisposition.Outdated;
        if (!remove && current)
        {
            return new(disposition, TurboCheckDriverMutation.None, TurboCheckDriverReason.AlreadyCurrent,
                image.Sha256, existing!.VolumeOffset, existing.FileOffset, existing.FileSize,
                existing.FileOffset, existing.FileSize) { IsNested = true };
        }
        int size = remove ? 0 : template.Length;
        bool pendingUpdate = false;
        if (!report.Drivers.Drivers.Any(IsFirmwareDxeDriver) ||
            !LzmaFirmwareVolume.TryOpen(source, image, token, out var nested) ||
            !NestedTurboDxe.TryFindSlot(nested, fileGuid, placementAnchor, existing, size,
                template[AmiSecureBootSpecification.FfsAttributesOffset], token, out var slot, out pendingUpdate))
        {
            return Blocked(pendingUpdate ? TurboCheckDriverDisposition.AnalysisIncomplete : disposition,
                pendingUpdate ? TurboCheckDriverReason.Incomplete : TurboCheckDriverReason.NoSpace,
                image.Sha256, template.Length, existing)
                with { IsNested = true };
        }
        TurboCheckDriverMutation mutation = remove ? TurboCheckDriverMutation.Remove :
            existing is null ? TurboCheckDriverMutation.Install : TurboCheckDriverMutation.Update;
        return new(disposition, mutation, TurboCheckDriverReason.None, image.Sha256, nested.Volume.Offset,
            slot.Start, remove ? existing!.FileSize : size, existing?.FileOffset, existing?.FileSize ?? 0)
        {
            IsNested = true
        };
    }

    internal byte[] Apply(
        ReadOnlySpan<byte> source,
        TurboCheckDriverPlan requestedPlan,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(requestedPlan);
        token.ThrowIfCancellationRequested();
        FirmwareMutationFileIo.VerifySha256(source, requestedPlan.SourceImageSha256,
            TurboCheckDriverReason.SourceChanged);

        BiosImage sourceImage = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(sourceImage);
        TurboCheckDriverRequest request = requestedPlan.Mutation == TurboCheckDriverMutation.Remove
            ? TurboCheckDriverRequest.Remove
            : TurboCheckDriverRequest.EnsureCurrent;
        TurboCheckDriverPlan fresh = Plan(source, sourceImage, request, token, requestedPlan.IsNested);
        if (!fresh.CanExecute || fresh != requestedPlan)
        {
            throw new InvalidDataException(TurboCheckDriverReason.SourceChanged);
        }

        byte[] output = requestedPlan.IsNested ? ApplyNested(source, sourceImage, requestedPlan, token) :
            requestedPlan.Mutation switch
        {
            TurboCheckDriverMutation.Install => InstallAt(source, sourceImage, requestedPlan, token),
            TurboCheckDriverMutation.Remove => Remove(source, sourceImage, requestedPlan, token),
            TurboCheckDriverMutation.Update => Update(source, sourceImage, requestedPlan, token),
            _ => throw new InvalidDataException(TurboCheckDriverReason.SourceChanged)
        };
        ValidateOutput(source, output, sourceImage, requestedPlan.Mutation, token);
        return output;
    }

    private byte[] ApplyNested(
        ReadOnlySpan<byte> source, BiosImage image, TurboCheckDriverPlan plan, CancellationToken token)
    {
        UefiDriverInfo? existing = image.NestedTurboDxe?.Drivers.Drivers.SingleOrDefault(item => item.FileGuid == fileGuid);
        int size = plan.Mutation == TurboCheckDriverMutation.Remove ? 0 : template.Length;
        if (!LzmaFirmwareVolume.TryOpen(source, image, token, out var nested) ||
            !NestedTurboDxe.TryFindSlot(nested, fileGuid, placementAnchor, existing, size,
                template[AmiSecureBootSpecification.FfsAttributesOffset], token, out var slot, out _) ||
            slot.Start != plan.FileOffset || nested.Volume.Offset != plan.VolumeOffset)
        {
            throw new InvalidDataException(TurboCheckDriverReason.SourceChanged);
        }
        byte[] candidate = size == 0 ? [] : AdaptPhysicalState(template, slot.EraseByte);
        return NestedTurboDxe.Rewrite(source, nested, slot, candidate, token);
    }

    internal async Task<BiosImage> ApplyFileAsync(
        string sourcePath,
        string destinationPath,
        TurboCheckDriverPlan plan,
        CancellationToken token = default)
    {
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        return await CommitAsync(destinationPath, Apply(source, plan, token), token);
    }

    internal static async Task<BiosImage> CommitAsync(string destinationPath, byte[] updated, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        string destination = Path.GetFullPath(destinationPath);
        token.ThrowIfCancellationRequested();
        BiosImage result = BiosImageLoader.Analyze(updated, destination, token);
        BiosImageLoader.EnsureValidBiosImage(result);
        if (!TurboBoostSetupImageUpdater.HasCompleteAnalysis(result))
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(destination, updated, token);
        return result;
    }

    private byte[] Remove(
        ReadOnlySpan<byte> source,
        BiosImage image,
        TurboCheckDriverPlan plan,
        CancellationToken token)
    {
        UefiDriverInfo driver = OwnedDrivers(image).Single(item =>
            item.FileOffset == plan.ExistingFileOffset && item.FileSize == plan.ExistingDriverSize);
        return RemoveOwned(source, image, driver, token, reclaimTail: true);
    }

    // The caller has authenticated every active copy with this GUID.
    internal byte[] RemoveOwnedCopies(byte[] source, BiosImage image, CancellationToken token)
    {
        if (image.NestedTurboDxe?.Drivers.Drivers.Any(item => item.FileGuid == fileGuid) == true)
        {
            TurboCheckDriverPlan plan = Plan(source, image, TurboCheckDriverRequest.Remove, token);
            if (!plan.CanExecute)
            {
                throw new InvalidDataException(plan.Reason);
            }
            return Apply(source, plan, token);
        }
        BiosImage original = image;
        byte[] originalBytes = source;
        foreach (UefiDriverInfo driver in OwnedDrivers(image).OrderByDescending(item => item.FileOffset))
        {
            source = RemoveOwned(source, image, driver, token, reclaimTail: true);
            image = BiosImageLoader.Analyze(source, cancellationToken: token);
            BiosImageLoader.EnsureValidBiosImage(image);
        }
        ValidateOutput(originalBytes, source, original, TurboCheckDriverMutation.Remove, token, expectedCopies: 0);
        return source;
    }

    private byte[] Update(
        ReadOnlySpan<byte> source,
        BiosImage image,
        TurboCheckDriverPlan plan,
        CancellationToken token)
    {
        UefiDriverInfo driver = OwnedDrivers(image).Single(item =>
            item.FileOffset == plan.ExistingFileOffset && item.FileSize == plan.ExistingDriverSize);
        byte[] erased = RemoveOwned(source, image, driver, token, reclaimTail: true);
        BiosImage erasedImage = BiosImageLoader.Analyze(erased, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(erasedImage);
        return InstallAt(erased, erasedImage, plan, token);
    }

    private byte[] InstallAt(
        ReadOnlySpan<byte> source,
        BiosImage image,
        TurboCheckDriverPlan plan,
        CancellationToken token)
    {
        FirmwareVolume volume = image.Volumes.Single(item => item.Offset == plan.VolumeOffset);
        if (!UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout))
        {
            throw new InvalidDataException(TurboCheckDriverReason.SourceChanged);
        }
        byte[] candidate = AdaptPhysicalState(template, layout.EraseByte);
        UefiDriverMutationPlan mutation = UefiDriverMutationPlanner.PlanAdd(
            source, image, volume.Offset, candidate, token);
        if (mutation.Feasibility != UefiDriverMutationFeasibility.InPlace ||
            mutation.DestinationOffset != plan.FileOffset || candidate.Length != plan.DriverSize)
        {
            throw new InvalidDataException(TurboCheckDriverReason.SourceChanged);
        }
        int offset = checked((int)plan.FileOffset!.Value);
        if (offset > source.Length - candidate.Length ||
            source.Slice(offset, candidate.Length).IndexOfAnyExcept(layout.EraseByte) >= 0)
        {
            throw new InvalidDataException(TurboCheckDriverReason.SourceChanged);
        }
        byte[] output = source.ToArray();
        candidate.CopyTo(output.AsSpan(offset));
        return output;
    }

    private static byte[] RemoveOwned(
        ReadOnlySpan<byte> source,
        BiosImage image,
        UefiDriverInfo driver,
        CancellationToken token,
        bool reclaimTail)
    {
        var target = new UefiFfsRemovalTarget(driver.FileGuid, driver.VolumeOffset, driver.FileOffset,
            driver.FileSize, driver.FfsType, driver.Sha256);
        UefiFfsRemovalPreflight preflight = UefiFfsMutationPlanner.PlanRemoveExact(source, image, target, token);
        if (!preflight.IsReady)
        {
            throw new InvalidDataException(TurboCheckDriverReason.SourceChanged);
        }
        byte[] output = source.ToArray();
        if (!reclaimTail || !preflight.IsLastFile)
        {
            // PI state transition: the header and size stay valid, so the volume walker skips
            // this file and keeps enumerating the FFS that follow it.
            int stateOffset = preflight.File.Offset + AmiSecureBootSpecification.FfsStateOffset;
            output[stateOffset] = TurboBoostForeignUnlockImageUpdater.BuildDeletedPhysicalState(
                source[stateOffset], preflight.Layout.EraseByte);
        }
        else
        {
            // A blank header terminates the volume walk. Reclaim space only after its final FFS.
            output.AsSpan(preflight.File.Offset, preflight.File.Size).Fill(preflight.Layout.EraseByte);
        }
        return output;
    }

    private InstallLocation? FindInstallLocation(
        ReadOnlySpan<byte> source,
        BiosImage image,
        long? preferredVolumeOffset,
        CancellationToken token)
    {
        HashSet<long> eligibleVolumes;
        if (placementAnchor is Guid anchor)
        {
            UefiDriverInfo[] anchors = image.UefiDrivers.Drivers.Where(driver => driver.FileGuid == anchor).ToArray();
            if (anchors.Length != 1) return null;
            eligibleVolumes = [anchors[0].VolumeOffset];
        }
        else
        {
            // Erased space alone does not identify a DXE volume. OEM images can have empty
            // FFS volumes next to a compressed volume that contains all of the DXE drivers.
            eligibleVolumes = image.UefiDrivers.Drivers.Where(IsFirmwareDxeDriver)
                .Select(driver => driver.VolumeOffset).ToHashSet();
        }
        InstallLocation? best = null;
        int bestPreference = int.MinValue;
        int bestDriverCount = -1;
        foreach (FirmwareVolume volume in image.Volumes.OrderByDescending(item => item.Length))
        {
            token.ThrowIfCancellationRequested();
            if (!eligibleVolumes.Contains(volume.Offset) ||
                !UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout))
            {
                continue;
            }
            byte[] candidate = AdaptPhysicalState(template, layout.EraseByte);
            UefiDriverMutationPlan mutation = UefiDriverMutationPlanner.PlanAdd(
                source, image, volume.Offset, candidate, token);
            if (mutation.Feasibility != UefiDriverMutationFeasibility.InPlace ||
                mutation.DestinationOffset is not long destination)
            {
                continue;
            }
            int preference = volume.Offset == preferredVolumeOffset ? 1 : 0;
            int driverCount = image.UefiDrivers.Drivers.Count(driver => driver.VolumeOffset == volume.Offset);
            if (best is null || preference > bestPreference ||
                (preference == bestPreference && driverCount > bestDriverCount) ||
                (preference == bestPreference && driverCount == bestDriverCount &&
                    mutation.AvailableBytes < best.AvailableBytes))
            {
                best = new(volume.Offset, destination, candidate.Length, mutation.AvailableBytes);
                bestPreference = preference;
                bestDriverCount = driverCount;
            }
        }
        return best;
    }

    private static bool IsFirmwareDxeDriver(UefiDriverInfo driver) =>
        driver.FileGuid != TurboCheckDriverImageUpdater.FileGuid &&
        driver.FileGuid != TurboBoostUnlockImageUpdater.FileGuid &&
        (driver.Kind is UefiDriverKind.Dxe or UefiDriverKind.CombinedPeimDxe or UefiDriverKind.CombinedMmDxe) &&
        driver.Executables.Any(executable => executable.StructurallyValid &&
            executable.Subsystem is UefiExecutableSubsystem.EfiBootServiceDriver or UefiExecutableSubsystem.EfiRuntimeDriver);

    private void ValidateOutput(
        ReadOnlySpan<byte> source,
        ReadOnlySpan<byte> output,
        BiosImage sourceImage,
        TurboCheckDriverMutation mutation,
        CancellationToken token,
        int? expectedCopies = null)
    {
        if (output.Length != source.Length)
        {
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        }
        BiosImage result = BiosImageLoader.Analyze(output, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(result);
        int sourceCount = InstalledCopies(sourceImage);
        int expected = expectedCopies ?? (mutation switch
        {
            TurboCheckDriverMutation.Install => sourceCount + 1,
            TurboCheckDriverMutation.Remove => sourceCount - 1,
            TurboCheckDriverMutation.Update => sourceCount,
            _ => -1
        });
        if (InstalledCopies(result) != expected || result.UefiDrivers.Incomplete ||
            (sourceImage.NestedTurboDxe is not null && result.NestedTurboDxe is not { Incomplete: false }) ||
            !sourceImage.Regions.SequenceEqual(result.Regions) ||
            !sourceImage.Volumes.SequenceEqual(result.Volumes) ||
            (mutation is TurboCheckDriverMutation.Install or TurboCheckDriverMutation.Update &&
                !IsCurrentInstallation(output, result)))
        {
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        }

        string[] sourceOther = AllDrivers(sourceImage).Where(d => d.FileGuid != fileGuid)
            .Select(DriverContentIdentity).OrderBy(v => v, StringComparer.Ordinal).ToArray();
        string[] resultOther = AllDrivers(result).Where(d => d.FileGuid != fileGuid)
            .Select(DriverContentIdentity).OrderBy(v => v, StringComparer.Ordinal).ToArray();
        if (!sourceOther.SequenceEqual(resultOther, StringComparer.Ordinal))
        {
            string[] onlySource = sourceOther.Except(resultOther, StringComparer.Ordinal).Take(3).ToArray();
            string[] onlyResult = resultOther.Except(sourceOther, StringComparer.Ordinal).Take(3).ToArray();
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid, new InvalidDataException(
                $"counts {sourceOther.Length}->{resultOther.Length}; only source=[{string.Join("; ", onlySource)}]; " +
                $"only result=[{string.Join("; ", onlyResult)}]"));
        }
    }

    private static TurboCheckDriverPlan Blocked(
        TurboCheckDriverDisposition disposition,
        string reason,
        string sha256,
        int templateSize,
        UefiDriverInfo? existing = null) =>
        new(disposition, TurboCheckDriverMutation.None, reason, sha256, existing?.VolumeOffset,
            null, templateSize, existing?.FileOffset, existing?.FileSize ?? 0);

    private UefiDriverInfo[] OwnedDrivers(BiosImage image) =>
        image.UefiDrivers.Drivers.Where(driver => driver.FileGuid == fileGuid).ToArray();

    // A firmware-volume rebuild may move an unchanged driver; its content must still match.
    private static string DriverContentIdentity(UefiDriverInfo d) =>
        $"{d.FileGuid:D}|{d.VolumeOffset:X}|{d.FfsType:X2}|{d.Sha256}";

    private byte[] AdaptPhysicalState(ReadOnlySpan<byte> template, byte eraseByte)
    {
        byte[] candidate = template.ToArray();
        byte logical = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        candidate[AmiSecureBootSpecification.FfsStateOffset] = eraseByte == byte.MaxValue
            ? unchecked((byte)~logical)
            : logical;
        if (!UefiFfsChecksum.TryRecalculate(candidate, AmiSecureBootSpecification.FfsFileHeaderBytes) ||
            !UefiFfsFileParser.TryRead(candidate, 0, candidate.Length, eraseByte, out FfsFileHeaderInfo header) ||
            header.Guid != fileGuid || header.Type != ffsType ||
            header.State != FfsFileState.DataValid)
        {
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        }
        return candidate;
    }

    private sealed record InstallLocation(long VolumeOffset, long FileOffset, int DriverSize, long AvailableBytes);
}
