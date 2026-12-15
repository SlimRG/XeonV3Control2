sealed class TswLtFixWindow : RegisterBitWindow;

static class TswLtFixTransaction
{
    internal const uint Bit = 1u << 5;
    internal const uint AbortHintBit = 1u << 12;
    internal const uint ErrorLogBit = 1u << 13;

    internal static void ValidateBit(uint bit)
    {
        if (bit is not (Bit or AbortHintBit or ErrorLogBit))
            throw new ArgumentOutOfRangeException(nameof(bit), "Only the LT PCIe fix, master-abort hint, or error-log bit is supported.");
    }

    internal static void ValidateErrorLogState(uint identity, uint control, uint severity)
    {
        // Keep C4/C5 reporting masked and both abort severities recoverable.
        // The probe never changes these RAS controls or clears sticky evidence.
        if (identity != 0x2F2A8086u || control == uint.MaxValue ||
            (control & 0x30u) != 0 || (severity & 0xF00u) != 0x500u)
            throw new InvalidOperationException("LT error logging requires verified IIO RAS with C4/C5 reporting disabled and recoverable severities.");
    }

    // Validate all originals before the first write, and restore every attempted
    // register even when a later write or capture fails. Restoration owns only the selected bit.
    internal static bool Run(IReadOnlyList<uint> originals, Func<int, uint> read,
        Action<int, uint> write, Action capture, List<TswLtFixWindow> windows, uint bit = Bit)
    {
        ValidateBit(bit);
        return RegisterBitTransaction.Run(originals, read, write, capture, windows, bit);
    }
}
