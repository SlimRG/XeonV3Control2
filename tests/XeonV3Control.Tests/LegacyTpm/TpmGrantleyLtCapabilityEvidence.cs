namespace XeonV3Control.App.Hardware;

internal sealed record TpmGrantleyTxtCapabilitySnapshot(
    byte IioBus,
    byte UncoreBus,
    uint? VendorDevice,
    uint? Capid0,
    uint? Capid1,
    uint? Capid2,
    bool? TwoSocketSku,
    bool? FitBootEnabled,
    bool? VmxEnabled,
    bool? SmxEnabled,
    bool? LtProduction,
    bool? LtSxEnabled,
    bool? MemoryLtSupportDisabled,
    bool? IioLtDisabled,
    bool? IioLtSxDisabled,
    bool? LtFeatureLayersEnabled,
    bool? TxtEnableTripletConsistent,
    bool? NativeTxtCapabilityEnabled,
    bool? CapabilityLayersConsistent,
    string? Error);

internal sealed record TpmGrantleyLtCapabilityCorrelation(
    bool EvidenceAvailable,
    bool AllSocketsNativeTxtEnabled,
    bool AllSocketsLtFeatureLayersEnabled,
    bool AnySocketMemoryLtSupportDisabled,
    bool AnySocketIioLtDisabled,
    bool AnySocketIioLtSxDisabled,
    bool SocketAsymmetryObserved,
    bool CapabilityLayersConsistentOnAllSockets,
    bool SplitCapabilityStateObserved);

internal static class TpmGrantleyLtCapabilityEvidence
{
    internal static TpmGrantleyLtCapabilityCorrelation BuildCorrelation(
        IReadOnlyList<TpmGrantleyTxtCapabilitySnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);

        bool evidenceAvailable =
            snapshots.Count > 0 &&
            snapshots.All(snapshot =>
                snapshot.Error is null &&
                snapshot.Capid0.HasValue &&
                snapshot.Capid1.HasValue &&
                snapshot.Capid2.HasValue &&
                snapshot.NativeTxtCapabilityEnabled.HasValue &&
                snapshot.MemoryLtSupportDisabled.HasValue &&
                snapshot.IioLtDisabled.HasValue &&
                snapshot.IioLtSxDisabled.HasValue &&
                snapshot.LtFeatureLayersEnabled.HasValue &&
                snapshot.CapabilityLayersConsistent.HasValue);

        bool allSocketsNativeTxtEnabled =
            evidenceAvailable &&
            snapshots.All(snapshot => snapshot.NativeTxtCapabilityEnabled == true);
        bool allSocketsLtFeatureLayersEnabled =
            evidenceAvailable &&
            snapshots.All(snapshot => snapshot.LtFeatureLayersEnabled == true);
        bool anySocketMemoryLtSupportDisabled =
            evidenceAvailable &&
            snapshots.Any(snapshot => snapshot.MemoryLtSupportDisabled == true);
        bool anySocketIioLtDisabled =
            evidenceAvailable &&
            snapshots.Any(snapshot => snapshot.IioLtDisabled == true);
        bool anySocketIioLtSxDisabled =
            evidenceAvailable &&
            snapshots.Any(snapshot => snapshot.IioLtSxDisabled == true);
        bool socketAsymmetryObserved =
            evidenceAvailable &&
            snapshots
                .Select(snapshot => (
                    snapshot.MemoryLtSupportDisabled,
                    snapshot.IioLtDisabled,
                    snapshot.IioLtSxDisabled))
                .Distinct()
                .Count() > 1;
        bool capabilityLayersConsistentOnAllSockets =
            evidenceAvailable &&
            snapshots.All(snapshot => snapshot.CapabilityLayersConsistent == true);

        // Stage46 discriminator only: CAPID0 describes native TXT/FIT capability while
        // CAPID1/CAPID2 expose independent LT feature-disable layers. This does not
        // claim that these bits directly implement FED3/FED4 forwarding.
        bool splitCapabilityStateObserved =
            allSocketsNativeTxtEnabled && !allSocketsLtFeatureLayersEnabled;

        return new TpmGrantleyLtCapabilityCorrelation(
            evidenceAvailable,
            allSocketsNativeTxtEnabled,
            allSocketsLtFeatureLayersEnabled,
            anySocketMemoryLtSupportDisabled,
            anySocketIioLtDisabled,
            anySocketIioLtSxDisabled,
            socketAsymmetryObserved,
            capabilityLayersConsistentOnAllSockets,
            splitCapabilityStateObserved);
    }
}
