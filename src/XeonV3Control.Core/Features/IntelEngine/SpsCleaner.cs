using System.Buffers.Binary;
using System.Security.Cryptography;

namespace XeonV3Control.Core;

/// <summary>Selective offline removal of SPS 3.x Huffman module data.</summary>
public static class SpsCleaner
{
    private const int LlutHeaderBytes = 0x40;
    private const int ChunkBytes = 0x400;
    private const int ManifestHeaderBytes = 0x284;
    private const int FptChecksum16Offset = 0xF0;

    private readonly record struct DataRange(int Offset, int Length);

    public static byte[] Clean(ReadOnlySpan<byte> engineRegion, IReadOnlySet<string> remove,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(remove);
        token.ThrowIfCancellationRequested();
        var selected = new HashSet<string>(remove, StringComparer.Ordinal);
        if (selected.Any(name => !SpsModuleClassifier.CandidateModules.Contains(name, StringComparer.Ordinal)))
            throw new ArgumentException("Only SPS candidate modules may be removed.", nameof(remove));

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engineRegion, 0);
        if (report.Family != IntelEngineFirmwareFamily.ServerPlatformServices ||
            report.PartitionTable is not { Offset: 0x10, HeaderLength: 0x30, DeclaredPartitionCount: 6 } ||
            engineRegion.Length < FptChecksum16Offset + sizeof(ushort) ||
            Read16(engineRegion, FptChecksum16Offset) != FptChecksum16(engineRegion))
            throw new InvalidDataException("Invalid SPS 3.x partition table.");

        long previousEnd = FptChecksum16Offset + sizeof(ushort);
        foreach (IntelEnginePartition partition in report.Partitions.OrderBy(item => item.Offset))
        {
            if (partition.Offset < previousEnd)
                throw new InvalidDataException("Overlapping SPS partitions.");
            previousEnd = partition.Offset + partition.Size;
        }

        IntelEnginePartition opr1 = GetPartition(report, "OPR1");
        IntelEnginePartition ftpr = GetPartition(report, "FTPR");
        IntelEngineModule[] boot = ModulesInPartition(report, ftpr);
        IntelEngineModule[] operational = ModulesInPartition(report, opr1);
        if (boot.Length != 1 || boot[0].Name != "BUP" || boot[0].Compression != 0 ||
            operational.Select(module => module.Name).Distinct(StringComparer.Ordinal).Count() != operational.Length ||
            !SpsModuleClassifier.EssentialModules.All(name => operational.Any(module => module.Name == name)) ||
            !selected.All(name => operational.Any(module => module.Name == name && module.Compression == 1)))
            throw new InvalidDataException("Incomplete or ambiguous SPS module directory.");

        int manifestLength = checked((int)(Read32(engineRegion, (int)opr1.Offset + 0x18) * 4L));
        ReadOnlySpan<byte> manifest = engineRegion.Slice((int)opr1.Offset, manifestLength);
        VerifyManifest(manifest);

        IntelEngineModule[] huffman = operational.Where(module => module.Compression == 1).ToArray();
        IntelEngineModule? bup = operational.SingleOrDefault(module => module.Name == "BUP");
        if (huffman.Length == 0 || bup is not { Compression: 0 } ||
            huffman.Any(module => module.Size != 0 || module.Offset != huffman[0].Offset))
            throw new InvalidDataException("Invalid SPS Huffman module directory.");

        // Keep the complete FTPR and every direct-data module. The parser has
        // already bounded their offsets and sizes within their partitions.
        var preserved = new List<DataRange> { new((int)ftpr.Offset, (int)ftpr.Size) };
        var direct = operational.Where(module => module.Compression != 1)
            .Select(module => new DataRange((int)module.Offset, (int)module.Size))
            .OrderBy(range => range.Offset).ToArray();
        for (int index = 1; index < direct.Length; index++)
        {
            if (direct[index].Offset < direct[index - 1].Offset + (long)direct[index - 1].Length)
                throw new InvalidDataException("Overlapping SPS direct-data modules.");
        }
        preserved.AddRange(direct);
        List<DataRange> erased = PlanChunks(engineRegion, opr1, manifestLength, huffman,
            bup, direct, selected, preserved, token);

        byte[] before = HashRanges(engineRegion, preserved, token);
        byte[] output = engineRegion.ToArray();
        foreach (DataRange range in erased)
        {
            token.ThrowIfCancellationRequested();
            output.AsSpan(range.Offset, range.Length).Fill(byte.MaxValue);
        }
        IntelEngineCleaner.CorrectFptChecksum(output);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(FptChecksum16Offset), FptChecksum16(output));

        token.ThrowIfCancellationRequested();
        IntelEngineFirmwareReport verification = IntelEngineFirmwareInspector.InspectRegion(output, 0);
        if (verification.Family != report.Family || verification.PartitionTable != report.PartitionTable ||
            !verification.Partitions.SequenceEqual(report.Partitions) ||
            !verification.Modules.SequenceEqual(report.Modules) ||
            !verification.Manifests.SequenceEqual(report.Manifests) ||
            !manifest.SequenceEqual(output.AsSpan((int)opr1.Offset, manifestLength)) ||
            !before.AsSpan().SequenceEqual(HashRanges(output, preserved, token)))
            throw new InvalidDataException("SPS cleanup changed preserved firmware data.");
        VerifyManifest(output.AsSpan((int)opr1.Offset, manifestLength));
        token.ThrowIfCancellationRequested();
        return output;
    }

    private static List<DataRange> PlanChunks(ReadOnlySpan<byte> region, IntelEnginePartition opr1,
        int manifestLength, IntelEngineModule[] modules, IntelEngineModule bup, DataRange[] direct,
        HashSet<string> selected, List<DataRange> preserved, CancellationToken token)
    {
        int llut = (int)modules[0].Offset;
        long partitionEnd = opr1.Offset + opr1.Size;
        if (llut < opr1.Offset + manifestLength || llut + (long)LlutHeaderBytes > partitionEnd)
            throw new InvalidDataException("LLUT header lies outside OPR1.");
        uint count = Read32(region, llut + 4);
        uint rawBase = Read32(region, llut + 8);
        long addressBase = rawBase + 0x10000000L;
        long tableEnd = llut + (long)LlutHeaderBytes + count * 4L;
        uint streamStart = Read32(region, llut + 0x14);
        long streamEnd = streamStart + (long)Read32(region, llut + 0x10);
        if (!region[llut..].StartsWith("LLUT"u8) || count == 0 ||
            Read32(region, llut + 0x30) != ChunkBytes ||
            Read32(region, llut + 0x0C) + (long)((rawBase >> 8) & 0xFFFF) != llut + (long)LlutHeaderBytes ||
            addressBase != modules.Min(module => module.LoadAddress) ||
            tableEnd > streamStart || streamStart >= streamEnd ||
            streamEnd != bup.Offset || streamEnd > partitionEnd ||
            direct.Any(range => range.Offset < streamEnd && llut < range.Offset + (long)range.Length))
            throw new InvalidDataException("Invalid SPS LLUT geometry.");

        var removeChunk = new bool[(int)count];
        var keepChunk = new bool[(int)count];
        foreach (IntelEngineModule module in modules)
        {
            token.ThrowIfCancellationRequested();
            long start = module.LoadAddress - addressBase;
            uint codeSize = Read32(region, (int)module.HeaderOffset + 0x3C);
            long end = start + codeSize;
            if (start < 0 || codeSize == 0 || end > count * (long)ChunkBytes)
                throw new InvalidDataException($"Invalid SPS chunk range for {module.Name}.");
            int first = (int)(start / ChunkBytes);
            int last = (int)((end - 1) / ChunkBytes);
            bool[] membership = selected.Contains(module.Name) ? removeChunk : keepChunk;
            membership.AsSpan(first, last - first + 1).Fill(true);
        }

        // LLUT entries may share compressed data, even at nonadjacent virtual
        // addresses. Delete a physical range only if all its references can go.
        var physical = new SortedDictionary<int, (byte Flags, bool Erase)>();
        for (int index = 0; index < (int)count; index++)
        {
            token.ThrowIfCancellationRequested();
            uint entry = Read32(region, llut + LlutHeaderBytes + index * 4);
            if (entry == 0x80000000u)
                continue;
            byte flags = (byte)(entry >> 24);
            int offset = (int)(entry & 0xFFFFFF);
            if (flags is not (0 or 0x40 or 0xC0) || offset < streamStart || offset >= streamEnd ||
                (!removeChunk[index] && !keepChunk[index]))
                throw new InvalidDataException("Invalid SPS LLUT chunk entry.");
            bool erase = removeChunk[index] && !keepChunk[index];
            if (physical.TryGetValue(offset, out var existing))
            {
                if (existing.Flags != flags)
                    throw new InvalidDataException("Conflicting SPS LLUT chunk flags.");
                erase &= existing.Erase;
            }
            physical[offset] = (flags, erase);
        }
        if (physical.Count == 0 || physical.First().Key != streamStart)
            throw new InvalidDataException("Invalid SPS Huffman stream start.");

        // Hash the LLUT and all kept compressed ranges, including ranges
        // shared with a selected module. This verifies actual stored data.
        preserved.Add(new(llut, (int)(streamStart - llut)));
        var erased = new List<DataRange>();
        int endOffset = (int)streamEnd;
        foreach (var item in physical.Reverse())
        {
            var range = new DataRange(item.Key, endOffset - item.Key);
            (item.Value.Erase ? erased : preserved).Add(range);
            endOffset = item.Key;
        }
        return erased;
    }

    private static IntelEnginePartition GetPartition(IntelEngineFirmwareReport report, string name)
    {
        IntelEnginePartition[] matches = report.Partitions.Where(partition => partition.Name == name).ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidDataException($"Ambiguous SPS {name} partition.");
    }

    private static IntelEngineModule[] ModulesInPartition(IntelEngineFirmwareReport report, IntelEnginePartition partition) =>
        report.Modules.Where(module => module.HeaderOffset >= partition.Offset &&
            module.HeaderOffset < partition.Offset + partition.Size).ToArray();

    internal static void VerifyManifest(ReadOnlySpan<byte> manifest)
    {
        uint publicExponent = Read32(manifest, 0x180);
        if ((manifest[0x17F] & 0x80) == 0 || (manifest[0x80] & 1) == 0 ||
            publicExponent < 3 || (publicExponent & 1) == 0)
            throw new InvalidDataException("Invalid SPS OPR1 RSA public key.");
        byte[] modulus = manifest.Slice(0x80, 0x100).ToArray();
        byte[] exponent = manifest.Slice(0x180, 4).TrimEnd((byte)0).ToArray();
        byte[] signature = manifest.Slice(0x184, 0x100).ToArray();
        Array.Reverse(modulus);
        Array.Reverse(exponent);
        Array.Reverse(signature);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(manifest[..0x80]);
        hash.AppendData(manifest[ManifestHeaderBytes..]);
        try
        {
            using RSA rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = exponent });
            if (rsa.KeySize != 2048 ||
                !rsa.VerifyHash(hash.GetHashAndReset(), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw new InvalidDataException("Invalid SPS OPR1 manifest signature.");
        }
        catch (CryptographicException exception)
        {
            throw new InvalidDataException("Invalid SPS OPR1 RSA key or signature.", exception);
        }
    }

    private static byte[] HashRanges(ReadOnlySpan<byte> region, List<DataRange> ranges, CancellationToken token)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (DataRange range in ranges)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(region.Slice(range.Offset, range.Length));
        }
        return hash.GetHashAndReset();
    }

    private static ushort FptChecksum16(ReadOnlySpan<byte> region)
    {
        int sum = 0;
        foreach (byte value in region[0x30..FptChecksum16Offset])
            sum += value;
        return (ushort)(~sum & 0xFFFF);
    }

    private static ushort Read16(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    private static uint Read32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
}
