namespace XeonV3Control.Core;

/// <summary>Read-only inventory of memory timing controls in a BIOS image.</summary>
public sealed record MemoryTimingReport(bool TimingOverridePresent,
    IReadOnlyList<MemoryTimingControl> Controls, IReadOnlyList<string> Findings);

/// <summary>
/// Locates the memory timing controls of an image. The firmware usually already
/// contains the "Memory Timings & Voltage Override" menu but hides it; this
/// analysis only reports what exists and never writes firmware bytes.
/// </summary>
public static class MemoryTimingAnalyzer
{
    private static readonly string[] Prompts =
    [
        "Memory Frequency", "Command Timing", "Memory Timings", "Timing Override",
        "CAS Latency", "Refresh Rate", "tCL", "tRFC", "tRAS", "tRP", "tRCD", "tWR", "tRRD",
        "tFAW", "tWTR", "tRTP", "tREFI", "DRAM Timing"
    ];

    public static MemoryTimingReport Analyze(ReadOnlySpan<byte> image, CancellationToken token = default)
    {
        IfrAuditReport audit = IfrAuditor.Audit(image, token);
        var controls = new List<MemoryTimingControl>();
        foreach (IfrQuestionAudit question in audit.Questions)
        {
            token.ThrowIfCancellationRequested();
            bool match = Prompts.Any(prompt =>
                question.Prompt.Contains(prompt, StringComparison.OrdinalIgnoreCase));
            if (!match) continue;
            bool timingOverride = question.Prompt.Contains("Timing", StringComparison.OrdinalIgnoreCase) &&
                question.Prompt.Contains("Override", StringComparison.OrdinalIgnoreCase);
            controls.Add(new(question.FormId, question.QuestionId, question.Prompt, question.StoreName,
                question.Offset, timingOverride, question.Suppressed, question.GrayedOut, question.Disabled,
                question.SuppressExpressionOffset, question.SuppressExpressionLength,
                question.SuppressIsSingleEqIdVal, question.FileGuid, question.FileOffset,
                question.SuppressQuestionId, question.Width));
        }

        var findings = new List<string>();
        bool present = controls.Any(control => control.TimingOverride);
        if (!present)
        {
            findings.Add("No memory timing override control is exposed by this firmware.");
            if (controls.Count != 0)
            {
                findings.Add("Individual memory timing controls are present without a timing override menu.");
            }
        }
        else if (controls.Where(control => control.TimingOverride).All(control => control.Hidden))
        {
            findings.Add("The memory timing override control exists but is hidden (suppress/grayout/disable).");
            if (controls.Where(control => control.TimingOverride).All(control => control.SuppressPatchable))
            {
                findings.Add("The SuppressIf condition is a single EqIdVal and can be neutralized in place.");
            }
        }
        foreach (var group in controls.Where(control => control.TimingOverride)
            .GroupBy(control => (control.FormId, control.QuestionId)))
        {
            if (group.Count() > 1)
            {
                findings.Add($"The timing override question 0x{group.Key.QuestionId:X} is duplicated in form 0x{group.Key.FormId:X}.");
            }
        }
        foreach (var group in controls.GroupBy(control => control.Offset)
            .Where(group => group.Select(control => control.Prompt).Distinct().Count() > 1))
        {
            findings.Add($"Several controls share the IntelSetup offset 0x{group.Key:X}: " +
                string.Join(", ", group.Select(control => control.Prompt).Distinct()));
        }
        return new(present, controls, findings);
    }
}

/// <summary>NUMA/COD/Snoop settings found in a firmware image.</summary>
public sealed record NumaTopologyReport(string Numa, string Cod, string EarlySnoop, string HomeSnoop,
    bool CanPatch, string Reason);

/// <summary>Read-only inventory of NUMA/COD/Snoop settings in a BIOS image.</summary>
public static class NumaTopologyAnalyzer
{
    public static NumaTopologyReport Analyze(ReadOnlySpan<byte> image, CancellationToken token = default)
    {
        BiosImage bios = BiosImageLoader.Analyze(image, cancellationToken: token);
        var questions = new Dictionary<string, HiiSetupQuestion>(StringComparer.Ordinal);
        foreach (HiiSetupQuestion question in AmiSetupPackageScanner.FindAll(image, bios, token))
        {
            token.ThrowIfCancellationRequested();
            if (!questions.ContainsKey(question.Prompt)) questions[question.Prompt] = question;
        }

        string ReadValue(string prompt, ReadOnlySpan<byte> source)
        {
            if (!questions.TryGetValue(prompt, out HiiSetupQuestion? question)) return "missing";
            try
            {
                IReadOnlyDictionary<string, byte[]> variables = AmiNvram.ReadVariables(source, bios);
                if (!variables.TryGetValue(question.StoreName, out byte[]? store) ||
                    question.Offset + question.Width > store.Length)
                {
                    return "n/a";
                }
                uint raw = 0;
                for (int index = 0; index < question.Width; ++index)
                    raw |= (uint)store[question.Offset + index] << (8 * index);
                return raw.ToString();
            }
            catch (Exception)
            {
                return "n/a";
            }
        }

        bool canPatch = questions.ContainsKey("COD Enable") && questions.ContainsKey("Early Snoop") &&
            questions["COD Enable"].Width == 1 && questions["Early Snoop"].Width == 1;
        string reason = canPatch ? "patchable" : "not patchable";
        byte[] copy = image.ToArray();
        return new(ReadValue("Numa", copy), ReadValue("COD Enable", copy), ReadValue("Early Snoop", copy),
            ReadValue("Home Dir Snoop with IVT- Style OSB Enable", copy), canPatch, reason);
    }
}

/// <summary>One memory-related HII question found in an image.</summary>
public sealed record MemoryTimingControl(ushort FormId, ushort QuestionId, string Prompt, string StoreName,
    ushort Offset, bool TimingOverride, bool Suppressed = false, bool GrayedOut = false, bool Disabled = false,
    int SuppressExpressionOffset = 0, int SuppressExpressionLength = 0,
    bool SuppressIsSingleEqIdVal = false, Guid FileGuid = default, int FileOffset = 0,
    ushort SuppressQuestionId = 0, int Width = 1, byte[]? Image = null)
{
    /// <summary>The firmware hides the control behind a suppress, gray-out or disable scope.</summary>
    public bool Hidden => Suppressed || GrayedOut || Disabled;

    /// <summary>The SuppressIf condition is one EqIdVal that still references a real question.</summary>
    public bool SuppressPatchable => Suppressed && SuppressExpressionLength == 6 &&
        SuppressIsSingleEqIdVal && SuppressQuestionId != 0xFFFF;

    /// <summary>Value read from the AMI NVAR store, or "n/a" when unavailable.</summary>
    public string ValueText
    {
        get
        {
            if (Image is null || Image.Length == 0) return "n/a";
            try
            {
                BiosImage bios = BiosImageLoader.Analyze(Image, cancellationToken: default);
                IReadOnlyDictionary<string, byte[]> variables = AmiNvram.ReadVariables(Image, bios);
                if (!variables.TryGetValue(StoreName, out byte[]? store) ||
                    Offset + Width > store.Length)
                {
                    return "n/a";
                }
                uint raw = 0;
                for (int index = 0; index < Width; ++index)
                    raw |= (uint)store[Offset + index] << (8 * index);
                return raw.ToString();
            }
            catch (Exception)
            {
                return "n/a";
            }
        }
    }
}
