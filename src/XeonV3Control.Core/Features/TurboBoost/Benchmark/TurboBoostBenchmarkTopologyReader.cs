using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;

namespace XeonV3Control.Core;

// Windows x64 SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX (RelationAll).
public static class TurboBoostBenchmarkTopologyReader
{
    private const int RelationCore = 0;
    private const int RelationNumaNode = 1;
    private const int RelationCache = 2;
    private const int RelationPackage = 3;
    private const int RelationNumaNodeEx = 6;
    private const int DataCache = 2;
    private const int UnifiedCache = 0;

    private readonly record struct Affinity(ushort Group, ulong Mask);
    private sealed record Cache(int Level, int Type, int Bytes, int LineBytes, Affinity[] Affinities)
    {
        internal bool IncludesData => Type is DataCache or UnifiedCache;
        internal bool Covers(ushort group, ulong bit) => Affinities.Any(a => a.Group == group && (a.Mask & bit) != 0);
    }

    public static TurboBoostBenchmarkTopology Parse(
        ReadOnlySpan<byte> data, string? processAffinityKey, ushort? preferredGroup, ulong processMask)
    {
        var layout = new List<string>();
        var caches = new List<Cache>();
        var packages = new List<Affinity[]>();
        var nodes = new HashSet<uint>();
        int cores = 0;
        for (int offset = 0; offset < data.Length;)
        {
            ReadOnlySpan<byte> entry = data[offset..];
            if (entry.Length < 8) throw new InvalidDataException("Truncated benchmark topology.");
            int relationship = BinaryPrimitives.ReadInt32LittleEndian(entry);
            int length = BinaryPrimitives.ReadInt32LittleEndian(entry[4..]);
            if (length < 8 || length > entry.Length) throw new InvalidDataException("Invalid topology entry length.");
            entry = entry[..length];
            offset += length;

            switch (relationship)
            {
                case RelationCore:
                case RelationPackage:
                {
                    Affinity[] masks = ReadAffinities(entry, 32, false);
                    if (relationship == RelationCore) cores++;
                    else packages.Add(masks);
                    layout.Add(FormattableString.Invariant($"{relationship}:{entry[8]}:{entry[9]}:{Format(masks)}"));
                    break;
                }
                case RelationNumaNode:
                case RelationNumaNodeEx:
                {
                    Affinity[] masks = ReadAffinities(entry, 32, relationship == RelationNumaNode);
                    uint node = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
                    nodes.Add(node);
                    layout.Add(FormattableString.Invariant($"{relationship}:{node}:{Format(masks)}"));
                    break;
                }
                case RelationCache:
                {
                    Affinity[] masks = ReadAffinities(entry, 40, true);
                    int level = entry[8];
                    int line = BinaryPrimitives.ReadUInt16LittleEndian(entry[10..]);
                    int bytes = BinaryPrimitives.ReadInt32LittleEndian(entry[12..]);
                    int type = BinaryPrimitives.ReadInt32LittleEndian(entry[16..]);
                    if (level == 0 || bytes <= 0 || line <= 0) throw new InvalidDataException("Invalid cache topology.");
                    caches.Add(new(level, type, bytes, line, masks));
                    layout.Add(FormattableString.Invariant($"{relationship}:{level}:{type}:{bytes}:{line}:{entry[9]}:{Format(masks)}"));
                    break;
                }
            }
        }
        if (cores == 0 || packages.Count == 0 || nodes.Count == 0)
            throw new InvalidDataException("Incomplete benchmark topology.");
        layout.Sort(StringComparer.Ordinal);
        return new(string.Join(';', layout), processAffinityKey, packages.Count, nodes.Count,
            SelectMemoryTarget(packages, caches, preferredGroup, processMask));
    }

    private static TurboBoostBenchmarkMemoryTarget? SelectMemoryTarget(
        List<Affinity[]> packages, List<Cache> caches, ushort? preferredGroup, ulong processMask)
    {
        foreach (IGrouping<ushort, Affinity> group in packages.SelectMany(p => p).GroupBy(a => a.Group).OrderBy(g => g.Key))
        {
            if (preferredGroup is ushort expected && expected != group.Key) continue;
            ulong cpus = group.Aggregate(0UL, (mask, affinity) => mask | affinity.Mask);
            if (preferredGroup is not null) cpus &= processMask;
            while (cpus != 0)
            {
                int cpu = BitOperations.TrailingZeroCount(cpus);
                ulong bit = 1UL << cpu;
                cpus &= ~bit;
                Cache[] levels = caches.Where(c => c.IncludesData && c.Covers(group.Key, bit)).ToArray();
                Cache[] l3 = levels.Where(c => c.Level == 3).ToArray();
                if (l3.Length != 1) continue;
                Cache[] l2 = levels.Where(c => c.Level == 2).ToArray();
                int l2Bytes = l2.Length == 1 ? l2[0].Bytes : 0;
                var target = TurboBoostBenchmarkMemoryTarget.Create(
                    group.Key, cpu, l2Bytes, l3[0].Bytes, l3[0].LineBytes, levels.Any(c => c.Level > 3));
                if (target is not null) return target;
            }
        }
        return null;
    }

    private static Affinity[] ReadAffinities(ReadOnlySpan<byte> entry, int firstMask, bool legacySingleMask)
    {
        if (entry.Length < firstMask) throw new InvalidDataException("Truncated topology affinity.");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(entry[(firstMask - 2)..]);
        if (count == 0 && legacySingleMask) count = 1;
        const int affinityBytes = 16;
        if (count == 0 || firstMask + count * affinityBytes != entry.Length)
            throw new InvalidDataException("Invalid topology affinity count.");
        var masks = new Affinity[count];
        var seen = new HashSet<ushort>();
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> value = entry[(firstMask + i * affinityBytes)..];
            ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(value);
            ushort group = BinaryPrimitives.ReadUInt16LittleEndian(value[8..]);
            if (mask == 0 || !seen.Add(group)) throw new InvalidDataException("Invalid topology group mask.");
            masks[i] = new(group, mask);
        }
        return masks.OrderBy(a => a.Group).ToArray();
    }

    private static string Format(Affinity[] masks) => string.Join(',', masks.Select(a =>
        a.Group.ToString(CultureInfo.InvariantCulture) + "=" + a.Mask.ToString("X", CultureInfo.InvariantCulture)));
}
