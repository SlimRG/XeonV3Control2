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
            // ME 9.x collection from the dataset: 15 distinct regions, hashes only.
            new("ME", "9.1.30.1008", 8384512,
                "56D16E4A51783C0A65ACBF0A15C55A005531AB3C4021C8AD1CFF9C8AB29DC83E", "dataset", 9, 10),
            new("ME", "9.1.30.1008", 8384512,
                "ACE5C916C6D0C21F2EE8465D84F5114F62E281AE3552EDCC362E7AE677346661", "dataset", 9, 10),
            new("ME", "9.1.30.1008", 8384512,
                "7D2CEB6CAC06862E3AA074B0C2C8D3A23A7CC967D4005B5F5C3C543BA1A15CA9", "dataset", 9, 10),
            new("ME", "9.1.30.1008", 8384512,
                "90EFC39A38261C8A17F301D5ECB26CEB0CE2D8281ADB6AEE5922A9185AC23DEC", "dataset", 9, 10),
            new("ME", "9.1.30.1008", 8384512,
                "BE2D8CDDF853142452140ED8027C88E3F26B88843D5F74092C1A4A6B396E8E51", "dataset", 9, 10),
            new("ME", "9.1.30.1008", 8384512,
                "68880553A4121CBFEF2914F9D7699767447E522A81A3CDF0A3CF8729C6E236F8", "dataset", 9, 10),
            new("ME", "9.1.30.1008", 8384512,
                "379CF2A363D3A5B58E3092BA3CD4D4CE7FF53AB9D9003835E8CCBE7D7EB5EAB9", "dataset", 9, 10),
            new("ME", "9.1.30.1008", 8384512,
                "1E6F7997639EB62686A57B09E721AAAE307731FD3CB3D616072EBA200A30D643", "dataset", 9, 10),
            new("ME", "9.1.30.1008", 8384512,
                "BBFB2E2C0A8F7376F5186D54A6DCC7FA279129A8AB37A9FF1528E364B395A9D7", "dataset", 9, 10),
            new("ME", "9.1.37.1002", 8384512,
                "1D2DD3B301AA7D8EBC2A3CAF023A2754B5F7174BAA1842DAD58402FF5EBA0AA6", "dataset", 9, 11),
            new("ME", "9.1.37.1002", 8384512,
                "382A6F68542615B77D3AF8583E5308571C60998E62DF02E56686F38748740A34", "dataset", 9, 11),
            new("ME", "9.1.40.1000", 8376320,
                "643A6518647FD3238B7E8E268AD8A2F6411059BE2178949D3ECC1F123835CB00", "dataset", 9, 11),
            new("ME", "9.1.40.1000", 8384512,
                "19D07B8518B84755592B015077B51A55F448CED2CA918218530DE64023A63167", "dataset", 9, 11),
            new("ME", "9.1.40.1000", 8376320,
                "08962838E3ACEA387A278AF246C8A29F390D1DE03E327BFA9A298E69AF7E55EE", "dataset", 9, 11),
            new("ME", "9.1.40.1000", 8384512,
                "2BF9C75D17273F2EC143CFDCDE6765C7737E88A8386FA8AE1E5A27F23EC5D08B", "dataset", 9, 11)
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
