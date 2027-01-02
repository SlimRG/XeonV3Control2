namespace XeonV3Control.Core;

public enum WindowsRaid0PathKind
{
    Unavailable,
    IntelRaidFirmware
}

public sealed record WindowsRaid0Module(
    string Component,
    string? Branch,
    string? Version,
    string? CandidateVersion,
    Guid FileGuid,
    long VolumeOffset,
    long FileOffset,
    string Sha256,
    bool UpdateAvailable);

/// <summary>
/// Evidence for the OS-compatible Windows boot path on X99: the vendor Intel RST/RSTe
/// firmware RAID module exposes a bootable RAID0 volume to Windows, and the matching
/// signed Intel Windows storage driver handles normal I/O and S3 power transitions.
/// This is separate from the custom pre-OS Raid0Dxe driver.
/// </summary>
public sealed record WindowsRaid0PathReport(
    WindowsRaid0PathKind Kind,
    IReadOnlyList<WindowsRaid0Module> Modules,
    string? Branch,
    string? Version,
    bool FirmwareUpdateAvailable,
    bool ReadyForSignedWindowsDriver,
    string? BlockReason)
{
    public const string NoFirmwareModule = nameof(NoFirmwareModule);
    public const string MultipleFirmwareModules = nameof(MultipleFirmwareModules);
    public const string UnknownBranch = nameof(UnknownBranch);
}

public static class WindowsRaid0Path
{
    public static readonly Guid IntelRaidFileGuid = new("91b4d9c1-141c-4824-8d02-3c298e36eb3f");

    public static WindowsRaid0PathReport Analyze(BiosImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return Analyze(image.X99UefiDriverUpdates);
    }

    internal static WindowsRaid0PathReport Analyze(IReadOnlyList<X99UefiDriverUpdatePlan> plans)
    {
        ArgumentNullException.ThrowIfNull(plans);
        var modules = plans
            .Where(plan => plan.Target.DriverGuid == IntelRaidFileGuid)
            .OrderBy(plan => plan.Target.VolumeOffset)
            .ThenBy(plan => plan.Target.FileOffset)
            .Select(plan =>
            {
                string? branch = BranchOf(plan);
                return new WindowsRaid0Module(
                    plan.Component,
                    branch,
                    plan.CurrentVersion,
                    plan.CandidateVersion,
                    plan.Target.DriverGuid,
                    plan.Target.VolumeOffset,
                    plan.Target.FileOffset,
                    plan.Target.ExpectedSha256,
                    plan.Disposition == X99UefiDriverUpdateDisposition.Ready);
            })
            .ToArray();
        if (modules.Length == 0)
        {
            return new(WindowsRaid0PathKind.Unavailable, modules, null, null, false, false,
                WindowsRaid0PathReport.NoFirmwareModule);
        }
        if (modules.Length != 1)
        {
            return new(WindowsRaid0PathKind.Unavailable, modules, null, null, modules.Any(m => m.UpdateAvailable), false,
                WindowsRaid0PathReport.MultipleFirmwareModules);
        }
        WindowsRaid0Module module = modules[0];
        if (module.Branch is null)
        {
            return new(WindowsRaid0PathKind.Unavailable, modules, null, module.Version, module.UpdateAvailable, false,
                WindowsRaid0PathReport.UnknownBranch);
        }
        return new(WindowsRaid0PathKind.IntelRaidFirmware, modules, module.Branch, module.Version,
            module.UpdateAvailable, true, null);
    }

    private static string? BranchOf(X99UefiDriverUpdatePlan plan)
    {
        if (!string.IsNullOrWhiteSpace(plan.Branch)) return plan.Branch;
        string text = $"{plan.Component} {plan.CurrentVersion}".ToUpperInvariant();
        if (text.Contains("RSTE", StringComparison.Ordinal)) return "RSTe";
        if (text.Contains("RST", StringComparison.Ordinal)) return "RST";
        return null;
    }
}
