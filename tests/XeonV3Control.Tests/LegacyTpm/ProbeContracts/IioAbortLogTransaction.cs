using System.Runtime.ExceptionServices;

sealed class IioAbortLogWindow
{
    public required int NodeIndex { get; init; }
    public required uint Offset { get; init; }
    public required uint Mask { get; init; }
    public uint Original { get; set; }
    public uint Requested { get; set; }
    public bool WriteAttempted { get; set; }
    public uint? Observed { get; set; }
    public uint? Restored { get; set; }
    public bool RestoreVerified => Restored == Original;
    public bool GlobalMaskRetained { get; set; }
}

static class IioAbortLogTransaction
{
    internal const uint GlobalMask = 1u << 23;
    internal const uint AbortMask = 0x30;
    internal const uint TswLogMask = 1u << 13;

    internal static void Run(Func<int, uint, uint> read, Action<int, uint, uint> write,
        Action capture, List<IioAbortLogWindow> windows)
    {
        if (windows.Count != 0) throw new ArgumentException("Expected a fresh transaction.");
        // Mask global reporting on BOTH nodes before enabling any local reporting.
        foreach ((uint offset, uint mask) in new[] { (0x1C8u, GlobalMask), (0x304u, AbortMask), (0x670u, TswLogMask) })
            for (int node = 0; node < 2; node++)
            {
                uint original = read(node, offset);
                if (original == uint.MaxValue || offset != 0x1C8 && (original & mask) != 0)
                    throw new InvalidOperationException("Abort logging is unavailable or already enabled.");
                windows.Add(new() { NodeIndex = node, Offset = offset, Mask = mask, Original = original, Requested = original | mask });
            }

        Exception? operationError = null;
        List<Exception> restorationErrors = [];
        bool[] localRestored = [true, true];
        try
        {
            foreach (var window in windows)
            {
                if (read(window.NodeIndex, window.Offset) != window.Original)
                    throw new InvalidOperationException("Register changed before diagnostic write.");
                if (window.Offset != 0x1C8 && (read(window.NodeIndex, 0x1C8) & GlobalMask) == 0)
                    throw new InvalidOperationException("Global IIO core error reporting is not masked.");
                if (window.Requested != window.Original)
                {
                    window.WriteAttempted = true;
                    write(window.NodeIndex, window.Offset, window.Requested);
                }
                window.Observed = read(window.NodeIndex, window.Offset);
                if (window.Observed != window.Requested)
                    throw new InvalidOperationException("Abort logging control write was rejected or changed unrelated bits.");
            }
            capture();
        }
        catch (Exception error) { operationError = error; }
        finally
        {
            for (int index = windows.Count - 1; index >= 0; index--)
            {
                var window = windows[index];
                if (!window.WriteAttempted) continue;
                try
                {
                    if (window.Offset == 0x1C8 && !localRestored[window.NodeIndex])
                    {
                        window.GlobalMaskRetained = true;
                        throw new InvalidOperationException("Global error mask retained because local logging restoration failed.");
                    }
                    uint current = read(window.NodeIndex, window.Offset);
                    if (current == uint.MaxValue) throw new InvalidOperationException("Register unavailable during restoration.");
                    uint desired = (current & ~window.Mask) | (window.Original & window.Mask);
                    if (current != desired) write(window.NodeIndex, window.Offset, desired);
                    window.Restored = read(window.NodeIndex, window.Offset);
                    if (window.Restored == uint.MaxValue || (window.Restored & window.Mask) != (window.Original & window.Mask))
                        throw new InvalidOperationException("Owned logging bits could not be restored.");
                    if (window.Restored != window.Original)
                        throw new InvalidOperationException("Concurrent unrelated register change preserved during restoration.");
                }
                catch (Exception error)
                {
                    if (window.Offset != 0x1C8) localRestored[window.NodeIndex] = false;
                    restorationErrors.Add(error);
                }
            }
        }
        foreach (var window in windows.Where(w => !w.WriteAttempted)) window.Restored = read(window.NodeIndex, window.Offset);
        if (restorationErrors.Count != 0)
        {
            if (operationError is not null) restorationErrors.Insert(0, operationError);
            throw new AggregateException("Abort logging experiment or restoration failed.", restorationErrors);
        }
        if (operationError is not null) ExceptionDispatchInfo.Capture(operationError).Throw();
    }
}
