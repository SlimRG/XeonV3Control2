using XeonV3Control.Core;

namespace XeonV3Control.App.Hardware;

/// <summary>
/// Boot diagnostics published by the TurboUnlock DXE driver in the XV3BootDiag
/// UEFI variable: the compact payload that the boot-time QR code encodes.
/// </summary>
internal sealed record BootDiagnostics(string Text)
{
    public const string VariableName = "XV3BootDiag";
    public const string VariableGuid = "{2F6A1D83-4C57-4E8B-A914-7E6235D8B190}";

    public static BootDiagnostics? Read()
    {
        byte[]? payload = FirmwareVariableReader.Read(VariableName, VariableGuid,
            IntelEngineBootDiagnostics.HeaderLength + IntelEngineBootDiagnostics.TextCapacity);
        return payload is not null && IntelEngineBootDiagnostics.TryParse(payload, out string text)
            ? new(text)
            : null;
    }
}
