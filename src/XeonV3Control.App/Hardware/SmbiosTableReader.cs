using System.Runtime.InteropServices;

namespace XeonV3Control.App.Hardware;

/// <summary>
/// Reads the raw SMBIOS table through the Windows firmware table API.
/// The returned span starts at the first SMBIOS structure.
/// </summary>
internal static class SmbiosTableReader
{
    private const uint ProviderRsmb = 0x52534D42; // "RSMB"
    private const int HeaderLength = 8;

    public static byte[]? Read()
    {
        uint size = GetSystemFirmwareTable(ProviderRsmb, 0, null, 0);
        if (size <= HeaderLength) return null;
        byte[] buffer = new byte[size];
        uint written = GetSystemFirmwareTable(ProviderRsmb, 0, buffer, size);
        if (written <= HeaderLength) return null;
        int length = BitConverter.ToInt32(buffer, 4);
        int end = (int)Math.Min(written, (uint)(HeaderLength + Math.Max(0, length)));
        return buffer.AsSpan(HeaderLength, end - HeaderLength).ToArray();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint provider, uint table, byte[]? buffer, uint size);
}

internal sealed record NumaNode(int Node, ulong ProcessorMask, ulong? AvailableMemoryBytes = null)
{
    public int ProcessorCount => System.Numerics.BitOperations.PopCount(ProcessorMask);
}

/// <summary>NUMA nodes and their processor masks from the Windows kernel.</summary>
internal static class NumaTopologyReader
{
    public static IReadOnlyList<NumaNode> Read()
    {
        if (!GetNumaHighestNodeNumber(out uint highest)) return [];
        var nodes = new List<NumaNode>();
        for (uint node = 0; node <= highest; ++node)
        {
            if (GetNumaNodeProcessorMaskEx((ushort)node, out GroupAffinity affinity))
            {
                ulong? available = GetNumaAvailableMemoryNodeEx((ushort)node, out ulong bytes) ? bytes : null;
                nodes.Add(new((int)node, affinity.Mask, available));
            }
        }
        return nodes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GroupAffinity
    {
        public ulong Mask;
        public ushort Group;
        public ushort Reserved0, Reserved1, Reserved2;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNumaHighestNodeNumber(out uint node);

    [DllImport("kernel32.dll")]
    private static extern bool GetNumaNodeProcessorMaskEx(ushort node, out GroupAffinity mask);

    [DllImport("kernel32.dll")]
    private static extern bool GetNumaAvailableMemoryNodeEx(ushort node, out ulong availableBytes);
}
