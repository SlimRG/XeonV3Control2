using System.Runtime.ExceptionServices;

sealed class IrpPmonWindow
{
    public int Index { get; init; }
    public uint OriginalControl { get; init; }
    public ulong OriginalCounter { get; init; }
    public uint RequestedControl { get; init; }
    public uint? ObservedControl { get; set; }
    public bool WriteAttempted { get; set; }
    public bool RestoreAttempted { get; set; }
    public bool RestoreVerified { get; set; }
}

static class IrpPmonTransaction
{
    internal const uint Enable = 1u << 22;
    internal const uint UnsafeControlBits = 0x003B0000;
    internal const ulong CounterMask = (1UL << 48) - 1;

    internal static ulong ReadCounter(Func<bool, uint> read)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint high = read(true);
            uint low = read(false);
            uint highAfter = read(true);
            if ((high | highAfter) > ushort.MaxValue)
                throw new InvalidOperationException("IRP counter upper reserved bits are nonzero.");
            if (high == highAfter) return ((ulong)high << 32) | low;
        }
        throw new InvalidOperationException("IRP counter did not produce a stable bounded read.");
    }

    internal static bool Run(IReadOnlyList<IrpPmonWindow> windows, Func<int, uint> readControl,
        Action<int, uint> writeControl, Func<int, ulong> readCounter, Action<int, ulong> writeCounter,
        Action capture)
    {
        if (windows.Count is < 1 or > 8 || windows.Select(window => window.Index).Distinct().Count() != windows.Count ||
            windows.Any(window => window.WriteAttempted || window.RestoreAttempted ||
                window.RequestedControl is not (Enable or (Enable | 0xFu)) || window.OriginalCounter > CounterMask))
            throw new ArgumentException("Invalid fresh IRP counter windows.");
        if (windows.Any(window => (window.OriginalControl & (Enable | UnsafeControlBits)) != 0)) return false;
        foreach (IrpPmonWindow window in windows)
            if (readControl(window.Index) != window.OriginalControl || readCounter(window.Index) != window.OriginalCounter)
                throw new InvalidOperationException("IRP state changed before setup; no write permitted.");

        Exception? operationError = null;
        var restoreErrors = new List<Exception>();
        bool applied = true;
        try
        {
            foreach (IrpPmonWindow window in windows)
            {
                if (readControl(window.Index) != window.OriginalControl)
                    throw new InvalidOperationException("IRP control changed before its write.");
                window.WriteAttempted = true;
                writeControl(window.Index, window.RequestedControl);
                window.ObservedControl = readControl(window.Index);
                if (window.ObservedControl == window.OriginalControl) { applied = false; break; }
                if (window.ObservedControl != window.RequestedControl)
                    throw new InvalidOperationException("IRP setup readback differs from the requested event.");
            }
            if (applied) capture();
        }
        catch (Exception error) { operationError = error; }
        finally
        {
            foreach (IrpPmonWindow window in windows.Reverse())
            {
                if (!window.WriteAttempted) continue;
                window.RestoreAttempted = true;
                try
                {
                    uint current = readControl(window.Index);
                    if (current != window.OriginalControl && current != window.RequestedControl)
                        throw new InvalidOperationException("Another owner changed the IRP control; foreign state was preserved.");
                    if (current != window.OriginalControl) writeControl(window.Index, window.OriginalControl);
                    if (readControl(window.Index) != window.OriginalControl)
                        throw new InvalidOperationException("IRP counter could not be disabled for restoration.");
                    if (readCounter(window.Index) != window.OriginalCounter)
                        writeCounter(window.Index, window.OriginalCounter);
                    window.RestoreVerified = readControl(window.Index) == window.OriginalControl &&
                        readCounter(window.Index) == window.OriginalCounter;
                    if (!window.RestoreVerified) throw new InvalidOperationException("IRP restoration readback mismatch.");
                }
                catch (Exception error) { restoreErrors.Add(error); }
            }
        }
        if (restoreErrors.Count != 0)
        {
            if (operationError is not null) restoreErrors.Insert(0, operationError);
            throw new AggregateException("IRP experiment or restoration failed.", restoreErrors);
        }
        if (operationError is not null) ExceptionDispatchInfo.Capture(operationError).Throw();
        return applied;
    }
}
