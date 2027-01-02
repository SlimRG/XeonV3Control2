using System.Text.RegularExpressions;

namespace XeonV3Control.Core;

public enum TurboDiagnosticStatus
{
    None,
    Ok,
    Error
}

public sealed record TurboDiagnosticLine(string Text, TurboDiagnosticStatus Status, string? ErrorCode = null);

/// <summary>Classifies TurboBoost boot diagnostics lines without interpreting arbitrary text as errors.</summary>
public static partial class TurboDiagnosticsFormatter
{
    private static readonly string[] FailureTokens =
    [
        "n/a", "Bug FIVR write failed", "UV verify failed", "UV override mode", "UV write failed",
        "UV read failed", "OC locked", "Turbo off", "ratio R/O", "mailbox busy", "mailbox err",
        "bad ratio", "AP failed", "verify fail", "rollback err", "rolled back", "skipped",
        "state unverified", "VCCIN unverified", "v4 - unlock not applied", "failed", "invalid",
        "unreadable", "locked", "unsupported", "microcode", "socket setup", "EndOfDxe not seen",
        "variable error", "event error", "CPU topology", "CPU data missing", "memory map",
        "CPU data range", "CPU count", "APIC mismatch", "MSR row conflict", "MSR table full",
        "NVS page allocation", "multiple CPU tables", "incomplete", "changed", "timeout"
    ];

    public static IReadOnlyList<TurboDiagnosticLine> Format(string? report)
    {
        if (string.IsNullOrWhiteSpace(report)) return [];
        if (TurboCompactDiagnostics.LooksCompact(report))
        {
            if (!TurboCompactDiagnostics.TryExpand(report, out string expanded))
                return [new(TurboCompactDiagnostics.InvalidLine, TurboDiagnosticStatus.Error, TurboCompactDiagnostics.InvalidCode)];
            report = expanded;
        }
        var lines = new List<TurboDiagnosticLine>();
        foreach (string raw in report.Replace("\r", string.Empty, StringComparison.Ordinal)
                     .Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            if (colon < 0 || line.StartsWith("TurboBoost Unlock", StringComparison.OrdinalIgnoreCase))
            {
                lines.Add(new(line, TurboDiagnosticStatus.None));
                continue;
            }
            string label = line[..colon].Trim();
            string payload = line[(colon + 1)..].Trim();
            if (IsDetailLabel(label))
            {
                lines.Add(new(line, TurboDiagnosticStatus.None));
                continue;
            }
            switch (label)
            {
                case "Check CPU":
                case "Check microcode":
                    lines.Add(Classify(line, payload, payload.Contains("n/a", StringComparison.OrdinalIgnoreCase)));
                    break;
                case "Check OC Lock":
                    bool clear = payload.Split('/', StringSplitOptions.RemoveEmptyEntries)
                        .All(value => value.Trim().Equals("clear", StringComparison.OrdinalIgnoreCase));
                    lines.Add(Classify(line, payload, !clear));
                    break;
                case "Check MAX_RATIO":
                    bool ratios = payload.Split('/', StringSplitOptions.RemoveEmptyEntries)
                        .All(value => RatioRegex().IsMatch(value.Trim()));
                    lines.Add(Classify(line, payload, !ratios));
                    break;
                case "Activate TurboBoost":
                    lines.Add(Classify(line, payload, HasFailure(payload, out _)));
                    break;
                case "S3":
                    lines.Add(payload.Equals("configured", StringComparison.OrdinalIgnoreCase)
                        ? new(line, TurboDiagnosticStatus.Ok)
                        : new(line, TurboDiagnosticStatus.Error, payload));
                    break;
                case "Undervolt":
                case "Bug FIVR":
                case "Ring":
                    lines.Add(Classify(line, payload, HasFailure(payload, out _)));
                    break;
                case "Settings":
                    bool badSettings = HasFailure(payload, out _);
                    lines.Add(Classify(line, payload, badSettings));
                    break;
                default:
                    lines.Add(line.StartsWith("CPU", StringComparison.OrdinalIgnoreCase) && HasFailure(payload, out _)
                        ? new(line, TurboDiagnosticStatus.Error, FindCode(payload))
                        : new(line, TurboDiagnosticStatus.None));
                    break;
            }
        }
        return lines;
    }

    public static string FormatText(string? report) => string.Join(Environment.NewLine, Format(report).Select(line =>
        line.Status == TurboDiagnosticStatus.None ? line.Text :
        line.Status == TurboDiagnosticStatus.Ok ? line.Text + " [OK]" :
        $"{line.Text} [ERROR {(string.IsNullOrWhiteSpace(line.ErrorCode) ? "error" : line.ErrorCode)}]"));

    private static bool IsDetailLabel(string label)
    {
        if (label is "Setup" or "Setup limits" or "Setup policy" or "S3 diag") return true;
        if (!label.StartsWith("CPU", StringComparison.Ordinal)) return false;
        return label.EndsWith(" checks", StringComparison.Ordinal) ||
            label.EndsWith(" stages", StringComparison.Ordinal) ||
            label.EndsWith(" offsets", StringComparison.Ordinal) ||
            label.EndsWith(" UV", StringComparison.Ordinal) ||
            label.EndsWith(" FIVR", StringComparison.Ordinal) ||
            label.EndsWith(" power", StringComparison.Ordinal) ||
            label.EndsWith(" power change", StringComparison.Ordinal) ||
            label.EndsWith(" ring", StringComparison.Ordinal) ||
            label.EndsWith(" icc", StringComparison.Ordinal) ||
            label.EndsWith(" policy", StringComparison.Ordinal);
    }

    private static TurboDiagnosticLine Classify(string line, string payload, bool bad)
    {
        if (!bad) return new(line, TurboDiagnosticStatus.Ok);
        if (!HasFailure(payload, out string code) || string.IsNullOrWhiteSpace(code))
        {
            code = "error";
        }
        return new(line, TurboDiagnosticStatus.Error, code);
    }

    private static bool HasFailure(string payload, out string code)
    {
        code = FindCode(payload);
        if (!string.IsNullOrEmpty(code)) return true;
        foreach (string token in FailureTokens)
        {
            if (payload.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                code = token;
                return true;
            }
        }
        code = string.Empty;
        return false;
    }

    private static string FindCode(string payload)
    {
        Match arrow = ArrowRegex().Match(payload);
        if (arrow.Success) return arrow.Groups[1].Value;
        Match oc = OcCodeRegex().Match(payload);
        if (oc.Success) return oc.Groups[1].Value;
        Match step = StepCodeRegex().Match(payload);
        if (step.Success) return step.Groups[1].Value;
        return string.Empty;
    }

    [GeneratedRegex(@"(?:^|/)x\d+(?:/|$)")]
    private static partial Regex RatioRegex();

    [GeneratedRegex(@"->\s*(0x[0-9A-Fa-f]+)")]
    private static partial Regex ArrowRegex();

    [GeneratedRegex(@"\bOC\s+(0x[0-9A-Fa-f]+)")]
    private static partial Regex OcCodeRegex();

    [GeneratedRegex(@"\bstep\s+(0x[0-9A-Fa-f]+)")]
    private static partial Regex StepCodeRegex();
}
