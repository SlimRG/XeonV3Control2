using System.Buffers.Binary;
using System.Text;

namespace XeonV3Control.Core;

/// <summary>A SMBIOS type 16 physical memory array.</summary>
public sealed record SmbiosMemoryArray(int Handle, byte ErrorCorrection, long MaximumCapacityMb,
    int DeviceCount);

/// <summary>A SMBIOS type 17 memory device.</summary>
public sealed record SmbiosMemoryDevice(int ArrayHandle, string Locator, string BankLocator, int SizeMb,
    int SpeedMt, int ConfiguredSpeedMt, string Manufacturer, string PartNumber, int DataWidth, int TotalWidth,
    byte MemoryType = 0)
{
    /// <summary>ECC needs extra data bits (for example 72 total bits over 64 data bits).</summary>
    public bool EccCapable => DataWidth != 0 && TotalWidth > DataWidth;

    /// <summary>The speed the memory is actually running at, when the firmware reports it.</summary>
    public int EffectiveSpeedMt => ConfiguredSpeedMt != 0 ? ConfiguredSpeedMt : SpeedMt;
}

/// <summary>Memory arrays and devices read from a SMBIOS table.</summary>
public sealed record SmbiosMemoryReport(IReadOnlyList<SmbiosMemoryArray> Arrays,
    IReadOnlyList<SmbiosMemoryDevice> Devices)
{
    public long TotalSizeMb => Devices.Sum(device => (long)device.SizeMb);

    /// <summary>0 when no array reports an error-correction mode.</summary>
    public byte ErrorCorrection => Arrays.Count == 0 ? (byte)0 : Arrays[0].ErrorCorrection;
}

/// <summary>
/// Minimal SMBIOS parser for the memory information: type 16 arrays and type 17
/// devices. It walks the structures by their declared length and string area, so
/// unknown types are skipped safely.
/// </summary>
public static class SmbiosMemory
{
    private const byte EndOfTable = 0x7F;
    private const byte PhysicalMemoryArray = 16;
    private const byte MemoryDevice = 17;

    public static SmbiosMemoryReport Parse(ReadOnlySpan<byte> table, CancellationToken token = default)
    {
        var arrays = new List<SmbiosMemoryArray>();
        var devices = new List<SmbiosMemoryDevice>();
        for (int offset = 0; offset + 4 <= table.Length;)
        {
            token.ThrowIfCancellationRequested();
            byte type = table[offset];
            int length = table[offset + 1];
            if (length < 4 || offset + length > table.Length) break;
            int handle = BinaryPrimitives.ReadUInt16LittleEndian(table[(offset + 2)..]);
            ReadOnlySpan<byte> structure = table.Slice(offset, length);
            int stringsStart = offset + length;
            int next = stringsStart;
            if (type == EndOfTable)
            {
                next = table.Length;
            }
            else
            {
                while (next + 1 < table.Length && !(table[next] == 0 && table[next + 1] == 0)) ++next;
                next = Math.Min(next + 2, table.Length);
            }
            string[] strings = type == EndOfTable
                ? []
                : ReadStrings(table.Slice(stringsStart, next - stringsStart));

            if (type == PhysicalMemoryArray && length >= 0x0F)
            {
                long capacityKb = BinaryPrimitives.ReadUInt32LittleEndian(structure[0x07..]);
                long capacityMb = capacityKb == 0x80000000
                    ? checked((long)(BinaryPrimitives.ReadUInt64LittleEndian(structure[0x0F..]) / (1024 * 1024)))
                    : capacityKb / 1024;
                arrays.Add(new(handle, structure[0x06], capacityMb, BinaryPrimitives.ReadUInt16LittleEndian(structure[0x0D..])));
            }
            else if (type == MemoryDevice && length >= 0x15)
            {
                int size = BinaryPrimitives.ReadUInt16LittleEndian(structure[0x0C..]);
                int sizeMb = size switch
                {
                    0 or 0xFFFF => 0,
                    0x7FFF => length >= 0x20 ? checked((int)BinaryPrimitives.ReadUInt32LittleEndian(structure[0x1C..])) : 0,
                    _ => (size & 0x8000) != 0 ? (size & 0x7FFF) / 1024 : size
                };
                devices.Add(new(
                    BinaryPrimitives.ReadUInt16LittleEndian(structure[0x04..]),
                    At(strings, structure[0x10]),
                    At(strings, structure[0x11]),
                    sizeMb,
                    BinaryPrimitives.ReadUInt16LittleEndian(structure[0x15..]),
                    length >= 0x22 ? BinaryPrimitives.ReadUInt16LittleEndian(structure[0x20..]) : 0,
                    At(strings, structure[0x17]),
                    At(strings, structure[0x1A]),
                    BinaryPrimitives.ReadUInt16LittleEndian(structure[0x0A..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(structure[0x08..]),
                    structure[0x12]));
            }

            if (type == EndOfTable) break;
            if (next <= offset) break;
            offset = next;
        }
        return new(arrays, devices);
    }

    private static string[] ReadStrings(ReadOnlySpan<byte> area)
    {
        var result = new List<string>();
        int start = 0;
        for (int index = 0; index < area.Length; ++index)
        {
            if (area[index] != 0) continue;
            if (index > start) result.Add(Encoding.ASCII.GetString(area[start..index]).Trim());
            start = index + 1;
        }
        return result.ToArray();
    }

    private static string At(string[] strings, int index) =>
        index >= 1 && index <= strings.Length ? strings[index - 1] : string.Empty;
}
