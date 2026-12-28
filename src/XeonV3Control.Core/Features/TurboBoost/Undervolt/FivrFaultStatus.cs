namespace XeonV3Control.Core;

/// <summary>Conservative interpretation of the experimental IA mailbox 0x14 readback.</summary>
public readonly record struct FivrFaultStatus(string Status, string? Detail, bool? FaultsEnabled, bool? EfficiencyEnabled)
{
    public static string? WriteError(ulong response) =>
        (response >> 63) != 0 ? "0x15 timeout" :
        (response >> 32) != 0 ? $"0x15 completion 0x{response >> 32:X2}" : null;

    public static FivrFaultStatus Decode(ulong response)
    {
        if ((response >> 63) != 0) return new("Unknown", "0x14 timeout", null, null);
        if ((response >> 32) != 0) return new("Unsupported", $"0x14 completion 0x{response >> 32:X2}", null, null);
        if (response == 0) return new("Unknown", "0x14 returned 0", null, null);
        if (response > 3) return new("Unknown", "Unexpected 0x14 bits", null, null);
        bool enabled = (response & 1) != 0;
        return new(enabled ? "Enabled" : "Disabled", null, enabled, (response & 2) != 0);
    }
}
