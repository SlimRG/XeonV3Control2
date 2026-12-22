namespace XeonV3Control.Core;

/// <summary>Read-only me_cleaner-style classification of an ME 9.x module list.</summary>
public sealed record IntelEngineCleanPlan(string? Version,
    IReadOnlyList<string> KeptModules, IReadOnlyList<string> RemovedModules);

/// <summary>
/// First stage of the me_cleaner port (docs/ME-CLEANER-PLAN.md): classify which
/// modules of the FTPR partition must be kept. Cleaning is not implemented yet.
/// </summary>
public static class IntelEngineCleaner
{
    // me_cleaner.py:30 - the modules ME 6-10 needs to boot.
    private static readonly string[] EssentialModules = ["ROMP", "BUP"];

    public static IntelEngineCleanPlan Plan(ReadOnlySpan<byte> engineRegion, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engineRegion, 0);
        if (!report.RegionPresent || report.Modules.Count == 0)
            throw new InvalidDataException("The Engine region has no ME module directory.");
        if (report.Family != IntelEngineFirmwareFamily.ManagementEngine)
            throw new InvalidDataException("Only ME 9.x images are supported; SPS is not.");

        static bool Essential(string name) =>
            EssentialModules.Contains(name, StringComparer.Ordinal);
        string[] names = report.Modules.Select(module => module.Name)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new(report.Version,
            names.Where(Essential).ToArray(),
            names.Where(name => !Essential(name)).ToArray());
    }

    /// <summary>
    /// $FPT header checksum: two's complement of bytes 0x00-0x2F with byte 0x1B
    /// (the checksum itself) excluded, so their sum is zero modulo 256.
    /// </summary>
    public static byte FptHeaderChecksum(ReadOnlySpan<byte> header)
    {
        if (header.Length < 0x30) throw new ArgumentException("The $FPT header is shorter than 0x30 bytes.", nameof(header));
        int sum = 0;
        for (int index = 0; index < 0x30; ++index)
            if (index != 0x1B) sum += header[index];
        return (byte)((0x100 - (sum & 0xFF)) & 0xFF);
    }

    /// <summary>Writes the $FPT header checksum into a region that starts with $FPT.</summary>
    public static void CorrectFptChecksum(Span<byte> region)
    {
        if (region.Length < 0x30) throw new ArgumentException("The $FPT header is shorter than 0x30 bytes.", nameof(region));
        region[0x1B] = 0;
        region[0x1B] = FptHeaderChecksum(region);
    }
}
