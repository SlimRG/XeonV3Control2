using System.Buffers.Binary;

namespace XeonV3Control.Core;

/// <summary>
/// Builds a full SPS 3.x Engine region from the current region and Intel OPR/REC images.
/// Only the code partitions (OPR1 and FTPR) are replaced: MFS, MFSB, SCA and ASAP stay
/// with the board, which is the standard Intel update semantics.
/// </summary>
public static class SpsUpdateBuilder
{
    private const int ManifestOffset = 0x1C;
    private const int ManifestSizeOffset = 0x18;
    private const int ManifestVersionOffset = 0x24;
    private const int VersionBytes = 8;

    /// <summary>
    /// Returns the updated region, or throws when the supplied images do not fit the
    /// current partition layout or fail manifest, module or checksum verification.
    /// </summary>
    public static byte[] Build(ReadOnlySpan<byte> current, ReadOnlySpan<byte> opr, ReadOnlySpan<byte> rec,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(current, 0);
        if (report.Family != IntelEngineFirmwareFamily.ServerPlatformServices ||
            report.PartitionTable is not { Offset: 0x10, HeaderLength: 0x30, DeclaredPartitionCount: 6 })
        {
            throw new InvalidDataException("The current region is not SPS 3.x.");
        }

        IntelEnginePartition opr1 = SinglePartition(report, "OPR1");
        IntelEnginePartition ftpr = SinglePartition(report, "FTPR");
        if (opr.Length != opr1.Size || rec.Length != ftpr.Size)
        {
            throw new InvalidDataException("The OPR/REC images do not match the partition sizes.");
        }
        ValidateImage(opr, "OPR");
        ValidateImage(rec, "REC");
        if (!VersionOf(opr).SequenceEqual(VersionOf(rec)))
        {
            throw new InvalidDataException("The OPR and REC images have different versions.");
        }

        byte[] output = current.ToArray();
        opr.CopyTo(output.AsSpan(checked((int)opr1.Offset)));
        rec.CopyTo(output.AsSpan(checked((int)ftpr.Offset)));
        // SpsCleaner re-validates the OPR1 manifest, LLUT geometry and essential modules,
        // verifies that no preserved data changed and recomputes both FPT checksums.
        // With nothing selected it is a verified no-op on module data.
        return SpsCleaner.Clean(output, new HashSet<string>(StringComparer.Ordinal), token);
    }

    private static void ValidateImage(ReadOnlySpan<byte> image, string name)
    {
        if (!image[ManifestOffset..].StartsWith("$MN2"u8))
        {
            throw new InvalidDataException($"The SPS {name} image has no $MN2 manifest.");
        }
        int manifestLength = checked((int)(BinaryPrimitives.ReadUInt32LittleEndian(
            image[ManifestSizeOffset..]) * 4L));
        if (manifestLength <= ManifestOffset || manifestLength > image.Length)
        {
            throw new InvalidDataException($"The SPS {name} manifest size is invalid.");
        }
        SpsCleaner.VerifyManifest(image[..manifestLength]);
    }

    private static ReadOnlySpan<byte> VersionOf(ReadOnlySpan<byte> image) =>
        image.Slice(ManifestVersionOffset, VersionBytes);

    private static IntelEnginePartition SinglePartition(IntelEngineFirmwareReport report, string name)
    {
        IntelEnginePartition[] matches = report.Partitions.Where(partition => partition.Name == name).ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidDataException($"Ambiguous SPS {name} partition.");
    }
}
