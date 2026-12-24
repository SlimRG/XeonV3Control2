using System.Management;
using XeonV3Control.Core;

namespace XeonV3Control.App.Hardware;

/// <summary>
/// Reads the aggregate BitLocker protection state for fixed volumes. The app runs
/// elevated, so WMI access is normally available; any failure is reported as Unknown.
/// </summary>
internal static class BitLockerReader
{
    public static BitLockerProtectionStatus Check()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\CIMV2\Security\MicrosoftVolumeEncryption",
                "SELECT ProtectionStatus FROM Win32_EncryptableVolume");
            using ManagementObjectCollection results = searcher.Get();
            var statuses = new List<int>();
            foreach (ManagementObject volume in results)
            {
                using (volume)
                {
                    object? value = volume["ProtectionStatus"];
                    statuses.Add(value is null ? 2 : Convert.ToInt32(value));
                }
            }
            return BitLockerPreflight.Evaluate(statuses, querySucceeded: true);
        }
        catch (Exception error) when (error is ManagementException or
            InvalidOperationException or UnauthorizedAccessException or
            System.Runtime.InteropServices.COMException)
        {
            AppLog.Error(error);
            return BitLockerProtectionStatus.Unknown;
        }
    }
}
