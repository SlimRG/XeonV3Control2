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
                "Firmware/TpmRepair/X10X99/engine-region.bin", 6, 0),
            // Known identities from the public BIOS dataset: hashes only, no ME binary
            // is shipped with this application.
            new("ME", "9.1.37.1002", 8384512,
                "1D2DD3B301AA7D8EBC2A3CAF023A2754B5F7174BAA1842DAD58402FF5EBA0AA6", "dataset", 9, 11),
            new("ME", "9.1.30.1008", 8384512,
                "56D16E4A51783C0A65ACBF0A15C55A005531AB3C4021C8AD1CFF9C8AB29DC83E", "dataset", 9, 10),
            new("ME", "9.1.40.1000", 8376320,
                "643A6518647FD3238B7E8E268AD8A2F6411059BE2178949D3ECC1F123835CB00", "dataset", 9, 11)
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
