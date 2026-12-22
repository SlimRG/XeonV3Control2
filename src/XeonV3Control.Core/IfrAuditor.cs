namespace XeonV3Control.Core;

/// <summary>One HII one-of question as seen in the image.</summary>
public sealed record IfrQuestionAudit(Guid FormSet, ushort FormId, ushort QuestionId, string Prompt,
    string StoreName, ushort Offset, int Width, int OptionCount);

/// <summary>Read-only inventory of the HII setup questions in an image.</summary>
public sealed record IfrAuditReport(int QuestionCount, int VarStoreCount,
    IReadOnlyList<IfrQuestionAudit> Questions, IReadOnlyList<string> Issues);

/// <summary>
/// Audits every HII formset in an image: questions with their formset, form, question id
/// and varstore, plus structural findings. Read-only: it never writes firmware bytes.
/// </summary>
public static class IfrAuditor
{
    public static IfrAuditReport Audit(ReadOnlySpan<byte> image, CancellationToken token = default)
    {
        BiosImage bios = BiosImageLoader.Analyze(image, cancellationToken: token);
        var issues = new List<string>();
        IReadOnlyList<HiiSetupQuestion> questions = AmiSetupPackageScanner.FindAll(image, bios, token, issues);
        foreach (var group in questions.GroupBy(item => (item.StoreGuid, item.Offset)))
        {
            string[] prompts = group.Select(item => item.Prompt).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (prompts.Length > 1)
                issues.Add($"offset 0x{group.Key.Offset:X} is shared by {string.Join(", ", prompts)}");
        }
        foreach (HiiSetupQuestion question in questions)
        {
            if (question.Offset + question.Width > question.StoreSize)
                issues.Add($"question {question.Prompt} lies outside {question.StoreName}");
            if (question.FormSetGuid == Guid.Empty)
                issues.Add($"question {question.Prompt} has no formset");
        }
        foreach (var group in questions.GroupBy(item => (item.FormSetGuid, item.QuestionId)))
            if (group.Key.QuestionId != 0 && group.Count() > 1)
                issues.Add($"question id 0x{group.Key.QuestionId:X} repeats in formset {group.Key.FormSetGuid}");
        return new IfrAuditReport(questions.Count,
            questions.Select(item => item.StoreGuid).Distinct().Count(),
            questions.Select(item => new IfrQuestionAudit(item.FormSetGuid, item.FormId, item.QuestionId,
                item.Prompt, item.StoreName, item.Offset, item.Width, item.Options.Count)).ToArray(),
            issues);
    }
}
