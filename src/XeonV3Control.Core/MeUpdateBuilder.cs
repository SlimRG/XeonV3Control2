using System.Buffers.Binary;

namespace XeonV3Control.Core;

/// <summary>
/// Builds an ME 9.x Engine region from the current region and donor code partitions.
/// Only the code partitions are replaced: the configuration partitions (MFS, NV*,
/// GLUT, EFFS, FCRS and the rest) stay with the board, which is the standard Intel
/// update semantics.
/// </summary>
public static class MeUpdateBuilder
{
    private const int ManifestVersionOffset = 0x24;

    /// <summary>The partitions that carry executable ME code.</summary>
    public static IReadOnlyList<string> CodePartitions { get; } = Array.AsReadOnly(["FTPR", "NFTP", "MDMV"]);

    /// <summary>
    /// Returns the updated region, or throws when a donor image is missing, does not fit
    /// the current partition, fails its manifest signature or changes board configuration.
    /// </summary>
    public static byte[] Build(ReadOnlySpan<byte> current,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> code, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(code);
        token.ThrowIfCancellationRequested();
        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(current, 0);
        if (report.Family != IntelEngineFirmwareFamily.ManagementEngine || report.PartitionTable is null)
        {
            throw new InvalidDataException("The current region is not an ME image.");
        }

        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in CodePartitions)
        {
            if (!code.TryGetValue(name, out ReadOnlyMemory<byte> donor) || donor.IsEmpty)
            {
                throw new InvalidDataException($"The update has no {name} image.");
            }
            IntelEnginePartition partition = SinglePartition(report, name);
            if (donor.Length > partition.Size)
            {
                throw new InvalidDataException($"The {name} update image is larger than the partition.");
            }
            if (!IntelEngineRegionVerifier.VerifyManifestSignature(donor.Span, 0))
            {
                throw new InvalidDataException($"The {name} manifest signature is invalid.");
            }
            versions.Add(VersionOf(donor.Span));
        }
        if (versions.Count != 1)
        {
            throw new InvalidDataException("The update images have different versions.");
        }

        byte[] output = current.ToArray();
        foreach (string name in CodePartitions)
        {
            ReadOnlyMemory<byte> donor = code[name];
            IntelEnginePartition partition = SinglePartition(report, name);
            donor.Span.CopyTo(output.AsSpan(checked((int)partition.Offset)));
            output.AsSpan(checked((int)(partition.Offset + donor.Length)),
                checked((int)(partition.Size - donor.Length))).Fill(byte.MaxValue);
        }

        IntelEngineVerification verification = IntelEngineRegionVerifier.Verify(output, token);
        if (!verification.Valid)
        {
            throw new InvalidDataException(string.Join(Environment.NewLine, verification.Issues));
        }
        if (verification.Report.Version != versions.Single())
        {
            throw new InvalidDataException("The updated region reports an unexpected version.");
        }
        foreach (IntelEnginePartition partition in report.Partitions.Where(item =>
            !CodePartitions.Contains(item.Name, StringComparer.Ordinal)))
        {
            if (!current.Slice((int)partition.Offset, (int)partition.Size)
                .SequenceEqual(output.AsSpan((int)partition.Offset, (int)partition.Size)))
            {
                throw new InvalidDataException($"The update changed the {partition.Name} configuration partition.");
            }
        }
        return output;
    }

    private static string VersionOf(ReadOnlySpan<byte> manifest)
    {
        ushort major = BinaryPrimitives.ReadUInt16LittleEndian(manifest[(ManifestVersionOffset)..]);
        ushort minor = BinaryPrimitives.ReadUInt16LittleEndian(manifest[(ManifestVersionOffset + 2)..]);
        ushort hotfix = BinaryPrimitives.ReadUInt16LittleEndian(manifest[(ManifestVersionOffset + 4)..]);
        ushort build = BinaryPrimitives.ReadUInt16LittleEndian(manifest[(ManifestVersionOffset + 6)..]);
        return $"{major}.{minor}.{hotfix}.{build}";
    }

    private static IntelEnginePartition SinglePartition(IntelEngineFirmwareReport report, string name)
    {
        IntelEnginePartition[] matches = report.Partitions.Where(partition => partition.Name == name).ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidDataException($"Ambiguous ME {name} partition.");
    }
}
