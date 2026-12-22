using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace XeonV3Control.Core;

public enum IntelEngineFirmwareFamily
{
    Unknown,
    ManagementEngine,
    ServerPlatformServices
}

public sealed record IntelEngineManifest(
    long Offset,
    ushort Major,
    ushort Minor,
    ushort Hotfix,
    ushort Build)
{
    public string Version => $"{Major}.{Minor}.{Hotfix}.{Build}";
}

/// <summary>Validated flash partition table metadata, including the number of slots on disk.</summary>
public sealed record IntelEnginePartitionTable(
    int Offset,
    byte HeaderVersion,
    byte EntryVersion,
    byte HeaderLength,
    uint DeclaredPartitionCount);

/// <summary>Allocated partition; Offset is relative to the start of the Engine region.</summary>
public sealed record IntelEnginePartition(string Name, string? Owner, long Offset, long Size);

/// <summary>
/// ME 9.x module in FTPR. Version is the enclosing manifest version; the module header
/// has no independent version field. Offsets are relative to the Engine region.
/// For Huffman modules, Offset refers to the shared LLUT, not individual compressed data.
/// </summary>
public sealed record IntelEngineModule(string Name, string Version, long HeaderOffset, long Offset,
    long Size = 0, int Compression = 0);

public sealed record IntelEngineFirmwareReport(
    bool RegionPresent,
    long RegionOffset,
    long RegionLength,
    string? RegionSha256,
    IntelEngineFirmwareFamily Family,
    string? Version,
    IReadOnlyList<IntelEngineManifest> Manifests,
    IReadOnlyList<string> Evidence)
{
    public IntelEnginePartitionTable? PartitionTable { get; init; }
    public IReadOnlyList<IntelEnginePartition> Partitions { get; init; } = [];
    public IReadOnlyList<IntelEngineModule> Modules { get; init; } = [];
    public int PartitionCount => Partitions.Count;
    public int ModuleCount => Modules.Count;

    public static IntelEngineFirmwareReport Empty { get; } = new(
        false, 0, 0, null, IntelEngineFirmwareFamily.Unknown, null, [], []);
}

/// <summary>One cataloged source image and its read-only Engine inventory.</summary>
public sealed record IntelEngineFirmwareCatalogEntry(string SourcePath, IntelEngineFirmwareReport Firmware);

public static class IntelEngineFirmwareCatalog
{
    /// <summary>
    /// Catalogs present Engine regions from already analyzed BIOS images, grouping exact
    /// region copies by SHA-256 while retaining the original source paths and offsets.
    /// </summary>
    public static IReadOnlyList<IGrouping<string, IntelEngineFirmwareCatalogEntry>> Create(
        IEnumerable<BiosImage> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        return images
            .Where(image => image.IntelEngineFirmware.RegionPresent &&
                image.IntelEngineFirmware.RegionSha256 is not null)
            .Select(image => new IntelEngineFirmwareCatalogEntry(image.FilePath, image.IntelEngineFirmware))
            .GroupBy(entry => entry.Firmware.RegionSha256!, StringComparer.Ordinal)
            .ToArray();
    }
}

/// <summary>
/// Read-only Intel Engine region fingerprinting. This intentionally does not attempt to
/// reconfigure, clean, patch, or otherwise mutate ME/SPS firmware.
/// </summary>
public static class IntelEngineFirmwareInspector
{
    private const int ManifestTagOffset = 0x1C;
    private const int ManifestVendorIdOffset = 0x10;
    private const int ManifestVersionOffset = 0x24;
    private const int ManifestMinimumBytes = 0x2C;
    private const uint IntelVendorId = 0x8086;
    private const int FptHeaderBytes = 0x20;
    private const int FptEntryBytes = 0x20;
    private const int FptPreHeaderBytes = 0x10;
    private const int Me9ManifestHeaderBytes = 0x284;
    private const int Me9ModuleTableOffset = 0x290;
    private const int Me9ModuleHeaderBytes = 0x60;

    private static ReadOnlySpan<byte> ManifestTag => "$MN2"u8;

    /// <summary>
    /// An FPT slot that carries no partition: the offset is all ones or the entry is
    /// erased. Shared by the parser and the cleaner so both agree on what to skip.
    /// </summary>
    internal static bool IsUnallocatedPartition(ReadOnlySpan<byte> entry) =>
        entry.Length >= 0x20 &&
        (BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]) == uint.MaxValue || entry[31] == byte.MaxValue);

    public static IntelEngineFirmwareReport Inspect(
        ReadOnlySpan<byte> image,
        IReadOnlyList<FlashRegion> regions)
    {
        ArgumentNullException.ThrowIfNull(regions);

        int imageLength = image.Length;
        FlashRegion? region = regions.FirstOrDefault(item =>
            item.Kind == FlashRegionKind.ME &&
            item.WithinImage &&
            item.Offset >= 0 &&
            item.Length > 0 &&
            item.Offset <= imageLength - item.Length);
        if (region is null || region.Length > int.MaxValue)
        {
            return IntelEngineFirmwareReport.Empty;
        }

        int regionOffset = checked((int)region.Offset);
        int regionLength = checked((int)region.Length);
        return InspectRegion(image.Slice(regionOffset, regionLength), region.Offset);
    }

    public static IntelEngineFirmwareReport InspectRegion(
        ReadOnlySpan<byte> engine,
        long regionOffset)
    {
        if (regionOffset < 0 || engine.IsEmpty || regionOffset > long.MaxValue - engine.Length ||
            IsErasedPlaceholder(engine))
        {
            return IntelEngineFirmwareReport.Empty;
        }

        string regionHash = Convert.ToHexString(SHA256.HashData(engine));

        var manifests = new List<IntelEngineManifest>();
        int searchOffset = 0;
        while (searchOffset <= engine.Length - ManifestTag.Length)
        {
            int relativeTag = engine[searchOffset..].IndexOf(ManifestTag);
            if (relativeTag < 0)
            {
                break;
            }

            int tagOffset = searchOffset + relativeTag;
            int manifestOffset = tagOffset - ManifestTagOffset;
            if (manifestOffset >= 0 && manifestOffset <= engine.Length - ManifestMinimumBytes &&
                BinaryPrimitives.ReadUInt32LittleEndian(engine.Slice(
                    manifestOffset + ManifestVendorIdOffset, sizeof(uint))) == IntelVendorId)
            {
                ushort major = BinaryPrimitives.ReadUInt16LittleEndian(
                    engine.Slice(manifestOffset + ManifestVersionOffset, sizeof(ushort)));
                ushort minor = BinaryPrimitives.ReadUInt16LittleEndian(
                    engine.Slice(manifestOffset + ManifestVersionOffset + 2, sizeof(ushort)));
                ushort hotfix = BinaryPrimitives.ReadUInt16LittleEndian(
                    engine.Slice(manifestOffset + ManifestVersionOffset + 4, sizeof(ushort)));
                ushort build = BinaryPrimitives.ReadUInt16LittleEndian(
                    engine.Slice(manifestOffset + ManifestVersionOffset + 6, sizeof(ushort)));

                if (major is > 0 and < 100 && minor < 1000 && hotfix < 1000)
                {
                    manifests.Add(new IntelEngineManifest(
                        regionOffset + manifestOffset,
                        major,
                        minor,
                        hotfix,
                        build));
                }
            }

            searchOffset = tagOffset + ManifestTag.Length;
        }

        var evidence = new List<string>();
        AddAsciiEvidence(engine, "SPS FW Health", evidence);
        AddAsciiEvidence(engine, "NM Health", evidence);
        AddAsciiEvidence(engine, "NM Exception", evidence);

        string[] versions = manifests
            .Select(item => item.Version)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string? version = versions.Length == 1 ? versions[0] : null;

        IntelEngineFirmwareFamily family = evidence.Any(item =>
                item.StartsWith("SPS ", StringComparison.Ordinal) ||
                item.StartsWith("NM ", StringComparison.Ordinal))
            ? IntelEngineFirmwareFamily.ServerPlatformServices
            : manifests.Any(item => item.Major == 9)
                ? IntelEngineFirmwareFamily.ManagementEngine
                : IntelEngineFirmwareFamily.Unknown;

        IntelEnginePartitionTable? partitionTable = ReadPartitionTable(engine, out var partitions);
        IReadOnlyList<IntelEngineModule> modules = family == IntelEngineFirmwareFamily.ManagementEngine
            ? ReadMe9Modules(engine, regionOffset, partitions, manifests)
            : [];

        return new IntelEngineFirmwareReport(
            true,
            regionOffset,
            engine.Length,
            regionHash,
            family,
            version,
            manifests,
            evidence)
        {
            PartitionTable = partitionTable,
            Partitions = partitions,
            Modules = modules
        };
    }

    private static IntelEnginePartitionTable? ReadPartitionTable(
        ReadOnlySpan<byte> engine, out IReadOnlyList<IntelEnginePartition> partitions)
    {
        partitions = [];
        int offset = engine.StartsWith("$FPT"u8) ? 0 : FptPreHeaderBytes;
        if (engine.Length < offset + FptHeaderBytes ||
            !engine[offset..].StartsWith("$FPT"u8))
        {
            return null;
        }

        ReadOnlySpan<byte> header = engine.Slice(offset, FptHeaderBytes);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        // FPT 2.0 with entry version 1.0. ME 9 / SPS 3 include the ROM-bypass
        // pre-header in both HeaderLength and the additive checksum.
        int entriesOffset = offset + FptHeaderBytes;
        if (header[8] != 0x20 || header[9] != 0x10 || header[10] != entriesOffset ||
            count == 0 || count > (engine.Length - entriesOffset) / FptEntryBytes)
        {
            return null;
        }
        int checksum = 0;
        foreach (byte value in engine[..entriesOffset])
        {
            checksum += value;
        }
        if ((checksum & 0xFF) != 0)
        {
            return null;
        }

        int entriesEnd = entriesOffset + (int)count * FptEntryBytes;
        var result = new List<IntelEnginePartition>();
        for (int index = 0; index < count; index++)
        {
            ReadOnlySpan<byte> entry = engine.Slice(entriesOffset + index * FptEntryBytes, FptEntryBytes);
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            // Unallocated slots (e.g. ME 9 NV templates) may still specify a nominal size.
            if (IsUnallocatedPartition(entry))
            {
                continue;
            }
            string? name = ReadAsciiName(entry[..4]);
            if (name is null || start < entriesEnd || size == 0 ||
                (ulong)start + size > (ulong)engine.Length)
            {
                return null;
            }

            result.Add(new IntelEnginePartition(name, ReadAsciiName(entry.Slice(4, 4)), start, size));
        }
        partitions = result.AsReadOnly();
        return new IntelEnginePartitionTable(offset, header[8], header[9], header[10], count);
    }

    private static IReadOnlyList<IntelEngineModule> ReadMe9Modules(
        ReadOnlySpan<byte> engine,
        long regionOffset,
        IReadOnlyList<IntelEnginePartition> partitions,
        IReadOnlyList<IntelEngineManifest> manifests)
    {
        // Ambiguous FTPR instances cannot establish a unique module inventory.
        IntelEnginePartition[] bootPartitions = partitions.Where(item => item.Name == "FTPR").ToArray();
        if (bootPartitions.Length != 1)
        {
            return [];
        }
        IntelEnginePartition boot = bootPartitions[0];
        IntelEngineManifest? manifest = manifests.FirstOrDefault(item =>
            item.Offset == regionOffset + boot.Offset && item.Major == 9);
        if (manifest is null || boot.Size < Me9ModuleTableOffset)
        {
            return [];
        }

        ReadOnlySpan<byte> partition = engine.Slice((int)boot.Offset, (int)boot.Size);
        uint headerWords = BinaryPrimitives.ReadUInt32LittleEndian(partition[4..]);
        uint manifestWords = BinaryPrimitives.ReadUInt32LittleEndian(partition[0x18..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(partition[0x20..]);
        ulong manifestBytes = (ulong)manifestWords * sizeof(uint);
        if (headerWords != Me9ManifestHeaderBytes / sizeof(uint) ||
            manifestBytes > (ulong)partition.Length || manifestBytes < Me9ModuleTableOffset ||
            count == 0 || count > (manifestBytes - Me9ModuleTableOffset) / Me9ModuleHeaderBytes ||
            !partition.Slice(Me9ManifestHeaderBytes, 4).SequenceEqual("FTPR"u8))
        {
            return [];
        }

        var result = new List<IntelEngineModule>();
        for (int index = 0; index < count; index++)
        {
            int headerOffset = Me9ModuleTableOffset + index * Me9ModuleHeaderBytes;
            ReadOnlySpan<byte> header = partition.Slice(headerOffset, Me9ModuleHeaderBytes);
            if (!header.StartsWith("$MME"u8))
            {
                return [];
            }
            string? name = ReadAsciiName(header.Slice(4, 16));
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(header[0x38..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[0x40..]);
            uint compression = (BinaryPrimitives.ReadUInt32LittleEndian(header[0x50..]) >> 4) & 7;
            if (name is null || offset < manifestBytes || offset >= partition.Length || size == 0)
            {
                return [];
            }
            // Huffman modules share a lookup table; their compressed sizes do not
            // describe contiguous file ranges. Other supported modules do.
            if (compression == 1)
            {
                if (!partition[(int)offset..].StartsWith("LLUT"u8))
                {
                    return [];
                }
            }
            else if (compression is not (0 or 2) || (ulong)offset + size > (ulong)partition.Length)
            {
                return [];
            }
            result.Add(new IntelEngineModule(name, manifest.Version, boot.Offset + headerOffset,
                boot.Offset + offset, (long)size, (int)compression));
        }
        return result.AsReadOnly();
    }

    private static string? ReadAsciiName(ReadOnlySpan<byte> field)
    {
        int length = field.IndexOf((byte)0);
        if (length < 0)
        {
            length = field.Length;
        }
        if (length == 0 || field[length..].IndexOfAnyExcept((byte)0) >= 0)
        {
            return null;
        }
        foreach (byte value in field[..length])
        {
            if (value is < 0x20 or > 0x7E)
            {
                return null;
            }
        }
        return Encoding.ASCII.GetString(field[..length]);
    }

    private static bool IsErasedPlaceholder(ReadOnlySpan<byte> engine)
    {
        byte value = engine[0];
        if (value is not (0x00 or 0xFF))
        {
            return false;
        }
        for (int index = 1; index < engine.Length; index++)
        {
            if (engine[index] != value)
            {
                return false;
            }
        }
        return true;
    }

    private static void AddAsciiEvidence(
        ReadOnlySpan<byte> source,
        string marker,
        List<string> evidence)
    {
        byte[] bytes = System.Text.Encoding.ASCII.GetBytes(marker);
        if (source.IndexOf(bytes) >= 0)
        {
            evidence.Add(marker);
        }
    }
}
