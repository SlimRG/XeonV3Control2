namespace XeonV3Control.App.Hardware;

internal sealed record TpmNodeLocalSecurityApertureProbe(
    uint PackageId,
    ushort Group,
    byte ProcessorNumber,
    uint X2ApicId,
    uint CompletedReadMask,
    uint HpetCapabilitiesLow,
    uint RcbaControl232C,
    uint SpiBfpr,
    uint TxtSpadExist,
    uint TxtSpadHigh,
    uint TpmInterfaceId,
    uint TpmDidVid,
    bool AllReadsSucceeded,
    bool ControlPathResponding,
    bool TxtPublicResponding,
    bool TpmWindowResponding,
    bool TxtPublicAllOnes,
    bool TpmWindowAllOnes,
    bool SecurityRangesAllOnes,
    string? Error);

internal sealed record TpmNodeLocalSecurityCorrelation(
    bool EvidenceAvailable,
    bool AllPackagesComplete,
    bool AllPackagesControlPathResponding,
    bool AnyTxtPublicResponse,
    bool AnyTpmWindowResponse,
    bool AllPackagesTxtPublicAllOnes,
    bool AllPackagesTpmWindowAllOnes,
    bool AllPackagesSecurityRangesAllOnes,
    bool PackageAffinityChangesSecurityVisibility,
    bool ControlPathRespondsWhileSecurityRangesDoNot,
    bool SimplePackageLocalSecurityBypassRejected);

internal static class TpmNodeLocalSecurityEvidence
{
    internal static TpmNodeLocalSecurityCorrelation Build(
        IReadOnlyList<TpmNodeLocalSecurityApertureProbe> probes)
    {
        ArgumentNullException.ThrowIfNull(probes);

        bool evidenceAvailable = probes.Count > 0;
        bool allPackagesComplete = evidenceAvailable && probes.All(probe => probe.AllReadsSucceeded);
        bool allPackagesControlPathResponding =
            allPackagesComplete && probes.All(probe => probe.ControlPathResponding);
        bool anyTxtPublicResponse = probes.Any(probe => probe.AllReadsSucceeded && probe.TxtPublicResponding);
        bool anyTpmWindowResponse = probes.Any(probe => probe.AllReadsSucceeded && probe.TpmWindowResponding);
        bool allPackagesTxtPublicAllOnes =
            allPackagesComplete && probes.All(probe => probe.TxtPublicAllOnes);
        bool allPackagesTpmWindowAllOnes =
            allPackagesComplete && probes.All(probe => probe.TpmWindowAllOnes);
        bool allPackagesSecurityRangesAllOnes =
            allPackagesComplete && probes.All(probe => probe.SecurityRangesAllOnes);

        int distinctSecurityVisibilityStates = probes
            .Where(probe => probe.AllReadsSucceeded)
            .Select(probe => (probe.TxtPublicResponding, probe.TpmWindowResponding))
            .Distinct()
            .Count();
        bool packageAffinityChangesSecurityVisibility =
            allPackagesComplete && probes.Count >= 2 && distinctSecurityVisibilityStates > 1;

        bool controlPathRespondsWhileSecurityRangesDoNot =
            allPackagesControlPathResponding && allPackagesSecurityRangesAllOnes;
        bool simplePackageLocalSecurityBypassRejected =
            probes.Count >= 2 &&
            controlPathRespondsWhileSecurityRangesDoNot &&
            !packageAffinityChangesSecurityVisibility;

        return new TpmNodeLocalSecurityCorrelation(
            evidenceAvailable,
            allPackagesComplete,
            allPackagesControlPathResponding,
            anyTxtPublicResponse,
            anyTpmWindowResponse,
            allPackagesTxtPublicAllOnes,
            allPackagesTpmWindowAllOnes,
            allPackagesSecurityRangesAllOnes,
            packageAffinityChangesSecurityVisibility,
            controlPathRespondsWhileSecurityRangesDoNot,
            simplePackageLocalSecurityBypassRejected);
    }
}
