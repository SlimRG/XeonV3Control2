namespace XeonV3Control.App.Hardware;

internal sealed record TpmTxtCapabilitySnapshot(
    uint PackageId,
    ushort Group,
    byte ProcessorNumber,
    uint X2ApicId,
    uint CpuIdLeaf1Ecx,
    bool CpuIdReadSucceeded,
    bool SmxSupported,
    ulong? Ia32FeatureControl,
    bool FeatureControlReadSucceeded,
    bool FeatureControlLocked,
    bool VmxInsideSmxEnabled,
    byte SenterLocalFunctionEnableMask,
    bool SenterGlobalEnable,
    bool TxtFeatureControlEnabled,
    string? Error)
{
    public bool? HypervisorPresent => CpuIdReadSucceeded
        ? (CpuIdLeaf1Ecx & (1u << 31)) != 0
        : null;

    // CPUID and MSRs observed under a hypervisor may be virtualized, including
    // in the root partition. Preserve the raw observation but do not classify
    // the firmware's native TXT configuration from it.
    public bool? NativeTxtFeatureControlEnabled =>
        HypervisorPresent == false && FeatureControlReadSucceeded
            ? TxtFeatureControlEnabled
            : null;
}
