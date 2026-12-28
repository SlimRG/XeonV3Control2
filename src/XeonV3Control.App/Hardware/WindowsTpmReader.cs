using System.Management;

namespace XeonV3Control.App.Hardware;

internal enum WindowsTpmState
{
    UnsupportedHost,
    Unavailable,
    NotFound,
    Disabled,
    NotReady,
    Ready
}

internal sealed record WindowsTpmReport(WindowsTpmState State, string? SpecificationVersion = null);

/// <summary>Read-only Windows TPM state for a supported X99 host. No TPM or BitLocker changes.</summary>
internal static class WindowsTpmReader
{
    public static WindowsTpmReport Check()
    {
        if (!X99HostProbe.IsX99Host())
        {
            return new(WindowsTpmState.UnsupportedHost);
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\CIMV2\Security\MicrosoftTpm",
                "SELECT IsEnabled_InitialValue, IsActivated_InitialValue, SpecVersion FROM Win32_Tpm");
            using ManagementObjectCollection results = searcher.Get();
            foreach (ManagementObject tpm in results)
            {
                using (tpm)
                {
                    bool enabled = Flag(tpm, "IsEnabled_InitialValue");
                    bool activated = Flag(tpm, "IsActivated_InitialValue");
                    bool ready = false;
                    ManagementBaseObject? output = tpm.InvokeMethod("IsReady", null, null);
                    try
                    {
                        ready = output is not null && Flag(output, "IsReady");
                    }
                    finally
                    {
                        output?.Dispose();
                    }
                    string? specification = tpm["SpecVersion"] as string;
                    WindowsTpmState state = !enabled || !activated ? WindowsTpmState.Disabled :
                        ready ? WindowsTpmState.Ready : WindowsTpmState.NotReady;
                    return new(state, specification);
                }
            }
            return new(WindowsTpmState.NotFound);
        }
        catch (Exception error) when (error is ManagementException or
            InvalidOperationException or UnauthorizedAccessException or NotSupportedException or
            InvalidCastException or System.Runtime.InteropServices.COMException)
        {
            AppLog.Error(error);
            return new(WindowsTpmState.Unavailable);
        }
    }

    private static bool Flag(ManagementBaseObject value, string name) =>
        value[name] is bool flag ? flag :
        value[name] is string text && bool.TryParse(text, out bool parsed) && parsed;
}
