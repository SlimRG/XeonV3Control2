using XeonV3Control.Core;

namespace XeonV3Control.Core;

public sealed record NvUnlockInstallation(UefiDriverInfo Driver, bool IsCurrent);

public sealed record NvUnlockReport(IReadOnlyList<NvUnlockInstallation> Modules, string? BlockReason)
{
    public bool Installed => Modules.Count > 0;
    public bool IsCurrent => Modules.Count == 1 && Modules[0].IsCurrent;
    public bool CanInstall => BlockReason is null && Modules.Count == 0;
    public bool CanRemove => Modules.Count == 1 && BlockReason is null or "NvUnlockUnknown";
}

/// <summary>Installs or removes the standalone resident NvUnlockDxe FFS in an AMI/X99 image.</summary>
public static class NvUnlockImageUpdater
{
    public static readonly Guid FileGuid = new(ResidentConfigConstants.DriverFileGuid);
    internal static readonly EmbeddedTurboDriver Driver = new(FileGuid, "Firmware.NvUnlock", "NvUnlockDxe.ffs");
    public const string IncompleteReason = "NvUnlockIncomplete";
    public const string ConflictReason = "NvUnlockConflict";
    public const string UnknownReason = "NvUnlockUnknown";
    public const string AlreadyInstalledReason = "NvUnlockAlreadyInstalled";
    public const string NoSpaceReason = "NvUnlockNoSpace";
    public const string OutputInvalidReason = "NvUnlockOutputInvalid";

    public static NvUnlockReport Inspect(BiosImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        UefiDriverInfo[] copies = EmbeddedTurboDriver.AllDrivers(image)
            .Where(driver => driver.FileGuid == FileGuid).ToArray();
        var modules = copies.Select(driver => new NvUnlockInstallation(driver, false)).ToList();
        if (copies.Length == 1 && Driver.AnalysisHasCurrentInstallation(image))
        {
            modules[0] = modules[0] with { IsCurrent = true };
        }

        int toleratedContainers = image.NestedTurboDxe is null ? 0 : 1;
        bool coverageIncomplete = image.UefiDrivers.IncompleteVolumes > 0 ||
            image.UefiDrivers.UninspectedContainers > toleratedContainers ||
            image.NestedTurboDxe?.Incomplete == true;
        string? reason = coverageIncomplete ? IncompleteReason :
            copies.Length > 1 ? ConflictReason :
            copies.Length == 1 && !modules[0].IsCurrent ? UnknownReason : null;
        return new(modules.AsReadOnly(), reason);
    }

    public static async Task<BiosImage> InstallFileAsync(string sourcePath, string destinationPath,
        string expectedSourceSha256, CancellationToken token = default)
    {
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, expectedSourceSha256, OperationError.UefiDriverUpdateSourceChanged);
        byte[] output = Install(source, token);
        return await EmbeddedTurboDriver.CommitAsync(destinationPath, output, token);
    }

    internal static byte[] Install(byte[] source, CancellationToken token = default)
    {
        BiosImage image = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        NvUnlockReport report = Inspect(image);
        if (!report.CanInstall)
        {
            throw new InvalidDataException(report.BlockReason ?? AlreadyInstalledReason);
        }

        TurboCheckDriverPlan plan = Driver.Plan(source, image, TurboCheckDriverRequest.EnsureCurrent, token,
            preferNested: false);
        if (!plan.CanExecute)
        {
            throw new InvalidDataException(plan.Reason switch
            {
                TurboCheckDriverReason.AlreadyCurrent => AlreadyInstalledReason,
                TurboCheckDriverReason.Duplicate => ConflictReason,
                TurboCheckDriverReason.Incomplete => IncompleteReason,
                _ => NoSpaceReason
            });
        }

        byte[] output = Driver.Apply(source, plan, token);
        VerifyOutput(output, token);
        return output;
    }

    public static async Task<BiosImage> RemoveFileAsync(string sourcePath, string destinationPath,
        string expectedSourceSha256, CancellationToken token = default)
    {
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, expectedSourceSha256, OperationError.UefiDriverUpdateSourceChanged);
        BiosImage image = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        NvUnlockReport report = Inspect(image);
        if (!report.CanRemove)
        {
            throw new InvalidDataException(report.BlockReason ?? "NvUnlockNotInstalled");
        }

        TurboCheckDriverPlan plan = Driver.Plan(source, image, TurboCheckDriverRequest.Remove, token,
            preferNested: false);
        if (!plan.CanExecute)
        {
            throw new InvalidDataException(plan.Reason);
        }
        byte[] output = Driver.Apply(source, plan, token);
        BiosImage result = BiosImageLoader.Analyze(output, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(result);
        if (Inspect(result).Installed)
        {
            throw new InvalidDataException(OutputInvalidReason);
        }
        return await EmbeddedTurboDriver.CommitAsync(destinationPath, output, token);
    }

    private static void VerifyOutput(byte[] output, CancellationToken token)
    {
        BiosImage result = BiosImageLoader.Analyze(output, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(result);
        NvUnlockReport report = Inspect(result);
        if (report.BlockReason is not null || !report.IsCurrent)
        {
            throw new InvalidDataException(OutputInvalidReason);
        }
    }
}
