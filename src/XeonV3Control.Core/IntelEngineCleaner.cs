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
        // $FPT sits at 0 or after a 16-byte pre-header; the table offsets below
        // are relative to it (me_cleaner uses the absolute form for the pre-header).
        int fpt = engineRegion.StartsWith("$FPT"u8) ? 0 : 0x10;
        byte[] output = engineRegion.ToArray();
        // P1: never erase a range that an essential module occupies.
        (long Start, long End)[] essential = report.Modules
            .Where(module => EssentialModules.Contains(module.Name, StringComparer.Ordinal))
            .Select(module => (Start: module.Offset, End: module.Offset + module.Size)).ToArray();
        foreach (IntelEngineModule module in report.Modules)
        {
            // me_cleaner removes uncompressed (0) and LZMA (2) modules; Huffman (1) is E3.
            if (EssentialModules.Contains(module.Name, StringComparer.Ordinal) || module.Compression is not (0 or 2)) continue;
            long end = module.Offset + module.Size;
            if (module.Offset < 0 || module.Size <= 0 || end > output.Length)
                throw new InvalidDataException($"The module {module.Name} is outside the Engine region.");
            if (essential.Any(item => module.Offset < item.End && item.Start < end))
                throw new InvalidDataException($"The module {module.Name} overlaps an essential module.");
            Array.Fill(output, byte.MaxValue, (int)module.Offset, (int)module.Size);
        }
        RemoveHuffmanChunks(output, report);
        CorrectFptPartitions(output, fpt);
        return output;
    }

    // me_cleaner.py:130-153, 185-243: Huffman modules share one compressed stream
    // described by the LLUT. Chunks used by essential modules stay, the rest is erased.
    private static void RemoveHuffmanChunks(Span<byte> output, IntelEngineFirmwareReport report)
    {
        IntelEngineModule? huffman = report.Modules.FirstOrDefault(module => module.Compression == 1);
        if (huffman is null) return;
        int llut = (int)huffman.Offset;
        if (llut < 0 || llut > output.Length - 0x40) throw new InvalidDataException("The LLUT is outside the Engine region.");
        uint chunkCount = BitConverter.ToUInt32(output[(llut + 4)..]);
        ulong streamEnd = BitConverter.ToUInt32(output[(llut + 0x10)..]) + (ulong)BitConverter.ToUInt32(output[(llut + 0x14)..]);
        uint chunkSize = BitConverter.ToUInt32(output[(llut + 0x30)..]);
        uint addressBase = BitConverter.ToUInt32(output[(llut + 8)..]) + 0x10000000;
        // P1: bound the whole table with 64-bit arithmetic before indexing it.
        if (chunkCount == 0 || chunkSize == 0 || llut + 0x40 + (long)chunkCount * 4 > output.Length)
            throw new InvalidDataException("Invalid LLUT.");
        // A corrupted chunk size would collapse every module range to chunk 0 and
        // let the essential chunks be erased: it must be a sane power of two.
        if ((chunkSize & (chunkSize - 1)) != 0 || chunkSize > (uint)output.Length)
            throw new InvalidDataException("Invalid LLUT chunk size.");
        // The ME-relative chunk table offset is SpiBase plus bits 8-23 of AddrBase
        // (me_cleaner.py:291-316). This also detects a shifted virtual address base
        // when sparse chunks and the module range bounds alone cannot detect it.
        uint spiBase = BitConverter.ToUInt32(output[(llut + 0x0C)..]);
        ushort addressCorrection = BitConverter.ToUInt16(output[(llut + 9)..]);
        if ((ulong)spiBase + addressCorrection != (ulong)llut + 0x40)
            throw new InvalidDataException("The LLUT address base and SPI base do not match the chunk table offset.");
        var starts = new uint[chunkCount];
        var ends = new uint[chunkCount];
        var nonzero = new List<uint> { (uint)streamEnd };
        for (int index = 0; index < (int)chunkCount; ++index)
        {
            ReadOnlySpan<byte> chunk = output.Slice(llut + 0x40 + index * 4, 4);
            uint start = chunk[3] == 0x80 ? 0 : (uint)(chunk[0] | chunk[1] << 8 | chunk[2] << 16);
            starts[index] = start;
            if (start != 0) nonzero.Add(start);
        }
        nonzero.Sort();
        for (int index = 0; index < (int)chunkCount; ++index)
        {
            int position = starts[index] == 0 ? -1 : nonzero.IndexOf(starts[index]);
            ends[index] = position < 0 || position + 1 == nonzero.Count ? 0 : nonzero[position + 1];
        }
        var unremovable = new List<(uint Start, uint End)>();
        long maxModuleEnd = 0;
        foreach (IntelEngineModule module in report.Modules)
        {
            if (module.Compression != 1) continue;
            int header = (int)module.HeaderOffset;
            if (header < 0 || header > output.Length - 0x60) continue;
            uint moduleBase = BitConverter.ToUInt32(output[(header + 0x34)..]);
            uint moduleSize = BitConverter.ToUInt32(output[(header + 0x3C)..]);
            if (moduleBase < addressBase)
            {
                // Fail closed for essential modules: their chunks must never be erased.
                if (EssentialModules.Contains(module.Name, StringComparer.Ordinal))
                    throw new InvalidDataException($"The essential module {module.Name} is below the LLUT address base.");
                continue;
            }
            maxModuleEnd = Math.Max(maxModuleEnd, (long)moduleBase - addressBase + moduleSize);
            int firstChunk = (int)((moduleBase - addressBase) / chunkSize);
            int lastChunk = firstChunk + (int)(moduleSize / chunkSize);
            if (!EssentialModules.Contains(module.Name, StringComparer.Ordinal)) continue;
            // A corrupted LLUT must not hide the chunks of an essential module:
            // fail closed instead of erasing them.
            if (firstChunk < 0 || firstChunk > lastChunk || lastChunk >= (int)chunkCount)
                throw new InvalidDataException($"The essential module {module.Name} has an invalid chunk range.");
            for (int chunk = firstChunk; chunk <= lastChunk; ++chunk)
                if (starts[chunk] != 0) unremovable.Add((starts[chunk], ends[chunk]));
        }
        // The chunk size must agree with the module geometry: with D = max(d + m)
        // and J = highest nonzero chunk, ceil(D / N) <= S <= floor((D - 1) / J).
        int lastNonzero = -1;
        for (int index = 0; index < (int)chunkCount; ++index)
            if (starts[index] != 0) lastNonzero = index;
        if (maxModuleEnd > 0 && lastNonzero > 0)
        {
            long minimum = (maxModuleEnd + chunkCount - 1) / chunkCount;
            long maximum = (maxModuleEnd - 1) / lastNonzero;
            if (chunkSize < minimum || chunkSize > maximum)
                throw new InvalidDataException("The LLUT chunk size is inconsistent with the module layout.");
        }
        for (int index = 0; index < (int)chunkCount; ++index)
        {
            if (starts[index] == 0 || ends[index] <= starts[index]) continue;
            bool keep = unremovable.Any(item =>
                (item.Start <= starts[index] && starts[index] < item.End) ||
                (item.Start < ends[index] && ends[index] <= item.End));
            if (keep) continue;
            int end = (int)Math.Min(ends[index], (uint)output.Length);
            if (end > starts[index]) output.Slice((int)starts[index], end - (int)starts[index]).Fill(0xFF);
        }
    }

    // me_cleaner.py:773-829: the table keeps only FTPR; every other allocated
    // partition is erased, the entry count is rewritten and the EFFS flag cleared.
    private static void CorrectFptPartitions(Span<byte> output, int fpt)
    {
        uint entries = BitConverter.ToUInt32(output[(fpt + 4)..]);
        if (entries == 0 || fpt + 0x20 + (long)entries * 0x20 > output.Length) throw new InvalidDataException("Truncated $FPT table.");
        byte[] kept = [];
        for (int index = 0; index < (int)entries; ++index)
        {
            ReadOnlySpan<byte> entry = output.Slice(fpt + 0x20 + index * 0x20, 0x20);
            uint flags = BitConverter.ToUInt32(entry[0x1C..]);
            string name = System.Text.Encoding.ASCII.GetString(entry[..4]).TrimEnd('\0');
            uint start = BitConverter.ToUInt32(entry[8..]);
            uint size = BitConverter.ToUInt32(entry[12..]);
            if (IntelEngineFirmwareInspector.IsUnallocatedPartition(entry) ||
                (flags & 0x7F) == 2 || start == 0 || size == 0 || (ulong)start + size > (ulong)output.Length) continue;
            if (name == "FTPR") kept = [.. kept, .. entry];
            else output.Slice((int)start, (int)size).Fill(0xFF);
        }
        kept.CopyTo(output[(fpt + 0x20)..]);
        output.Slice(fpt + 0x20 + kept.Length, (int)entries * 0x20 - kept.Length).Fill(0xFF);
        BitConverter.TryWriteBytes(output[(fpt + 4)..], (uint)(kept.Length / 0x20));
        BitConverter.TryWriteBytes(output[(fpt + 0x14)..], BitConverter.ToUInt32(output[(fpt + 0x14)..]) & ~1u);
        CorrectFptChecksum(output);
    }

    /// <summary>
    /// $FPT header checksum: two's complement of bytes 0x00-0x2F with byte 0x1B
    /// (the checksum itself) excluded, so their sum is zero modulo 256.
    /// </summary>
    public static byte FptHeaderChecksum(ReadOnlySpan<byte> header)
    {
        if (header.Length < 0x30) throw new ArgumentException("The $FPT header is shorter than 0x30 bytes.", nameof(header));
        // The checksum byte is $FPT + 0xB: 0x0B without a pre-header, 0x1B with it.
        bool direct = header.StartsWith("$FPT"u8);
        int checksum = direct ? 0x0B : 0x1B;
        // Without a pre-header the parser validates the 0x20-byte header;
        // me_cleaner sums 0x30 bytes for the pre-header layout.
        int length = direct ? 0x20 : 0x30;
        int sum = 0;
        for (int index = 0; index < length; ++index)
            if (index != checksum) sum += header[index];
        return (byte)((0x100 - (sum & 0xFF)) & 0xFF);
    }

    /// <summary>Writes the $FPT header checksum into a region that starts with $FPT.</summary>
    public static void CorrectFptChecksum(Span<byte> region)
    {
        if (region.Length < 0x30) throw new ArgumentException("The $FPT header is shorter than 0x30 bytes.", nameof(region));
        bool direct = region.StartsWith("$FPT"u8);
        int checksum = direct ? 0x0B : 0x1B;
        region[checksum] = 0;
        region[checksum] = FptHeaderChecksum(region);
    }
}
