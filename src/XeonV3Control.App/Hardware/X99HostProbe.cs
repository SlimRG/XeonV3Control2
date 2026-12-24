using System.Runtime.Intrinsics.X86;
using Microsoft.Win32;
using XeonV3Control.Core;

namespace XeonV3Control.App.Hardware;

/// <summary>
/// Driver-free host gate: Xeon E5 v3/v4 CPU plus a Wellsburg/C610 LPC function
/// enumerated in the PCI registry. Unknown or failed probes fail closed.
/// </summary>
internal static class X99HostProbe
{
    private static readonly Lazy<bool> CurrentHost = new(Detect, LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool IsX99Host() => CurrentHost.Value;

    internal static bool IsSupportedHost(bool intelVendor, int family, int model,
        IEnumerable<string> pciHardwareIds)
    {
        if (!intelVendor || family != X99Platform.IntelCpuFamily ||
            !X99Platform.IsSupportedCpuModel(model))
        {
            return false;
        }
        string[] supportedSuffixes =
        [
            DeviceSuffix(X99Platform.WellsburgLpcDeviceId8D40),
            DeviceSuffix(X99Platform.WellsburgLpcDeviceId8D44),
            DeviceSuffix(X99Platform.WellsburgLpcDeviceId8D47)
        ];
        return pciHardwareIds.Any(id =>
            id.Contains("VEN_8086&", StringComparison.OrdinalIgnoreCase) &&
            supportedSuffixes.Any(device => id.Contains("DEV_" + device, StringComparison.OrdinalIgnoreCase)));
    }

    private static string DeviceSuffix(uint vendorDeviceId) =>
        ((vendorDeviceId >> 16) & 0xFFFF).ToString("X4");

    private static bool Detect()
    {
        try
        {
            if (!X86Base.IsSupported)
            {
                return false;
            }
            var vendor = X86Base.CpuId(X99Platform.CpuIdVendorLeaf, 0);
            var cpu = X86Base.CpuId(X99Platform.CpuIdVersionLeaf, 0);
            bool intel = vendor.Ebx == X99Platform.IntelVendorEbx &&
                         vendor.Edx == X99Platform.IntelVendorEdx &&
                         vendor.Ecx == X99Platform.IntelVendorEcx;
            int family = (cpu.Eax >> X99Platform.CpuBaseFamilyShift) & X99Platform.CpuNibbleMask;
            int model = ((cpu.Eax >> X99Platform.CpuBaseModelShift) & X99Platform.CpuNibbleMask) |
                        ((cpu.Eax >> X99Platform.CpuExtendedModelShift) & X99Platform.CpuExtendedModelMask);
            if (!intel || family != X99Platform.IntelCpuFamily ||
                !X99Platform.IsSupportedCpuModel(model))
            {
                return false;
            }

            using RegistryKey? pci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI");
            if (pci is null)
            {
                return false;
            }
            return IsSupportedHost(intel, family, model, pci.GetSubKeyNames());
        }
        catch (Exception error) when (error is PlatformNotSupportedException or
            System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            AppLog.Error(error);
            return false;
        }
    }
}
