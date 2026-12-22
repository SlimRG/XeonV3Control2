namespace XeonV3Control.Core;

/// <summary>Verified bytes for an ME region write and why it is or is not allowed.</summary>
public sealed record IntelEngineWritePlan(bool CanWrite, byte[] Target, IReadOnlyList<string> Issues);

/// <summary>
/// Prepares an Intel Engine region for writing: validates the current and target
/// regions and optionally applies the me_cleaner-compatible cleanup. The actual
/// SPI write stays in X99SpiFlasher, which re-checks FRAP/PR rights.
/// </summary>
public static class IntelEngineWritePlanner
{
    public static IntelEngineWritePlan Plan(ReadOnlySpan<byte> current, ReadOnlySpan<byte> target,
        CancellationToken token = default)
    {
        var issues = new List<string>();
        IntelEngineVerification currentCheck = IntelEngineRegionVerifier.Verify(current, token);
        IntelEngineVerification targetCheck = IntelEngineRegionVerifier.Verify(target, token);
        issues.AddRange(currentCheck.Issues.Select(issue => "current: " + issue));
        issues.AddRange(targetCheck.Issues.Select(issue => "target: " + issue));
        if (current.Length != target.Length)
            issues.Add("The target region must keep the descriptor region size.");
        if (currentCheck.Report.Family != targetCheck.Report.Family)
            issues.Add("The target must keep the Engine family (ME or SPS).");
        return new(issues.Count == 0, target.ToArray(), issues);
    }

    /// <summary>Prepares a cleaned copy of the current ME region (me_cleaner logic).</summary>
    public static IntelEngineWritePlan PlanCleaned(ReadOnlySpan<byte> current, CancellationToken token = default)
    {
        byte[] cleaned;
        try
        {
            cleaned = IntelEngineCleaner.Clean(current, token);
        }
        catch (InvalidDataException error)
        {
            return new(false, [], [error.Message]);
        }
        return Plan(current, cleaned, token);
    }
}
