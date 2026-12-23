namespace XeonV3Control.Core;

/// <summary>How safe it is to remove an SPS module (preliminary, conservative).</summary>
public enum SpsModuleClass
{
    /// <summary>Needed to boot or not understood yet: never removed.</summary>
    Essential,
    /// <summary>A candidate for staged removal with a hardware check.</summary>
    CandidateRemovable
}

/// <summary>
/// Preliminary SPS 3.x module classification from the dataset study
/// (170 images) and MEAnalyzer. Nothing here authorizes removal by itself.
/// </summary>
public static class SpsModuleClassifier
{
    private static readonly string[] Essential =
        ["BUP", "KERNEL", "POLICY", "HOSTCOMM", "ICCMOD", "BASEEXT", "ASA", "HOTHAM", "SC", "DENGATE"];
    private static readonly string[] Candidates = ["NM", "PTASCUPS", "MCTP"];

    public static SpsModuleClass Classify(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        // Unknown modules are treated as essential: the conservative default.
        return Candidates.Contains(name, StringComparer.Ordinal) ? SpsModuleClass.CandidateRemovable : SpsModuleClass.Essential;
    }

    public static IReadOnlyList<string> EssentialModules => Essential;
    public static IReadOnlyList<string> CandidateModules => Candidates;
}
