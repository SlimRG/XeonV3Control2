using System.Runtime.ExceptionServices;

class RegisterBitWindow
{
    public int Index { get; init; }
    public uint Original { get; init; }
    public uint Requested { get; init; }
    public uint BitMask { get; init; }
    public uint? Observed { get; set; }
    public bool WriteAttempted { get; set; }
    public bool RestoreAttempted { get; set; }
    public uint? Restored { get; set; }
    public bool OwnedBitRestored { get; set; }
    public bool UnrelatedBitsChanged { get; set; }
    public bool RestoreVerified => Restored == Original;
    public string OriginalHex => $"0x{Original:X8}";
    public string RequestedHex => $"0x{Requested:X8}";
}

static class RegisterBitTransaction
{
    // Restore only the owned bit, preserving and reporting any concurrent change.
    internal static bool Run<TWindow>(IReadOnlyList<uint> originals, Func<int, uint> read,
        Action<int, uint> write, Action capture, List<TWindow> windows, uint bit)
        where TWindow : RegisterBitWindow, new()
    {
        if (bit == 0 || (bit & (bit - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(bit), "Expected exactly one owned register bit.");
        if (originals.Count is < 1 or > 2 || windows.Count != 0)
            throw new ArgumentException("Expected one or two fresh register windows.");
        for (int i = 0; i < originals.Count; i++)
        {
            if (originals[i] == uint.MaxValue || read(i) != originals[i])
                throw new InvalidOperationException("Register is unavailable or changed; no write permitted.");
            windows.Add(new() { Index = i, Original = originals[i], Requested = originals[i] ^ bit, BitMask = bit });
        }

        Exception? operationError = null;
        List<Exception> restoreErrors = [];
        bool applied = true;
        try
        {
            foreach (TWindow window in windows)
            {
                if (read(window.Index) != window.Original)
                    throw new InvalidOperationException("Register changed immediately before its write.");
                window.WriteAttempted = true;
                write(window.Index, window.Requested);
                window.Observed = read(window.Index);
                if (window.Observed == window.Original)
                {
                    applied = false;
                    break;
                }
                if (window.Observed != window.Requested)
                    throw new InvalidOperationException("Register readback differs from the single allowed bit.");
            }
            if (applied) capture();
        }
        catch (Exception error) { operationError = error; }
        finally
        {
            for (int i = windows.Count - 1; i >= 0; i--)
            {
                TWindow window = windows[i];
                if (!window.WriteAttempted) continue;
                window.RestoreAttempted = true;
                try
                {
                    uint current = read(window.Index);
                    if (current == uint.MaxValue)
                        throw new InvalidOperationException("Register became unavailable during restoration.");
                    window.UnrelatedBitsChanged = ((current ^ window.Original) & ~bit) != 0;
                    uint desired = (current & ~bit) | (window.Original & bit);
                    if (current != desired) write(window.Index, desired);
                    uint restored = read(window.Index);
                    window.Restored = restored;
                    window.OwnedBitRestored = restored != uint.MaxValue &&
                        ((restored ^ window.Original) & bit) == 0;
                    if (restored != desired)
                        throw new InvalidOperationException("Register restoration could not be verified.");
                    if (window.UnrelatedBitsChanged)
                        throw new InvalidOperationException("An unrelated register bit changed; it was preserved.");
                }
                catch (Exception error) { restoreErrors.Add(error); }
            }
        }
        if (restoreErrors.Count != 0)
        {
            if (operationError is not null) restoreErrors.Insert(0, operationError);
            throw new AggregateException("Register experiment or restoration failed.", restoreErrors);
        }
        if (operationError is not null) ExceptionDispatchInfo.Capture(operationError).Throw();
        return applied;
    }
}
