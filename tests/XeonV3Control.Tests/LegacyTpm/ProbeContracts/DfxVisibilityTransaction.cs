using System.Runtime.ExceptionServices;

sealed class DfxVisibilityWindow
{
    public byte IioBus { get; init; }
    public byte UncoreBus { get; init; }
    public uint? OriginalDevHide7 { get; set; }
    public uint? RequestedDevHide7 { get; set; }
    public uint? ObservedDevHide7 { get; set; }
    public bool ClearAttempted { get; set; }
    public bool VisibilityBitCleared { get; set; }
    public uint? DfxIdentity { get; set; }
    public uint? TswCtlN { get; set; }
    public uint? DfxLockControl { get; set; }
    public bool RestoreAttempted { get; set; }
    public uint? RestoredDevHide7 { get; set; }
    public bool RestoreVerified { get; set; }
    public uint? DfxIdentityAfterRestore { get; set; }
    public uint? LtControlAfter { get; set; }
    public string? TswCtlNHex => TswCtlN is uint value ? $"0x{value:X8}" : null;
    public string? DfxLockControlHex => DfxLockControl is uint value ? $"0x{value:X4}" : null;
    public bool? ResponseControlsLocked => DfxLockControl is uint value && value != ushort.MaxValue ? (value & 8) != 0 : null;
    public bool? DisableLtPcieFix => TswCtlN is uint value && value != uint.MaxValue ? (value & (1u << 5)) != 0 : null;
}

// The hardware adapter permits only this single visibility bit to change.
// Keep restoration separate from the capture so failed/partial I/O also restores it.
static class DfxVisibilityTransaction
{
    internal const uint DfxHiddenMask = 1u << 6;

    internal static void Run(uint expectedOriginal, Func<uint> read, Action<uint> write,
        Action capture, DfxVisibilityWindow report)
    {
        uint original = read();
        report.OriginalDevHide7 = original;
        if (original == uint.MaxValue || original != expectedOriginal)
            throw new InvalidOperationException("DEVHIDE7 is unavailable or changed before the visibility transaction.");
        if ((original & DfxHiddenMask) == 0)
        {
            capture();
            report.RestoredDevHide7 = read();
            report.RestoreVerified = report.RestoredDevHide7 == original;
            if (!report.RestoreVerified)
                throw new InvalidOperationException("DEVHIDE7 changed during the read-only DFX capture.");
            return;
        }

        uint requested = original & ~DfxHiddenMask;
        report.RequestedDevHide7 = requested;
        Exception? captureError = null;
        try
        {
            report.ClearAttempted = true;
            write(requested);
            uint observed = read();
            report.ObservedDevHide7 = observed;
            if (observed == requested)
            {
                report.VisibilityBitCleared = true;
                capture();
            }
            else if (observed != original)
                throw new InvalidOperationException("Unexpected DEVHIDE7 readback; DFX capture aborted.");
        }
        catch (Exception error)
        {
            captureError = error;
        }
        finally
        {
            try
            {
                report.RestoreAttempted = true;
                write(original);
                report.RestoredDevHide7 = read();
                report.RestoreVerified = report.RestoredDevHide7 == original;
                if (!report.RestoreVerified)
                    throw new InvalidOperationException("DEVHIDE7 restoration could not be verified; stop further hardware work.");
            }
            catch (Exception restoreError)
            {
                if (captureError is not null)
                    throw new AggregateException("DFX capture and DEVHIDE7 restoration failed.", captureError, restoreError);
                throw;
            }
        }
        if (captureError is not null) ExceptionDispatchInfo.Capture(captureError).Throw();
    }
}
