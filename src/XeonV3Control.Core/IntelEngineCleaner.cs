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
    /// Removes the non-essential uncompressed modules (filled with 0xFF) and
    /// corrects the $FPT checksum. Huffman/LZMA modules are left untouched.
    /// </summary>
    public static byte[] Clean(ReadOnlySpan<byte> engineRegion, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engineRegion, 0);
        if (!report.RegionPresent || report.Modules.Count == 0)
            throw new InvalidDataException("The Engine region has no ME module directory.");
        if (report.Family != IntelEngineFirmwareFamily.ManagementEngine)
            throw new InvalidDataException("Only ME 9.x images are supported; SPS is not.");
        byte[] output = engineRegion.ToArray();
        foreach (IntelEngineModule module in report.Modules)
        {
            // me_cleaner removes uncompressed (0) and LZMA (2) modules; Huffman (1) is E3.
            if (EssentialModules.Contains(module.Name, StringComparer.Ordinal) || module.Compression is not (0 or 2)) continue;
            long end = module.Offset + module.Size;
            if (module.Offset < 0 || module.Size <= 0 || end > output.Length)
                throw new InvalidDataException($"The module {module.Name} is outside the Engine region.");
            Array.Fill(output, byte.MaxValue, (int)module.Offset, (int)module.Size);
        }
        CorrectFptPartitions(output);
        return output;
    }

    // me_cleaner.py:773-829: the table keeps only FTPR; every other allocated
    // partition is erased, the entry count is rewritten and the EFFS flag cleared.
    private static void CorrectFptPartitions(Span<byte> output)
    {
        uint entries = BitConverter.ToUInt32(output[0x14..]);
        if (entries == 0 || 0x30 + (long)entries * 0x20 > output.Length) throw new InvalidDataException("Truncated $FPT table.");
        byte[] kept = [];
        for (int index = 0; index < (int)entries; ++index)
        {
            ReadOnlySpan<byte> entry = output.Slice(0x30 + index * 0x20, 0x20);
            uint flags = BitConverter.ToUInt32(entry[0x1C..]);
            string name = System.Text.Encoding.ASCII.GetString(entry[..4]).TrimEnd('\0');
            uint start = BitConverter.ToUInt32(entry[8..]);
            uint size = BitConverter.ToUInt32(entry[12..]);
            if ((flags & 0x7F) == 2 || start == 0 || size == 0 || (ulong)start + size > (ulong)output.Length) continue;
            if (name == "FTPR") kept = [.. kept, .. entry];
            else output.Slice((int)start, (int)size).Fill(0xFF);
        }
        kept.CopyTo(output[0x30..]);
        output.Slice(0x30 + kept.Length, (int)entries * 0x20 - kept.Length).Fill(0xFF);
        BitConverter.TryWriteBytes(output[0x14..], (uint)(kept.Length / 0x20));
        BitConverter.TryWriteBytes(output[0x24..], BitConverter.ToUInt32(output[0x24..]) & ~1u);
        CorrectFptChecksum(output);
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
