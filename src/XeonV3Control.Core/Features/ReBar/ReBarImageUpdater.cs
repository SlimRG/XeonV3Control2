namespace XeonV3Control.Core;

public sealed record ReBarInstallation(UefiDriverInfo Driver, ReBarPackage? Package, string? Version)
{
    public bool IsCurrent => Package is not null && Version == Package.Version;
}

public sealed record ReBarReport(IReadOnlyList<ReBarInstallation> Modules, string? BlockReason)
{
    public bool CanApply(ReBarModule target) => BlockReason is null && Enum.IsDefined(target) &&
        (Modules.Count == 0 || Modules[0].Package?.Module != target || !Modules[0].IsCurrent);
}

public static class ReBarImageUpdater
{
    public static ReBarReport Inspect(BiosImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var modules = new List<ReBarInstallation>();
        foreach (UefiDriverInfo driver in EmbeddedTurboDriver.AllDrivers(image))
        {
            ReBarPackage? package = ReBarCatalog.Packages.SingleOrDefault(p => p.FileGuid == driver.FileGuid);
            if (package is not null)
                modules.Add(new(driver, package, ReBarCatalog.Version(package.Module, driver.Sha256)));
            else if (IsPossibleReBar(driver.Name))
                modules.Add(new(driver, null, null));
        }

        // A nested LZMA DXE volume is the one container covered by the nested analysis.
        int toleratedContainers = image.NestedTurboDxe is null ? 0 : 1;
        // Per-driver Unknown security status is not a reason to block ReBAR; unparsed
        // volumes and hidden containers are, because a second copy could be invisible.
        bool coverageIncomplete = image.UefiDrivers.IncompleteVolumes > 0 ||
            image.UefiDrivers.UninspectedContainers > toleratedContainers ||
            image.NestedTurboDxe?.Incomplete == true;
        string? reason = coverageIncomplete ? "ReBarIncomplete" :
            modules.Count > 1 ? "ReBarConflict" :
            modules is [{ Version: null }] ? "ReBarUnknown" : null;
        return new(modules.AsReadOnly(), reason);
    }

    // A third-party build may retain the UI section while changing the GUID.
    private static bool IsPossibleReBar(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string normalized = name.Replace(" ", "").Replace("-", "").Replace("_", "");
        return normalized.Equals("ReBar", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("ReBarDxe", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("ReBarUEFI", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("NvStrapsReBar", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("ResizableBar", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<BiosImage> ApplyFileAsync(string sourcePath, string destinationPath,
        string expectedSha256, ReBarModule target, CancellationToken token = default)
    {
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, expectedSha256, OperationError.UefiDriverUpdateSourceChanged);
        byte[] output = Apply(source, target, token);
        return await EmbeddedTurboDriver.CommitAsync(destinationPath, output, token);
    }

    internal static byte[] Apply(byte[] source, ReBarModule target, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ReBarPackage package = ReBarCatalog.Packages.SingleOrDefault(p => p.Module == target)
            ?? throw new ArgumentOutOfRangeException(nameof(target));
        BiosImage image = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        ReBarReport report = Inspect(image);
        if (!report.CanApply(target))
            throw new InvalidDataException(report.BlockReason ?? "ReBarCurrent");

        ReBarInstallation? installed = report.Modules.SingleOrDefault();
        bool wasNested = installed is not null && image.NestedTurboDxe?.Drivers.Drivers.Contains(installed.Driver) == true;
        if (installed?.Package is { } previous && previous.Module != target)
        {
            // Different GUIDs require a remove/add pair. Never commit the intermediate image.
            source = ReBarCatalog.LoadDriver(previous).RemoveOwnedCopies(source, image, token);
            image = BiosImageLoader.Analyze(source, cancellationToken: token);
            BiosImageLoader.EnsureValidBiosImage(image);
        }

        EmbeddedTurboDriver driver = ReBarCatalog.LoadDriver(package);
        // Keep the module where it already lives: outer DXE volume unless the owned copy is nested.
        TurboCheckDriverPlan plan = driver.Plan(source, image, TurboCheckDriverRequest.EnsureCurrent, token,
            preferNested: wasNested);
        bool moved = installed is not null && (plan.IsNested != wasNested || plan.VolumeOffset != installed.Driver.VolumeOffset);
        if (moved || !plan.CanExecute || !HasX64DxeVolume(image, plan))
        {
            string reason = !moved && !plan.CanExecute ? plan.Reason switch
            {
                TurboCheckDriverReason.Duplicate => "ReBarConflict",
                TurboCheckDriverReason.Incomplete => "ReBarIncomplete",
                TurboCheckDriverReason.AlreadyCurrent => "ReBarCurrent",
                TurboCheckDriverReason.SourceChanged => OperationError.UefiDriverUpdateSourceChanged,
                _ => "ReBarNoSpace"
            } : "ReBarNoSpace";
            throw new InvalidDataException(reason);
        }

        // The common writer reauthorizes the physical plan and checks every unrelated driver.
        byte[] output = driver.Apply(source, plan, token);
        ReBarReport result = Inspect(BiosImageLoader.Analyze(output, cancellationToken: token));
        if (result.BlockReason is not null || result.Modules is not [{ IsCurrent: true } current] ||
            current.Package != package || current.Driver.VolumeOffset != plan.VolumeOffset)
            throw new InvalidDataException(OperationError.UefiDriverUpdateOutputInvalid);
        return output;
    }

    private static bool HasX64DxeVolume(BiosImage image, TurboCheckDriverPlan plan)
    {
        var drivers = plan.IsNested ? image.NestedTurboDxe?.Drivers : image.UefiDrivers;
        return drivers?.Drivers.Any(d => d.VolumeOffset == plan.VolumeOffset &&
            d.Kind is UefiDriverKind.Dxe or UefiDriverKind.CombinedPeimDxe or UefiDriverKind.CombinedMmDxe &&
            !ReBarCatalog.Packages.Any(p => p.FileGuid == d.FileGuid) &&
            d.Executables.Any(e => e is { Machine: UefiMachine.X64, StructurallyValid: true,
                Subsystem: UefiExecutableSubsystem.EfiBootServiceDriver or UefiExecutableSubsystem.EfiRuntimeDriver })) == true;
    }
}
