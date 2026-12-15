internal static class IrpPmonRegisters
{
    // Grantley IIO_PERFMON.h: HSX offsets differ from IVT for counters 1-3.
    // Intel 331051-002 table 2-144 retains the IVT counter offsets.
    internal static ReadOnlySpan<uint> Controls => [0xD8, 0xDC, 0xE0, 0xE4];
    internal static ReadOnlySpan<uint> Counters => [0xA0, 0xA8, 0xB0, 0xB8];

    internal static bool IsControl(uint offset) => Controls.Contains(offset);

    internal static bool TryGetCounterControl(uint offset, out uint control)
    {
        for (int index = 0; index < Counters.Length; index++)
        {
            if (offset == Counters[index] || offset == Counters[index] + sizeof(uint))
            {
                control = Controls[index];
                return true;
            }
        }
        control = 0;
        return false;
    }

    internal static bool IsHighCounter(uint offset) => offset is 0xA4 or 0xAC or 0xB4 or 0xBC;

    internal static bool IsReadable(uint offset) => offset is 0 or 0xF4 or 0xF8 ||
        IsControl(offset) || TryGetCounterControl(offset, out _);
}
