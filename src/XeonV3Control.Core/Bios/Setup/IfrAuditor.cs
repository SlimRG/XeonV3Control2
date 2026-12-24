namespace XeonV3Control.Core;

/// <summary>One HII one-of question as seen in the image.</summary>
public sealed record IfrQuestionAudit(Guid FormSet, ushort FormId, ushort QuestionId, string Prompt,
    string StoreName, ushort Offset, int Width, int OptionCount, int PackageOffset = 0, int QuestionOffset = 0,
    bool Suppressed = false, bool GrayedOut = false, bool Disabled = false,
    int SuppressExpressionOffset = 0, int SuppressExpressionLength = 0,
    bool SuppressIsSingleEqIdVal = false, Guid FileGuid = default, int FileOffset = 0,
    ushort SuppressQuestionId = 0)
{
    /// <summary>Offset of the question opcode inside the HII forms package.</summary>
    public int PackageQuestionOffset => QuestionOffset - PackageOffset;
}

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
        var varStores = new List<HiiSetupVarStore>();
        IReadOnlyList<HiiSetupQuestion> questions = AmiSetupPackageScanner.FindAll(image, bios, token, issues, varStores);
        // A question occupies [Offset, Offset + Width): overlapping ranges in the
        // same varstore are a real conflict, not only equal offsets.
        foreach (var store in questions.GroupBy(item => item.StoreGuid))
        {
            HiiSetupQuestion[] ordered = store.OrderBy(item => item.Offset).ThenBy(item => item.Width).ToArray();
            for (int index = 1; index < ordered.Length; ++index)
            {
                HiiSetupQuestion previous = ordered[index - 1], current = ordered[index];
                if (previous.Offset + previous.Width > current.Offset)
                    issues.Add($"overlap in {current.StoreName} at 0x{current.Offset:X}: " +
                        $"{previous.Prompt} / {current.Prompt}");
            }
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
            varStores.Select(item => item.Guid).Distinct().Count(),
            questions.Select(item => new IfrQuestionAudit(item.FormSetGuid, item.FormId, item.QuestionId,
                item.Prompt, item.StoreName, item.Offset, item.Width, item.Options.Count,
                item.PackageOffset, item.QuestionOffset,
                item.Suppressed, item.GrayedOut, item.Disabled,
                item.SuppressExpressionOffset, item.SuppressExpressionLength, item.SuppressIsSingleEqIdVal,
                item.FileGuid, item.FileOffset, item.SuppressQuestionId))
            .ToArray(),
            issues);
    }

    /// <summary>
    /// Compares the AMITSE setup data with the IFR inventory: every TSE control
    /// that names an IFR opcode must point at a question of the same formset and
    /// question id. Read-only.
    /// </summary>
    public static (int Matched, IReadOnlyList<string> Issues) CrossCheck(
        IfrAuditReport ifr, AmiSetupDataReport tse)
    {
        var issues = new List<string>();
        var byOffset = ifr.Questions
            .GroupBy(item => (item.FormSet, item.PackageQuestionOffset))
            .ToDictionary(group => group.Key, group => group.First());
        int matched = 0;
        foreach (AmiSetupControlAudit control in tse.Controls)
        {
            if (control.IfrOffset <= 0) continue;
            // Controls for non one-of opcodes (REF, SUBTITLE, ...) have no IFR
            // question in this inventory and are not compared.
            if (!byOffset.TryGetValue((control.FormSet, (int)control.IfrOffset), out IfrQuestionAudit? question))
                continue;
            if (question.QuestionId != 0 && control.QuestionId != 0 && question.QuestionId != control.QuestionId)
            {
                issues.Add($"question id mismatch at 0x{control.IfrOffset:X}: TSE {control.QuestionId} IFR {question.QuestionId}");
                continue;
            }
            ++matched;
        }
        return (matched, issues);
    }
}
