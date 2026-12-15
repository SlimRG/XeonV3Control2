namespace XeonV3Control.App.Hardware;

internal sealed record TpmPcuMcaTxtAgentSnapshot(
    uint PackageId,
    ushort Group,
    byte ProcessorNumber,
    uint X2ApicId,
    uint CpuIdLeaf1Eax,
    bool CpuIdReadSucceeded,
    bool HaswellEpModel3F,
    ulong? Ia32McgCap,
    byte McaBankCount,
    bool Bank4Available,
    ulong? Ia32Mc4Status,
    bool ReadsSucceeded,
    bool Mc4Valid,
    ushort McaCode,
    byte PcuModelSpecificErrorCode,
    bool IntelTxtErrorClass,
    bool MoreThanOneTxtAgentErrorObserved,
    string? Error);

internal sealed record TpmPcuMcaTxtAgentCorrelation(
    bool EvidenceAvailable,
    bool AllPackagesReadSucceeded,
    bool AllPackagesHaswellEpModel3F,
    bool AllPackagesExposeBank4,
    bool AnyValidPcuMcaStatus,
    bool AnyIntelTxtErrorClass,
    bool MoreThanOneTxtAgentErrorObserved,
    bool NegativeResultConclusive);

internal static class TpmPcuMcaTxtAgentEvidence
{
    private const ushort IntelTxtInternalErrorMcaCode = 0x0406;
    private const byte MoreThanOneTxtAgentModelSpecificCode = 0x7D;
    private const ulong McStatusValidBit = 1UL << 63;

    internal static TpmPcuMcaTxtAgentSnapshot BuildSnapshot(
        uint packageId,
        ushort group,
        byte processorNumber,
        uint x2ApicId,
        uint cpuIdLeaf1Eax,
        bool cpuIdReadSucceeded,
        ulong? ia32McgCap,
        ulong? ia32Mc4Status,
        string? error = null)
    {
        bool haswellEpModel3F = cpuIdReadSucceeded && IsDisplayFamilyModel(cpuIdLeaf1Eax, 0x06, 0x3F);
        byte bankCount = ia32McgCap.HasValue
            ? checked((byte)(ia32McgCap.Value & 0xFFUL))
            : (byte)0;
        bool bank4Available = ia32McgCap.HasValue && bankCount > 4;
        bool readsSucceeded =
            error is null &&
            cpuIdReadSucceeded &&
            ia32McgCap.HasValue &&
            bank4Available &&
            ia32Mc4Status.HasValue;

        ulong mc4Status = ia32Mc4Status.GetValueOrDefault();
        bool mc4Valid = readsSucceeded && (mc4Status & McStatusValidBit) != 0;
        ushort mcaCode = readsSucceeded ? checked((ushort)(mc4Status & 0xFFFFUL)) : (ushort)0;
        byte modelSpecificCode = readsSucceeded ? checked((byte)((mc4Status >> 24) & 0xFFUL)) : (byte)0;
        bool intelTxtErrorClass = mc4Valid && mcaCode == IntelTxtInternalErrorMcaCode;
        bool moreThanOneTxtAgentErrorObserved =
            haswellEpModel3F &&
            intelTxtErrorClass &&
            modelSpecificCode == MoreThanOneTxtAgentModelSpecificCode;

        return new TpmPcuMcaTxtAgentSnapshot(
            packageId,
            group,
            processorNumber,
            x2ApicId,
            cpuIdLeaf1Eax,
            cpuIdReadSucceeded,
            haswellEpModel3F,
            ia32McgCap,
            bankCount,
            bank4Available,
            ia32Mc4Status,
            readsSucceeded,
            mc4Valid,
            mcaCode,
            modelSpecificCode,
            intelTxtErrorClass,
            moreThanOneTxtAgentErrorObserved,
            error);
    }

    internal static TpmPcuMcaTxtAgentCorrelation BuildCorrelation(
        IReadOnlyList<TpmPcuMcaTxtAgentSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);

        bool evidenceAvailable = snapshots.Count > 0;
        return new TpmPcuMcaTxtAgentCorrelation(
            evidenceAvailable,
            evidenceAvailable && snapshots.All(snapshot => snapshot.ReadsSucceeded),
            evidenceAvailable && snapshots.All(snapshot => snapshot.HaswellEpModel3F),
            evidenceAvailable && snapshots.All(snapshot => snapshot.Bank4Available),
            snapshots.Any(snapshot => snapshot.Mc4Valid),
            snapshots.Any(snapshot => snapshot.IntelTxtErrorClass),
            snapshots.Any(snapshot => snapshot.MoreThanOneTxtAgentErrorObserved),
            NegativeResultConclusive: false);
    }

    internal static bool IsDisplayFamilyModel(uint leaf1Eax, byte expectedFamily, byte expectedModel)
    {
        byte baseFamily = checked((byte)((leaf1Eax >> 8) & 0x0Fu));
        byte baseModel = checked((byte)((leaf1Eax >> 4) & 0x0Fu));
        byte extendedFamily = checked((byte)((leaf1Eax >> 20) & 0xFFu));
        byte extendedModel = checked((byte)((leaf1Eax >> 16) & 0x0Fu));

        uint displayFamily = baseFamily == 0x0F
            ? (uint)(baseFamily + extendedFamily)
            : baseFamily;
        uint displayModel = baseFamily is 0x06 or 0x0F
            ? (uint)((extendedModel << 4) | baseModel)
            : baseModel;

        return displayFamily == expectedFamily && displayModel == expectedModel;
    }
}
