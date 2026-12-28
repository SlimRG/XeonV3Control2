using System.Buffers.Binary;

namespace XeonV3Control.Core;

/// <summary>One physical memory or MMIO range from the Windows resource map.</summary>
public sealed record MemoryMapRange(ulong Start, ulong Length)
{
    public ulong EndExclusive => Start > ulong.MaxValue - Length ? ulong.MaxValue : Start + Length;
}

/// <summary>
/// Strictly bounds-checked reader for REG_RESOURCE_LIST values such as
/// HARDWARE\RESOURCEMAP\System Resources\Loader Reserved.
/// </summary>
public static class MemoryResourceMapParser
{
    private const byte CmResourceTypeMemory = 3;
    private const byte CmResourceTypeDeviceSpecific = 5;
    private const int SegmentHeaderBytes = 16;
    private const int DescriptorBytes = 20;

    public static bool TryParse(ReadOnlySpan<byte> data, out IReadOnlyList<MemoryMapRange> ranges)
    {
        ranges = [];
        if (data.Length < 4 || data.Length > 16 * 1024 * 1024) return false;
        uint segments = Read32(data, 0);
        if (segments == 0 || segments > 64) return false;
        int offset = 4;
        var result = new List<MemoryMapRange>();
        for (uint segment = 0; segment < segments; segment++)
        {
            if (offset > data.Length - SegmentHeaderBytes) return false;
            uint count = Read32(data, offset + 12);
            offset += SegmentHeaderBytes;
            if (count > (uint)((data.Length - offset) / DescriptorBytes)) return false;
            int deviceSpecificBytes = 0;
            for (uint index = 0; index < count; index++)
            {
                int descriptor = offset + checked((int)index * DescriptorBytes);
                byte type = data[descriptor];
                if (type == CmResourceTypeDeviceSpecific)
                {
                    uint extra = Read32(data, descriptor + 4);
                    if (extra > int.MaxValue - deviceSpecificBytes) return false;
                    deviceSpecificBytes += (int)extra;
                }
                else if (type == CmResourceTypeMemory)
                {
                    ulong start = BinaryPrimitives.ReadUInt64LittleEndian(data[(descriptor + 4)..]);
                    uint length = Read32(data, descriptor + 12);
                    if (length != 0 && start <= ulong.MaxValue - length)
                        result.Add(new(start, length));
                }
            }
            offset = checked(offset + (int)count * DescriptorBytes);
            if (deviceSpecificBytes > data.Length - offset) return false;
            offset += deviceSpecificBytes;
        }
        if (offset != data.Length) return false;
        ranges = result.Distinct().OrderBy(range => range.Start).ToArray();
        return true;
    }

    private static uint Read32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
}
