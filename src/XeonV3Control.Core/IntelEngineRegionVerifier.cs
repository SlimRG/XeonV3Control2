namespace XeonV3Control.Core;

/// <summary>Result of validating a candidate ME region before it may be written.</summary>
public sealed record IntelEngineVerification(bool Valid, IntelEngineFirmwareReport Report,
    IReadOnlyList<string> Issues);

/// <summary>
/// Generalized pre-write verification of an Intel Engine region: structure, partition
/// bounds and the modules ME 9.x needs to boot. Read-only.
/// </summary>
public static class IntelEngineRegionVerifier
{
    public static IntelEngineVerification Verify(ReadOnlySpan<byte> region, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var issues = new List<string>();
        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(region, 0);
        if (!report.RegionPresent)
        {
            issues.Add("The region is empty, erased or not an Intel Engine image.");
            return new IntelEngineVerification(false, report, issues);
        }
        if (report.Family == IntelEngineFirmwareFamily.Unknown)
            issues.Add("The Engine family is unknown.");
        if (report.PartitionTable is null || report.PartitionCount == 0)
            issues.Add("The $FPT partition table is missing.");
        long end = 0;
        foreach (IntelEnginePartition partition in report.Partitions.OrderBy(item => item.Offset))
        {
            if (partition.Offset < end)
                issues.Add($"Partition {partition.Name} overlaps the previous one.");
            if (partition.Offset < 0 || partition.Size <= 0 || partition.Offset + partition.Size > region.Length)
                issues.Add($"Partition {partition.Name} lies outside the Engine region.");
            end = Math.Max(end, partition.Offset + partition.Size);
        }
        if (report.Family == IntelEngineFirmwareFamily.ManagementEngine)
        {
            if (report.ModuleCount == 0) issues.Add("The FTPR module directory is missing.");
            if (!report.Modules.Any(module => module.Name == "BUP"))
                issues.Add("The BUP module needed to boot ME is missing.");
            if (string.IsNullOrEmpty(report.Version)) issues.Add("The ME version is missing.");
        }
        return new IntelEngineVerification(issues.Count == 0, report, issues);
    }
}
