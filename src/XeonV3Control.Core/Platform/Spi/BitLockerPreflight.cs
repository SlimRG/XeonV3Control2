namespace XeonV3Control.Core;

/// <summary>Aggregate BitLocker protection state for fixed volumes.</summary>
public enum BitLockerProtectionStatus
{
    NotEncrypted,
    Encrypted,
    Unknown
}

/// <summary>
/// Pure evaluation of BitLocker protection states. WMI/OS access is intentionally
/// kept outside this class so the decision logic is testable without hardware.
/// </summary>
public static class BitLockerPreflight
{
    /// <summary>
    /// Evaluates a set of Win32_EncryptableVolume.ProtectionStatus values.
    /// 0 means unprotected, 1 means protected, 2 or any other value means unknown.
    /// </summary>
    public static BitLockerProtectionStatus Evaluate(
        IEnumerable<int> protectionStatuses, bool querySucceeded)
    {
        ArgumentNullException.ThrowIfNull(protectionStatuses);
        if (!querySucceeded)
        {
            return BitLockerProtectionStatus.Unknown;
        }

        var statuses = protectionStatuses.ToArray();
        if (statuses.Length == 0)
        {
            return BitLockerProtectionStatus.Unknown;
        }
        if (statuses.Any(status => status == 1))
        {
            return BitLockerProtectionStatus.Encrypted;
        }
        if (statuses.All(status => status == 0))
        {
            return BitLockerProtectionStatus.NotEncrypted;
        }
        return BitLockerProtectionStatus.Unknown;
    }
}
