namespace XeonV3Control.Core;

public sealed record IntelEngineCatalogEntry(string Family, string Version, int Size, string Sha256,
    string Source, int PartitionCount, int ModuleCount);

/// <summary>Read-only catalog of identified Intel ME and SPS regions.</summary>
public static class IntelEngineCatalog
{
    public static IReadOnlyList<IntelEngineCatalogEntry> PinnedEntries { get; } =
        Array.AsReadOnly<IntelEngineCatalogEntry>(
        [
            new("SPS", "3.1.3.23", 8384512,
                "89912EF37AA1E4F00158DA3901432641919AE8521799946A8820F8A46DD9BE45",
                "Firmware/TpmRepair/X10X99/engine-region.bin", 6, 0)
        ]);

    public static IntelEngineCatalogEntry? FromImage(ReadOnlySpan<byte> image, BiosImage bios)
    {
        ArgumentNullException.ThrowIfNull(bios);
        return FromReport(IntelEngineFirmwareInspector.Inspect(image, bios.Regions), bios.FilePath);
    }

    /// <summary>Builds the catalog entry from an already computed firmware report.</summary>
    public static IntelEngineCatalogEntry? FromReport(IntelEngineFirmwareReport report, string source)
    {
        ArgumentNullException.ThrowIfNull(report);
        string? family = report.Family switch
        {
            IntelEngineFirmwareFamily.ManagementEngine => "ME",
            IntelEngineFirmwareFamily.ServerPlatformServices => "SPS",
            _ => null
        };
        if (!report.RegionPresent || report.RegionSha256 is null || family is null)
        {
            return null;
        }

        return new(family, report.Version ?? string.Empty, checked((int)report.RegionLength),
            report.RegionSha256, source, report.PartitionCount, report.ModuleCount);
    }

    public static IReadOnlyList<IntelEngineCatalogEntry> Merge(IEnumerable<IntelEngineCatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return entries
            .GroupBy(entry => entry.Sha256, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First() with
            {
                Source = string.Join(';', group.Select(entry => entry.Source).Distinct(StringComparer.Ordinal))
            })
            .ToArray();
    }
}
