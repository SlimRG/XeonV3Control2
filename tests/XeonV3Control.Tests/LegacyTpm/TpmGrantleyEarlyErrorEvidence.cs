namespace XeonV3Control.App.Hardware;

internal sealed record TpmGrantleyEarlyErrorSnapshot(
    byte IioBus,
    byte UncoreBus,
    uint? UboxVendorDevice,
    uint? PcuVendorDevice,
    uint? IerrLogging,
    uint? McerrLogging,
    uint? PcuMcaErrorSourceLog,
    bool ReadsSucceeded,
    byte FirstIerrSourceId,
    bool FirstIerrSourceValid,
    byte SecondIerrSourceId,
    bool SecondIerrSourceValid,
    byte FirstMcerrSourceId,
    bool FirstMcerrSourceValid,
    byte SecondMcerrSourceId,
    bool SecondMcerrSourceValid,
    bool PcuIerrSourceLogged,
    bool PcuMcerrSourceLogged,
    bool PcuInternalIerrObserved,
    bool PcuInternalMcerrObserved,
    bool PcuInternalCaterrObserved,
    bool PcuInternalMsmiObserved,
    bool PcuErrorSourceObserved,
    string? Error);

internal sealed record TpmGrantleyEarlyErrorCorrelation(
    bool EvidenceAvailable,
    bool AllSnapshotsReadSucceeded,
    bool AnyIerrSourceValid,
    bool AnyMcerrSourceValid,
    bool AnyPcuUboxErrorSource,
    bool AnyPcuInternalErrorSource,
    bool PcuErrorSourceObserved,
    bool SpecificTxtAgentFaultProven,
    bool NegativeResultConclusive);

internal static class TpmGrantleyEarlyErrorEvidence
{
    internal const byte PcuMessageChannelSourceId = 0x44;

    internal static TpmGrantleyEarlyErrorSnapshot BuildSnapshot(
        byte iioBus,
        byte uncoreBus,
        uint? uboxVendorDevice,
        uint? pcuVendorDevice,
        uint? ierrLogging,
        uint? mcerrLogging,
        uint? pcuMcaErrorSourceLog,
        string? error = null)
    {
        bool readsSucceeded =
            error is null &&
            IsIntelDevice(uboxVendorDevice) &&
            IsIntelDevice(pcuVendorDevice) &&
            ierrLogging.HasValue &&
            mcerrLogging.HasValue &&
            pcuMcaErrorSourceLog.HasValue;

        uint ierr = ierrLogging.GetValueOrDefault();
        uint mcerr = mcerrLogging.GetValueOrDefault();
        uint source = pcuMcaErrorSourceLog.GetValueOrDefault();

        byte firstIerrSourceId = checked((byte)(ierr & 0xFFu));
        bool firstIerrSourceValid = readsSucceeded && (ierr & (1u << 8)) != 0;
        byte secondIerrSourceId = checked((byte)((ierr >> 16) & 0xFFu));
        bool secondIerrSourceValid = readsSucceeded && (ierr & (1u << 24)) != 0;
        byte firstMcerrSourceId = checked((byte)(mcerr & 0xFFu));
        bool firstMcerrSourceValid = readsSucceeded && (mcerr & (1u << 8)) != 0;
        byte secondMcerrSourceId = checked((byte)((mcerr >> 16) & 0xFFu));
        bool secondMcerrSourceValid = readsSucceeded && (mcerr & (1u << 24)) != 0;

        bool pcuIerrSourceLogged =
            (firstIerrSourceValid && firstIerrSourceId == PcuMessageChannelSourceId) ||
            (secondIerrSourceValid && secondIerrSourceId == PcuMessageChannelSourceId);
        bool pcuMcerrSourceLogged =
            (firstMcerrSourceValid && firstMcerrSourceId == PcuMessageChannelSourceId) ||
            (secondMcerrSourceValid && secondMcerrSourceId == PcuMessageChannelSourceId);

        bool pcuInternalMcerrObserved = readsSucceeded && (source & (1u << 26)) != 0;
        bool pcuInternalIerrObserved = readsSucceeded && (source & (1u << 27)) != 0;
        bool pcuInternalCaterrObserved = readsSucceeded && (source & (1u << 28)) != 0;
        bool pcuInternalMsmiObserved = readsSucceeded && (source & (1u << 20)) != 0;
        bool pcuErrorSourceObserved =
            pcuIerrSourceLogged ||
            pcuMcerrSourceLogged ||
            pcuInternalIerrObserved ||
            pcuInternalMcerrObserved ||
            pcuInternalCaterrObserved ||
            pcuInternalMsmiObserved;

        return new TpmGrantleyEarlyErrorSnapshot(
            iioBus,
            uncoreBus,
            uboxVendorDevice,
            pcuVendorDevice,
            ierrLogging,
            mcerrLogging,
            pcuMcaErrorSourceLog,
            readsSucceeded,
            firstIerrSourceId,
            firstIerrSourceValid,
            secondIerrSourceId,
            secondIerrSourceValid,
            firstMcerrSourceId,
            firstMcerrSourceValid,
            secondMcerrSourceId,
            secondMcerrSourceValid,
            pcuIerrSourceLogged,
            pcuMcerrSourceLogged,
            pcuInternalIerrObserved,
            pcuInternalMcerrObserved,
            pcuInternalCaterrObserved,
            pcuInternalMsmiObserved,
            pcuErrorSourceObserved,
            error);
    }

    internal static TpmGrantleyEarlyErrorCorrelation BuildCorrelation(
        IReadOnlyList<TpmGrantleyEarlyErrorSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);

        bool evidenceAvailable = snapshots.Count > 0;
        bool anyPcuUboxErrorSource = snapshots.Any(snapshot =>
            snapshot.PcuIerrSourceLogged || snapshot.PcuMcerrSourceLogged);
        bool anyPcuInternalErrorSource = snapshots.Any(snapshot =>
            snapshot.PcuInternalIerrObserved ||
            snapshot.PcuInternalMcerrObserved ||
            snapshot.PcuInternalCaterrObserved ||
            snapshot.PcuInternalMsmiObserved);

        return new TpmGrantleyEarlyErrorCorrelation(
            evidenceAvailable,
            evidenceAvailable && snapshots.All(snapshot => snapshot.ReadsSucceeded),
            snapshots.Any(snapshot => snapshot.FirstIerrSourceValid || snapshot.SecondIerrSourceValid),
            snapshots.Any(snapshot => snapshot.FirstMcerrSourceValid || snapshot.SecondMcerrSourceValid),
            anyPcuUboxErrorSource,
            anyPcuInternalErrorSource,
            snapshots.Any(snapshot => snapshot.PcuErrorSourceObserved),
            SpecificTxtAgentFaultProven: false,
            NegativeResultConclusive: false);
    }

    private static bool IsIntelDevice(uint? vendorDevice) =>
        vendorDevice.HasValue &&
        vendorDevice.Value != uint.MaxValue &&
        (vendorDevice.Value & 0xFFFFu) == 0x8086u;
}
