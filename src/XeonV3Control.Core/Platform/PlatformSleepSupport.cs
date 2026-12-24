using System.Buffers.Binary;

namespace XeonV3Control.Core;

public enum PlatformSleepSupport
{
    Unknown,
    Supported,
    NotSupported
}

/// <summary>
/// Image-level evidence about ACPI sleep support. Only strong, structural evidence
/// produces <see cref="PlatformSleepSupport.NotSupported"/>; a layout the tool does
/// not recognize stays <see cref="PlatformSleepSupport.Unknown"/>.
/// </summary>
public sealed record PlatformSleepReport(
    PlatformSleepSupport State,
    bool HasAcpiFadt,
    bool HasS3Method,
    bool HasPm1Control,
    bool HasAmiCpuS3Modules,
    IReadOnlyList<string> Evidence)
{
    public static PlatformSleepReport Unknown { get; } =
        new(PlatformSleepSupport.Unknown, false, false, false, false, []);
}

public static class PlatformSleepSupportInspector
{
    private const int AcpiHeaderBytes = 36;
    private const int FacpMinimumLength = 116;
    private const int FacpPm1aControlBlockOffset = 0x44;
    private const int FacpPm1ControlLengthOffset = 0x5D;
    private const int FacpFlagsOffset = 0x70;
    private const uint HardwareReducedAcpi = 1u << 20;
    private const int MaximumAcpiTableBytes = 1024 * 1024;

    public static PlatformSleepReport Inspect(ReadOnlySpan<byte> data, bool hasAmiCpuS3Modules)
    {
        bool fadt = false, hardwareReduced = false, pm1 = false, s3 = false;
        foreach (int offset in FindTables(data, "FACP"))
        {
            if (!TryReadAcpiTable(data, offset, out int length, out _) || length < FacpMinimumLength) continue;
            fadt = true;
            if ((BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + FacpFlagsOffset)..]) & HardwareReducedAcpi) != 0)
                hardwareReduced = true;
            if (data[offset + FacpPm1ControlLengthOffset] != 0 &&
                BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + FacpPm1aControlBlockOffset)..]) != 0)
                pm1 = true;
        }
        foreach (int offset in FindTables(data, "DSDT"))
        {
            if (!TryReadAcpiTable(data, offset, out int length, out _)) continue;
            if (HasS3Method(data.Slice(offset, length)))
            {
                s3 = true;
                break;
            }
        }

        var evidence = new List<string>();
        if (hasAmiCpuS3Modules) evidence.Add("AMI CPU S3 DXE modules");
        if (fadt) evidence.Add("FACP");
        if (pm1) evidence.Add("PM1 control");
        if (s3) evidence.Add("DSDT _S3_");
        if (hardwareReduced) evidence.Add("HW_REDUCED_ACPI");

        // Positive evidence wins: a board with the AMI S3 module set or an explicit
        // _S3_ sleep method really can sleep. HW_REDUCED_ACPI is the only strong
        // negative; everything else is "could not confirm".
        PlatformSleepSupport state = hasAmiCpuS3Modules || (s3 && pm1)
            ? PlatformSleepSupport.Supported
            : hardwareReduced
                ? PlatformSleepSupport.NotSupported
                : PlatformSleepSupport.Unknown;
        return new(state, fadt, s3, pm1, hasAmiCpuS3Modules, evidence);
    }

    private static List<int> FindTables(ReadOnlySpan<byte> data, string signature)
    {
        var offsets = new List<int>();
        Span<byte> needle = stackalloc byte[4];
        for (int i = 0; i < 4; ++i) needle[i] = (byte)signature[i];
        int search = 0;
        while (search <= data.Length - needle.Length)
        {
            int index = data[search..].IndexOf(needle);
            if (index < 0) break;
            int offset = search + index;
            offsets.Add(offset);
            search = offset + 1;
        }
        return offsets;
    }

    private static bool TryReadAcpiTable(ReadOnlySpan<byte> data, int offset, out int length, out byte revision)
    {
        length = 0;
        revision = 0;
        if (offset < 0 || offset > data.Length - AcpiHeaderBytes) return false;
        length = BinaryPrimitives.ReadInt32LittleEndian(data[(offset + 4)..]);
        revision = data[offset + 8];
        if (length < AcpiHeaderBytes || length > MaximumAcpiTableBytes || offset > data.Length - length) return false;
        byte sum = 0;
        ReadOnlySpan<byte> table = data.Slice(offset, length);
        for (int i = 0; i < table.Length; ++i) sum += table[i];
        return sum == 0;
    }

    // A Name(_S3_, Package(...)) with at least two integer elements. The check is
    // deliberately narrow: a bare "_S3_" string inside arbitrary bytes is rejected.
    private static bool HasS3Method(ReadOnlySpan<byte> table)
    {
        ReadOnlySpan<byte> name = [0x5F, 0x53, 0x33, 0x5F];
        int search = 1;
        while (search <= table.Length - name.Length)
        {
            int index = table[search..].IndexOf(name);
            if (index < 0) return false;
            int offset = search + index;
            if (table[offset - 1] == 0x08 && TryReadS3Package(table, offset + name.Length)) return true;
            search = offset + 1;
        }
        return false;
    }

    private static bool TryReadS3Package(ReadOnlySpan<byte> table, int offset)
    {
        if (offset >= table.Length || table[offset] != 0x12) return false; // PackageOp
        int position = offset + 1;
        if (position >= table.Length) return false;
        int extra = table[position] >> 6;
        int packageLength = table[position] & (extra == 0 ? 0x3F : 0x0F);
        for (int i = 0; i < extra; ++i)
        {
            if (position + 1 + i >= table.Length) return false;
            packageLength |= table[position + 1 + i] << (4 + 8 * i);
        }
        position += 1 + extra;
        if (position >= table.Length) return false;
        int elements = table[position++];
        if (elements < 2 || packageLength < position - offset || offset > table.Length - 1 - packageLength) return false;
        int end = offset + 1 + packageLength;
        for (int element = 0; element < elements; ++element)
        {
            if (position >= end || !TrySkipInteger(table, ref position)) return false;
        }
        return true;
    }

    private static bool TrySkipInteger(ReadOnlySpan<byte> table, ref int position)
    {
        byte opcode = table[position++];
        int bytes = opcode switch
        {
            0x00 or 0x01 or 0xFF => 0, // Zero, One, Ones
            0x0A => 1,
            0x0B => 2,
            0x0C => 4,
            0x0E => 8,
            _ => -1
        };
        if (bytes < 0 || position > table.Length - bytes) return false;
        position += bytes;
        return true;
    }
}
