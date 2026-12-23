namespace XeonV3Control.Core;

/// <summary>Verified bytes for an ME region write and why it is or is not allowed.</summary>
public sealed record IntelEngineWritePlan(bool CanWrite, byte[] Target, IReadOnlyList<string> Issues);

/// <summary>
/// Prepares an Intel Engine region for writing: validates the current and target
/// regions and optionally applies the supported cleanup (me_cleaner for ME 9.x,
/// selective SPS cleanup). The actual SPI write stays in X99SpiFlasher, which
/// re-checks FRAP/PR rights.
/// </summary>
public static class IntelEngineWritePlanner
{
    /// <summary>The conservative default for SPS: the first candidate module only.</summary>
    public static IReadOnlySet<string> DefaultSpsRemoval { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "NM" };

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

    /// <summary>Prepares a cleaned copy of the current Engine region.</summary>
    public static IntelEngineWritePlan PlanCleaned(ReadOnlySpan<byte> current, CancellationToken token = default) =>
        PlanCleaned(current, null, token);

    /// <summary>
    /// Prepares a cleaned copy of the current Engine region. ME 9.x uses the
    /// me_cleaner-compatible cleanup; SPS 3.x removes only the requested candidate
    /// modules (NM by default). The manifest is never rewritten, so the RSA
    /// signature of the current region stays valid.
    /// </summary>
    public static IntelEngineWritePlan PlanCleaned(ReadOnlySpan<byte> current,
        IReadOnlySet<string>? remove, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        IntelEngineVerification currentCheck = IntelEngineRegionVerifier.Verify(current, token);
        byte[] cleaned;
        try
        {
            cleaned = currentCheck.Report.Family switch
            {
                IntelEngineFirmwareFamily.ManagementEngine => IntelEngineCleaner.Clean(current, token),
                IntelEngineFirmwareFamily.ServerPlatformServices =>
                    SpsCleaner.Clean(current, remove ?? DefaultSpsRemoval, token),
                _ => throw new InvalidDataException("The Engine family is not supported for cleanup.")
            };
        }
        catch (InvalidDataException error)
        {
            return new(false, [], [error.Message]);
        }
        catch (ArgumentException error)
        {
            return new(false, [], [error.Message]);
        }
        return Plan(current, cleaned, token);
    }
}
