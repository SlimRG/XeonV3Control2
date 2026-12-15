namespace XeonV3Control.App.Hardware;

internal sealed record TpmPchCpuSoftResetStrapProbe(
    uint? SoftResetDataLock,
    uint? SoftResetDataControl,
    uint? SoftResetData,
    bool ReadComplete,
    bool SetStrapLocked,
    bool SoftResetDataSelected,
    ushort SetStrapData,
    bool DefaultProcessorConfigurationSelected,
    bool SoftwareOverrideActive,
    IReadOnlyList<string> Errors);

internal static class TpmPchCpuSoftResetStrapEvidence
{
    private const uint RegisterAllOnes = uint.MaxValue;
    private const uint SetStrapLockBit = 1u << 0;
    private const uint SoftResetDataSelectBit = 1u << 0;
    private const uint SetStrapDataMask = 0x3FFFu;

    internal static TpmPchCpuSoftResetStrapProbe Build(
        uint? softResetDataLock,
        uint? softResetDataControl,
        uint? softResetData,
        IReadOnlyList<string>? errors = null)
    {
        IReadOnlyList<string> effectiveErrors = errors ?? Array.Empty<string>();
        bool readComplete =
            effectiveErrors.Count == 0 &&
            IsReadable(softResetDataLock) &&
            IsReadable(softResetDataControl) &&
            IsReadable(softResetData);

        bool setStrapLocked = readComplete &&
            (softResetDataLock!.Value & SetStrapLockBit) != 0;
        bool softResetDataSelected = readComplete &&
            (softResetDataControl!.Value & SoftResetDataSelectBit) != 0;
        ushort setStrapData = readComplete
            ? (ushort)(softResetData!.Value & SetStrapDataMask)
            : (ushort)0;

        return new TpmPchCpuSoftResetStrapProbe(
            softResetDataLock,
            softResetDataControl,
            softResetData,
            readComplete,
            setStrapLocked,
            softResetDataSelected,
            setStrapData,
            readComplete && !softResetDataSelected,
            softResetDataSelected,
            effectiveErrors);
    }

    private static bool IsReadable(uint? value) =>
        value.HasValue && value.Value != RegisterAllOnes;
}
