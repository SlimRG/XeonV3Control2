using System.Buffers.Binary;

namespace XeonV3Control.Core;

/// <summary>
/// The SPS branch of me_cleaner: keeps only the FTPR recovery partition (BUP),
/// erases every other partition and removes its FPT entry. This disables the
/// Engine; it is not an update and it is not a selective cleanup.
/// </summary>
public static class SpsMeCleaner
{
    private const int FptOffset = 0x10;
    private const int FptEntryBytes = 0x20;
    private const int FptEntriesOffset = 0x30;
    private const int ChecksumOffset = 0x1B;
    private const int FlagsOffset = 0x24;

    public static byte[] Disable(ReadOnlySpan<byte> engineRegion, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engineRegion, 0);
        if (report.Family != IntelEngineFirmwareFamily.ServerPlatformServices ||
            report.PartitionTable is not { Offset: FptOffset, HeaderLength: 0x30, DeclaredPartitionCount: 6 })
        {
            throw new InvalidDataException("Invalid SPS 3.x partition table.");
        }
        IntelEnginePartition[] partitions = report.Partitions.ToArray();
        IntelEnginePartition ftpr = partitions.SingleOrDefault(item => item.Name == "FTPR")
            ?? throw new InvalidDataException("The SPS FTPR partition is missing.");

        // Locate the raw FPT entry of FTPR before the table is rewritten.
        ReadOnlySpan<byte> ftprEntry = default;
        for (int index = 0; index < 6; index++)
        {
            ReadOnlySpan<byte> entry = engineRegion.Slice(FptEntriesOffset + index * FptEntryBytes, FptEntryBytes);
            if (entry[..4].SequenceEqual("FTPR"u8))
            {
                ftprEntry = entry.ToArray();
                break;
            }
        }
        if (ftprEntry.IsEmpty)
        {
            throw new InvalidDataException("The SPS FTPR entry is missing.");
        }

        byte[] output = engineRegion.ToArray();
        foreach (IntelEnginePartition partition in partitions)
        {
            token.ThrowIfCancellationRequested();
            if (partition.Name != "FTPR")
            {
                output.AsSpan(checked((int)partition.Offset), checked((int)partition.Size)).Fill(byte.MaxValue);
            }
        }

        Span<byte> table = output.AsSpan(FptEntriesOffset, 6 * FptEntryBytes);
        table.Fill(byte.MaxValue);
        ftprEntry.CopyTo(table);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(FptOffset + 4), 1);

        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(FlagsOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(FlagsOffset), flags & ~1u);

        output[ChecksumOffset] = 0;
        int sum = 0;
        foreach (byte value in output.AsSpan(0, FptEntriesOffset))
        {
            sum += value;
        }
        output[ChecksumOffset] = (byte)((0x100 - (sum & 0xFF)) & 0xFF);

        int manifestLength = checked((int)(BinaryPrimitives.ReadUInt32LittleEndian(
            output.AsSpan((int)ftpr.Offset + 0x18)) * 4L));
        SpsCleaner.VerifyManifest(output.AsSpan((int)ftpr.Offset, manifestLength));
        return output;
    }
}
