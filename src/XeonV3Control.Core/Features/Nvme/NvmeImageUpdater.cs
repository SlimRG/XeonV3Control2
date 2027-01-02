using System.Security.Cryptography;

namespace XeonV3Control.Core;

public enum NvmeModuleKind
{
    OurDriver,
    SameGuidVariant,
    Native
}

public sealed record NvmeModule(UefiDriverInfo Driver, NvmeModuleKind Kind, bool IsNested);

/// <summary>Localized reason keys returned by <see cref="NvmeImageUpdater"/>.</summary>
public static class NvmeReason
{
    public const string AnalysisIncomplete = "NvmeAnalysisIncomplete";
    public const string ForeignModule = "NvmeForeignModule";
    public const string Duplicate = "NvmeDuplicate";
    public const string UnsupportedLayout = "NvmeUnsupportedLayout";
    public const string TargetNotFound = "NvmeTargetNotFound";
    public const string TargetAmbiguous = "NvmeTargetAmbiguous";
    public const string NoSpace = "NvmeNoSpace";
    public const string SpaceUnknown = "NvmeSpaceUnknown";
    public const string NativeStackPresent = "NvmeNativeStackPresent";
    public const string AlreadyInstalled = "NvmeAlreadyInstalled";
    public const string NotInstalled = "NvmeNotInstalled";
}

public static class NvmeTargetSource
{
    public const string CsmCore = nameof(CsmCore);
    public const string DxeFallback = nameof(DxeFallback);
}

public sealed record NvmeReport(
    IReadOnlyList<NvmeModule> Modules,
    bool AnalysisComplete,
    string? HardBlockReason,
    string? TargetBlockReason,
    long? TargetVolumeOffset,
    long TargetVolumeLength,
    string? TargetVolumeSource,
    bool SpaceKnown,
    long? FreeSpaceBytes,
    long? DestinationOffset,
    int DriverSize,
    string? InstallBlockReason,
    string? InstallAlongsideNativeBlockReason,
    string? RemoveBlockReason)
{
    public bool HasOurDriver => Modules.Any(module => module.Kind == NvmeModuleKind.OurDriver);
    public bool HasNativeNvme => Modules.Any(module => module.Kind == NvmeModuleKind.Native);
    public bool HasSameGuidVariant => Modules.Any(module => module.Kind == NvmeModuleKind.SameGuidVariant);

    public bool CanInstall => InstallBlockReason is null;
    public bool CanInstallAlongsideNative => HasNativeNvme && InstallAlongsideNativeBlockReason is null;
    public bool CanRemove => RemoveBlockReason is null;
}

/// <summary>
/// Installs, detects and removes the pinned full EDK2/Clover NvmExpressDxe_5 driver in an AMI X99
/// BIOS image. The target volume is the DXE volume containing CSMCORE (WinRAID guide rule); when
/// the image has no CSMCORE module, the single dominant x64 DXE volume is used as a documented
/// fallback. Insertion only appends to the erased tail of that volume and never moves, rewrites or
/// reorders existing files, pad files or volume headers.
/// </summary>
public static class NvmeImageUpdater
{
    /// <summary>Inventory-only inspection; exact free space requires <see cref="Inspect(ReadOnlySpan{byte}, BiosImage, CancellationToken)"/>.</summary>
    public static NvmeReport Inspect(BiosImage image) =>
        InspectCore(default, hasSource: false, image, CancellationToken.None);

    public static NvmeReport Inspect(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token = default)
    {
        UefiDriverMutationPlanner.EnsureImageMatches(source, image);
        token.ThrowIfCancellationRequested();
        return InspectCore(source, hasSource: true, image, token);
    }

    public static async Task<BiosImage> InstallFileAsync(string sourcePath, string destinationPath,
        string expectedSourceSha256, bool allowAlongsideNative = false, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        string fullSource = Path.GetFullPath(sourcePath);
        string fullDestination = Path.GetFullPath(destinationPath);
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(fullSource, token);
        FirmwareMutationFileIo.VerifySha256(source, expectedSourceSha256, OperationError.UefiDriverUpdateSourceChanged);
        BiosImage sourceImage = BiosImageLoader.Analyze(source, fullSource, token);
        BiosImageLoader.EnsureValidBiosImage(sourceImage);
        byte[] output = InstallValidated(source, sourceImage, allowAlongsideNative, fullDestination, token,
            out BiosImage result);
        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(fullDestination, output, token);
        return result;
    }

    public static async Task<BiosImage> RemoveFileAsync(string sourcePath, string destinationPath,
        string expectedSourceSha256, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        string fullSource = Path.GetFullPath(sourcePath);
        string fullDestination = Path.GetFullPath(destinationPath);
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(fullSource, token);
        FirmwareMutationFileIo.VerifySha256(source, expectedSourceSha256, OperationError.UefiDriverUpdateSourceChanged);
        BiosImage sourceImage = BiosImageLoader.Analyze(source, fullSource, token);
        BiosImageLoader.EnsureValidBiosImage(sourceImage);
        byte[] output = RemoveValidated(source, sourceImage, fullDestination, token, out BiosImage result);
        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(fullDestination, output, token);
        return result;
    }

    internal static byte[] Install(byte[] source, bool allowAlongsideNative = false, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        BiosImage image = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        return InstallValidated(source, image, allowAlongsideNative, string.Empty, token, out _);
    }

    internal static byte[] Remove(byte[] source, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        BiosImage image = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        return RemoveValidated(source, image, string.Empty, token, out _);
    }

    private static NvmeReport InspectCore(ReadOnlySpan<byte> source, bool hasSource, BiosImage image,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(image);
        token.ThrowIfCancellationRequested();
        List<NvmeModule> modules = ClassifyModules(source, hasSource, image);
        bool complete = IsAnalysisComplete(image);
        bool hasOurDriver = modules.Any(module => module.Kind == NvmeModuleKind.OurDriver);
        bool hasNativeNvme = modules.Any(module => module.Kind == NvmeModuleKind.Native);
        int ourCopies = modules.Count(module => module.Kind == NvmeModuleKind.OurDriver);
        string? hardBlock = !complete ? NvmeReason.AnalysisIncomplete :
            modules.Any(module => module.Kind == NvmeModuleKind.SameGuidVariant) ? NvmeReason.ForeignModule :
            ourCopies > 1 ? NvmeReason.Duplicate :
            null;

        TargetResolution target = ResolveTarget(image);
        string? targetBlock = target.BlockReason;
        bool spaceKnown = false;
        long? freeSpace = null;
        long? destination = null;
        if (hardBlock is null && targetBlock is null && target.Offset is long volumeOffset)
        {
            FirmwareVolume? volume = image.Volumes.SingleOrDefault(item => item.Offset == volumeOffset);
            if (volume is null)
            {
                targetBlock = NvmeReason.TargetNotFound;
            }
            else if (hasSource)
            {
                if (!UefiFfsVolumeScanner.TryReadFiles(source, volume, token, out UefiFfsVolumeLayout layout,
                        out IReadOnlyList<UefiFfsFileLocation> files) ||
                    files.Any(file => file.State != FfsFileState.DataValid))
                {
                    targetBlock = NvmeReason.UnsupportedLayout;
                }
                else
                {
                    int tail = files.Count == 0 ? layout.FirstFileOffset : files[^1].NextOffset;
                    int available = checked(layout.End - tail);
                    spaceKnown = true;
                    freeSpace = available;
                    if (!hasOurDriver)
                    {
                        byte[] candidate = NvmeCatalog.CreateTemplate(layout.EraseByte);
                        UefiDriverMutationPlan plan = UefiDriverMutationPlanner.PlanAdd(
                            source, image, volume.Offset, candidate, token);
                        if (plan.Feasibility == UefiDriverMutationFeasibility.InPlace &&
                            string.Equals(plan.Reason, UefiDriverMutationReason.None, StringComparison.Ordinal) &&
                            plan.DestinationOffset is long planned && plan.NewFileSize == candidate.Length &&
                            planned == tail && plan.AvailableBytes == available && available >= candidate.Length)
                        {
                            destination = planned;
                        }
                        else
                        {
                            targetBlock = plan.Reason switch
                            {
                                UefiDriverMutationReason.InsufficientSpace => NvmeReason.NoSpace,
                                _ => NvmeReason.UnsupportedLayout
                            };
                        }
                    }
                }
            }
        }

        string? installBlock = hardBlock ?? (hasOurDriver ? NvmeReason.AlreadyInstalled : targetBlock ??
            (hasNativeNvme ? NvmeReason.NativeStackPresent :
             !spaceKnown ? NvmeReason.SpaceUnknown :
             destination is null ? NvmeReason.NoSpace : null));
        string? installAlongsideBlock = hardBlock ?? (hasOurDriver ? NvmeReason.AlreadyInstalled : targetBlock ??
            (!spaceKnown ? NvmeReason.SpaceUnknown :
             destination is null ? NvmeReason.NoSpace : null));
        string? removeBlock = hardBlock ?? (hasOurDriver ? null : NvmeReason.NotInstalled);
        return new(
            modules.AsReadOnly(),
            complete,
            hardBlock,
            targetBlock,
            target.Offset,
            target.Length,
            target.Source,
            spaceKnown,
            freeSpace,
            destination,
            NvmeCatalog.ExpectedSize,
            installBlock,
            installAlongsideBlock,
            removeBlock);
    }

    private static List<NvmeModule> ClassifyModules(ReadOnlySpan<byte> source, bool hasSource, BiosImage image)
    {
        var modules = new List<NvmeModule>();
        foreach (UefiDriverInfo driver in image.UefiDrivers.Drivers)
        {
            if (driver.FileGuid == NvmeCatalog.FileGuid)
            {
                bool exact = hasSource
                    ? IsExactOuterTemplate(source, image, driver)
                    : NvmeCatalog.MatchesTemplateHash(driver.Sha256);
                modules.Add(new(driver, exact ? NvmeModuleKind.OurDriver : NvmeModuleKind.SameGuidVariant, false));
            }
            else if (NvmeCatalog.IsNativeNvmeDriver(driver))
            {
                modules.Add(new(driver, NvmeModuleKind.Native, false));
            }
        }

        if (image.NestedTurboDxe is { } nested)
        {
            foreach (UefiDriverInfo driver in nested.Drivers.Drivers)
            {
                if (driver.FileGuid == NvmeCatalog.FileGuid)
                {
                    // The nested TurboBoost volume is not a supported NVMe placement; treat any copy
                    // there as a conflict so it is reported and never silently duplicated or removed.
                    modules.Add(new(driver, NvmeModuleKind.SameGuidVariant, true));
                }
                else if (NvmeCatalog.IsNativeNvmeDriver(driver))
                {
                    modules.Add(new(driver, NvmeModuleKind.Native, true));
                }
            }
        }
        return modules;
    }

    private static bool IsExactOuterTemplate(ReadOnlySpan<byte> source, BiosImage image, UefiDriverInfo driver)
    {
        FirmwareVolume? volume = image.Volumes.SingleOrDefault(item => item.Offset == driver.VolumeOffset);
        if (volume is null || driver.FileOffset < 0 || driver.FileSize != NvmeCatalog.ExpectedSize ||
            driver.FileOffset > source.Length - driver.FileSize ||
            !UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout))
        {
            return false;
        }
        return NvmeCatalog.MatchesTemplate(
            source.Slice(checked((int)driver.FileOffset), driver.FileSize), layout.EraseByte);
    }

    private static bool IsAnalysisComplete(BiosImage image)
    {
        int toleratedContainers = image.NestedTurboDxe is null ? 0 : 1;
        return !image.UefiDrivers.Incomplete && image.UefiDrivers.IncompleteVolumes == 0 &&
            image.UefiDrivers.UninspectedContainers <= toleratedContainers &&
            image.NestedTurboDxe is not { Incomplete: true };
    }

    private static TargetResolution ResolveTarget(BiosImage image)
    {
        UefiDriverInfo[] csmCores = image.UefiDrivers.Drivers.Where(IsCsmCore).ToArray();
        if (csmCores.Length != 0)
        {
            if (csmCores.Length != 1)
            {
                return TargetResolution.Failure(NvmeReason.TargetAmbiguous);
            }
            FirmwareVolume? volume = image.Volumes.SingleOrDefault(item => item.Offset == csmCores[0].VolumeOffset);
            if (volume is null ||
                !UefiFirmwareSpecification.StandardFirmwareFileSystems.Contains(volume.FileSystem))
            {
                return TargetResolution.Failure(NvmeReason.TargetNotFound);
            }
            return new(volume.Offset, volume.Length, NvmeTargetSource.CsmCore, null);
        }

        // Documented fallback for AMI Aptio V style images without a CSMCORE module: only a unique
        // dominant standard volume with valid x64 DXE drivers is accepted, never a guess among equals.
        FirmwareVolume[] standardVolumes = image.Volumes
            .Where(volume => UefiFirmwareSpecification.StandardFirmwareFileSystems.Contains(volume.FileSystem))
            .ToArray();
        var counts = new Dictionary<long, int>();
        foreach (FirmwareVolume volume in standardVolumes)
        {
            int count = image.UefiDrivers.Drivers.Count(driver =>
                driver.VolumeOffset == volume.Offset && IsX64DxeDriver(driver));
            if (count > 0)
            {
                counts[volume.Offset] = count;
            }
        }
        if (counts.Count == 0)
        {
            return TargetResolution.Failure(NvmeReason.TargetNotFound);
        }
        int maximum = counts.Values.Max();
        long[] best = counts.Where(pair => pair.Value == maximum).Select(pair => pair.Key).ToArray();
        if (best.Length != 1)
        {
            return TargetResolution.Failure(NvmeReason.TargetAmbiguous);
        }
        FirmwareVolume target = standardVolumes.Single(volume => volume.Offset == best[0]);
        return new(target.Offset, target.Length, NvmeTargetSource.DxeFallback, null);
    }

    private static bool IsCsmCore(UefiDriverInfo driver) =>
        driver.Kind is UefiDriverKind.Dxe or UefiDriverKind.CombinedPeimDxe or UefiDriverKind.CombinedMmDxe &&
        string.Equals(driver.Name?.Trim(), "CSMCORE", StringComparison.OrdinalIgnoreCase);

    private static bool IsX64DxeDriver(UefiDriverInfo driver) =>
        driver.Kind is UefiDriverKind.Dxe or UefiDriverKind.CombinedPeimDxe or UefiDriverKind.CombinedMmDxe &&
        driver.Executables.Any(executable => executable is
        {
            StructurallyValid: true,
            Machine: UefiMachine.X64,
            Subsystem: UefiExecutableSubsystem.EfiBootServiceDriver or UefiExecutableSubsystem.EfiRuntimeDriver
        });

    private static byte[] InstallValidated(ReadOnlySpan<byte> source, BiosImage sourceImage, bool allowAlongsideNative,
        string resultPath, CancellationToken token, out BiosImage resultImage)
    {
        resultImage = default!;
        NvmeReport report = Inspect(source, sourceImage, token);
        string? reason = allowAlongsideNative
            ? report.InstallAlongsideNativeBlockReason
            : report.InstallBlockReason;
        if (reason is not null)
        {
            throw new InvalidDataException(reason);
        }
        if (report.TargetVolumeOffset is not long volumeOffset || report.DestinationOffset is not long destination ||
            report.FreeSpaceBytes is not long freeSpace)
        {
            throw new InvalidDataException(NvmeReason.TargetNotFound);
        }

        FirmwareVolume volume = sourceImage.Volumes.Single(item => item.Offset == volumeOffset);
        if (!UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout))
        {
            throw new InvalidDataException(NvmeReason.UnsupportedLayout);
        }
        byte[] candidate = NvmeCatalog.CreateTemplate(layout.EraseByte);
        if (candidate.Length != report.DriverSize || candidate.Length > freeSpace ||
            destination < layout.FirstFileOffset || destination > layout.End - candidate.Length)
        {
            throw new InvalidDataException(NvmeReason.NoSpace);
        }
        int offset = checked((int)destination);
        if (source.Slice(offset, candidate.Length).IndexOfAnyExcept(layout.EraseByte) >= 0)
        {
            throw new InvalidDataException(NvmeReason.UnsupportedLayout);
        }

        // Re-authorize the physical placement through the shared planner before writing a byte.
        UefiDriverMutationPlan plan = UefiDriverMutationPlanner.PlanAdd(
            source, sourceImage, volume.Offset, candidate, token);
        if (plan.Feasibility != UefiDriverMutationFeasibility.InPlace ||
            !string.Equals(plan.Reason, UefiDriverMutationReason.None, StringComparison.Ordinal) ||
            plan.DestinationOffset != destination || plan.NewFileSize != candidate.Length ||
            plan.AvailableBytes != freeSpace)
        {
            throw new InvalidDataException(NvmeReason.UnsupportedLayout);
        }

        byte[] output = source.ToArray();
        candidate.CopyTo(output, offset);
        ValidateInstallOutput(source, output, sourceImage, volumeOffset, destination, candidate, resultPath, token,
            out resultImage);
        return output;
    }

    private static void ValidateInstallOutput(ReadOnlySpan<byte> source, byte[] output, BiosImage sourceImage,
        long volumeOffset, long destination, byte[] candidate, string resultPath, CancellationToken token,
        out BiosImage resultImage)
    {
        resultImage = default!;
        int offset = checked((int)destination);
        if (output.Length != source.Length ||
            !source[..offset].SequenceEqual(output.AsSpan(0, offset)) ||
            !output.AsSpan(offset, candidate.Length).SequenceEqual(candidate) ||
            !source[(offset + candidate.Length)..].SequenceEqual(output.AsSpan(offset + candidate.Length)))
        {
            throw new InvalidDataException(OperationError.UefiDriverUpdateOutputInvalid);
        }

        resultImage = BiosImageLoader.Analyze(output, resultPath, token);
        BiosImageLoader.EnsureValidBiosImage(resultImage);
        NvmeReport after = Inspect(output, resultImage, token);
        NvmeModule[] ours = after.Modules.Where(module => module.Kind == NvmeModuleKind.OurDriver).ToArray();
        if (!after.AnalysisComplete || after.HardBlockReason is not null ||
            after.TargetVolumeOffset != volumeOffset || ours.Length != 1 ||
            ours[0].Driver.VolumeOffset != volumeOffset || ours[0].Driver.FileOffset != destination ||
            ours[0].Driver.FileSize != candidate.Length ||
            !string.Equals(ours[0].Driver.Sha256, Convert.ToHexString(SHA256.HashData(candidate)),
                StringComparison.Ordinal) ||
            !SameStructure(sourceImage, resultImage) || !SameUnrelatedDrivers(sourceImage, resultImage))
        {
            throw new InvalidDataException(OperationError.UefiDriverUpdateOutputInvalid);
        }
    }

    private static byte[] RemoveValidated(ReadOnlySpan<byte> source, BiosImage sourceImage, string resultPath,
        CancellationToken token, out BiosImage resultImage)
    {
        resultImage = default!;
        NvmeReport report = Inspect(source, sourceImage, token);
        if (report.RemoveBlockReason is { } reason)
        {
            throw new InvalidDataException(reason);
        }
        UefiDriverInfo driver = report.Modules.Single(module => module.Kind == NvmeModuleKind.OurDriver).Driver;
        var target = new UefiFfsRemovalTarget(driver.FileGuid, driver.VolumeOffset, driver.FileOffset,
            driver.FileSize, driver.FfsType, driver.Sha256);
        UefiFfsRemovalPreflight preflight = UefiFfsMutationPlanner.PlanRemoveExact(source, sourceImage, target, token);
        if (!preflight.IsReady || preflight.File.Offset != driver.FileOffset ||
            preflight.File.Size != driver.FileSize)
        {
            throw new InvalidDataException(NvmeReason.UnsupportedLayout);
        }

        int offset = preflight.File.Offset;
        int stateOffset = offset + AmiSecureBootSpecification.FfsStateOffset;
        byte[] output = source.ToArray();
        if (preflight.IsLastFile)
        {
            // The trailing erased region starts right after the final file, so clearing it restores
            // the exact bytes that existed before installation.
            output.AsSpan(offset, preflight.File.Size).Fill(preflight.Layout.EraseByte);
        }
        else
        {
            // PI state transition: keep the FFS walk intact for every file that follows ours.
            output[stateOffset] = TurboBoostForeignUnlockImageUpdater.BuildDeletedPhysicalState(
                source[stateOffset], preflight.Layout.EraseByte);
        }
        ValidateRemoveOutput(source, output, sourceImage, offset, preflight.File.Size, stateOffset,
            preflight.IsLastFile, preflight.Layout.EraseByte, resultPath, token, out resultImage);
        return output;
    }

    private static void ValidateRemoveOutput(ReadOnlySpan<byte> source, byte[] output, BiosImage sourceImage,
        int offset, int size, int stateOffset, bool reclaimedTail, byte eraseByte, string resultPath,
        CancellationToken token, out BiosImage resultImage)
    {
        resultImage = default!;
        if (output.Length != source.Length ||
            !source[..offset].SequenceEqual(output.AsSpan(0, offset)) ||
            !source[(offset + size)..].SequenceEqual(output.AsSpan(offset + size)))
        {
            throw new InvalidDataException(OperationError.UefiDriverUpdateOutputInvalid);
        }
        if (reclaimedTail)
        {
            if (output.AsSpan(offset, size).IndexOfAnyExcept(eraseByte) >= 0)
            {
                throw new InvalidDataException(OperationError.UefiDriverUpdateOutputInvalid);
            }
        }
        else
        {
            if (output[stateOffset] == source[stateOffset])
            {
                throw new InvalidDataException(OperationError.UefiDriverUpdateOutputInvalid);
            }
            for (int index = 0; index < size; index++)
            {
                if (offset + index != stateOffset && output[offset + index] != source[offset + index])
                {
                    throw new InvalidDataException(OperationError.UefiDriverUpdateOutputInvalid);
                }
            }
        }

        resultImage = BiosImageLoader.Analyze(output, resultPath, token);
        BiosImageLoader.EnsureValidBiosImage(resultImage);
        NvmeReport after = Inspect(output, resultImage, token);
        if (!after.AnalysisComplete || after.HardBlockReason is not null || after.HasOurDriver ||
            after.HasSameGuidVariant || !SameStructure(sourceImage, resultImage) ||
            !SameUnrelatedDrivers(sourceImage, resultImage))
        {
            throw new InvalidDataException(OperationError.UefiDriverUpdateOutputInvalid);
        }
    }

    private static bool SameStructure(BiosImage source, BiosImage result) =>
        source.Regions.SequenceEqual(result.Regions) &&
        source.Volumes.SequenceEqual(result.Volumes) &&
        source.UefiDrivers.UninspectedContainers == result.UefiDrivers.UninspectedContainers &&
        (source.NestedTurboDxe is null) == (result.NestedTurboDxe is null);

    private static bool SameUnrelatedDrivers(BiosImage source, BiosImage result)
    {
        string[] sourceOther = AllDrivers(source).Where(driver => driver.FileGuid != NvmeCatalog.FileGuid)
            .Select(DriverIdentity).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        string[] resultOther = AllDrivers(result).Where(driver => driver.FileGuid != NvmeCatalog.FileGuid)
            .Select(DriverIdentity).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        return sourceOther.SequenceEqual(resultOther, StringComparer.Ordinal);
    }

    private static IEnumerable<UefiDriverInfo> AllDrivers(BiosImage image) =>
        image.UefiDrivers.Drivers.Concat(image.NestedTurboDxe?.Drivers.Drivers ?? []);

    private static string DriverIdentity(UefiDriverInfo driver) =>
        $"{driver.FileGuid:D}|{driver.VolumeOffset:X}|{driver.FfsType:X2}|{driver.Sha256}";

    private readonly record struct TargetResolution(long? Offset, long Length, string? Source, string? BlockReason)
    {
        internal static TargetResolution Failure(string reason) => new(null, 0, null, reason);
    }
}
