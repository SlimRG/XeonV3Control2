using System.Buffers.Binary;
using System.Text;

namespace XeonV3Control.Core;

/// <summary>One choice of a HII one-of question with its IFR default flag position.</summary>
internal sealed record HiiSetupOption(string Label, byte Value, int FlagsOffset, bool IsDefault);

/// <summary>A HII varstore declared in a forms package.</summary>
internal sealed record HiiSetupVarStore(ushort Id, Guid Guid, ushort Size, string Name);

/// <summary>Scope state saved while walking a forms package.</summary>
internal readonly record struct ScopeState(Guid FormSet, ushort FormId,
    int Suppressed, int GrayedOut, int Disabled,
    int SuppressStart, int SuppressEnd, int SuppressOpcodes, bool SuppressSingleEqIdVal,
    ushort SuppressQuestionId);

/// <summary>A HII one-of question located in an expanded firmware module.</summary>
internal sealed record HiiSetupQuestion(
    Guid FileGuid,
    int FileOffset,
    int PackageOffset,
    int QuestionOffset,
    ushort StoreId,
    Guid StoreGuid,
    ushort StoreSize,
    string StoreName,
    ushort Offset,
    int Width,
    string Prompt,
    IReadOnlyList<HiiSetupOption> Options,
    bool Nested,
    Guid FormSetGuid = default,
    ushort FormId = 0,
    ushort QuestionId = 0,
    bool Suppressed = false,
    bool GrayedOut = false,
    bool Disabled = false,
    int SuppressExpressionOffset = 0,
    int SuppressExpressionLength = 0,
    bool SuppressIsSingleEqIdVal = false,
    ushort SuppressQuestionId = 0);

/// <summary>
/// Searches every HII formset in the image for one-of questions by prompt text.
/// Read-only: it never writes firmware bytes.
/// </summary>
internal static class AmiSetupPackageScanner
{
    internal static IReadOnlyList<HiiSetupQuestion> FindPrompts(
        ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token, params string[] prompts)
    {
        var matches = new List<HiiSetupQuestion>();
        foreach (FirmwareVolume volume in bios.Volumes)
        {
            ScanVolume(image, volume, token, prompts, matches, nestedVolume: false, issues: null, varStores: null);
            if (matches.Count != 0) return Deduplicate(matches);
        }

        // Some setup modules live in the LZMA-compressed firmware volume.
        if (LzmaFirmwareVolume.TryOpen(image, bios, token, out LzmaFirmwareVolume? nested))
        {
            ReadOnlySpan<byte> expanded = nested.Expanded;
            if (expanded.Length >= UefiFirmwareSpecification.FirmwareVolumeFileSystemOffset + 16)
            {
                var volume = new FirmwareVolume(0, expanded.Length,
                    new Guid(expanded.Slice(UefiFirmwareSpecification.FirmwareVolumeFileSystemOffset, 16)), true);
                ScanVolume(expanded, volume, token, prompts, matches, nestedVolume: true, issues: null, varStores: null);
            }
        }
        return Deduplicate(matches);
    }

    /// <summary>Every one-of question, without deduplication (for the audit).</summary>
    internal static IReadOnlyList<HiiSetupQuestion> FindAll(
        ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token, List<string>? issues = null,
        List<HiiSetupVarStore>? varStores = null)
    {
        var matches = new List<HiiSetupQuestion>();
        foreach (FirmwareVolume volume in bios.Volumes)
            ScanVolume(image, volume, token, null, matches, nestedVolume: false, issues, varStores,
                includeNumeric: true);
        if (LzmaFirmwareVolume.TryOpen(image, bios, token, out LzmaFirmwareVolume? nested))
        {
            ReadOnlySpan<byte> expanded = nested.Expanded;
            if (expanded.Length >= UefiFirmwareSpecification.FirmwareVolumeFileSystemOffset + 16)
            {
                var volume = new FirmwareVolume(0, expanded.Length,
                    new Guid(expanded.Slice(UefiFirmwareSpecification.FirmwareVolumeFileSystemOffset, 16)), true);
                ScanVolume(expanded, volume, token, null, matches, nestedVolume: true, issues, varStores,
                    includeNumeric: true);
            }
        }
        return matches;
    }

    private static IReadOnlyList<HiiSetupQuestion> Deduplicate(List<HiiSetupQuestion> matches) =>
        matches.GroupBy(item => (item.StoreGuid, item.Offset, item.Prompt, item.Width))
            .Select(group => group.First()).ToArray();

    private static void ScanVolume(ReadOnlySpan<byte> source, FirmwareVolume volume, CancellationToken token,
        string[]? prompts, List<HiiSetupQuestion> matches, bool nestedVolume, List<string>? issues,
        List<HiiSetupVarStore>? varStores, bool includeNumeric = false)
    {
        if (!volume.HeaderChecksumValid || volume.Offset < 0 || volume.Length <= 0 ||
            volume.Offset > source.Length - volume.Length ||
            !UefiFirmwareSpecification.StandardFirmwareFileSystems.Contains(volume.FileSystem))
        {
            return;
        }
        if (!UefiFfsVolumeScanner.TryReadFiles(source, volume, token, out _,
                out IReadOnlyList<UefiFfsFileLocation> files))
        {
            return;
        }
        foreach (UefiFfsFileLocation file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file.State != FfsFileState.DataValid || file.Offset < 0 || file.Size <= 0 ||
                file.Offset > source.Length - file.Size)
            {
                continue;
            }
            // Signed content is never a settings source: TryOpen refuses it, and the
            // raw section decode must not bypass that refusal. The guided offsets come
            // from the decoder itself, because a manual section walk does not see them.
            if (!AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
                    source.Slice(file.Offset, file.Size), token, out byte[] expanded,
                    out int guidedOffset, out _, out int guidedDataOffset) ||
                IsAuthenticated(source.Slice(file.Offset, file.Size), guidedOffset, guidedDataOffset))
            {
                continue;
            }
            int cursor = 0;
            while (AmiHii.TryFindForms(expanded, ref cursor, token, out ReadOnlySpan<byte> forms,
                       out int packageOffset, out List<string?> strings))
            {
                ReadFormset(forms, packageOffset, strings, file, prompts, matches, nestedVolume, issues, varStores,
                    includeNumeric);
            }
        }
    }

    private static bool IsAuthenticated(ReadOnlySpan<byte> ffs, int guidedOffset, int guidedDataOffset)
    {
        int attributes = guidedOffset + guidedDataOffset - 2;
        if (attributes < 0 || attributes > ffs.Length - 2) return false;
        return (System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(ffs[attributes..])
            & UefiPiCode.GuidedAuthenticationStatusValid) != 0;
    }

    internal static void ReadFormset(ReadOnlySpan<byte> forms, int packageOffset, List<string?> strings,
        UefiFfsFileLocation file, string[]? prompts, List<HiiSetupQuestion> matches, bool nestedVolume,
        List<string>? issues, List<HiiSetupVarStore>? varStores, bool includeNumeric = false)
    {
        var stores = new Dictionary<ushort, (Guid Guid, ushort Size, string Name)>();
        var found = new List<(int Question, ushort Store, ushort Offset, int Width, string Prompt,
            List<HiiSetupOption> Options, ushort QuestionId, Guid FormSet, ushort FormId,
            bool Suppressed, bool GrayedOut, bool Disabled,
            int SuppressOffset, int SuppressLength, bool SuppressSingle, ushort SuppressQuestion)>();
        Guid formSetGuid = Guid.Empty;
        ushort formId = 0;
        int suppressed = 0, grayedOut = 0, disabled = 0;
        int suppressStart = -1, suppressEnd = -1, suppressOpcodes = 0, suppressSingle = 1;
        ushort suppressQuestion = 0;
        var saved = new Stack<ScopeState>();
        int depth = 0;
        for (int cursor = AmiHii.PackageHeaderSize; cursor < forms.Length;)
        {
            if (!AmiHii.TryReadOpcode(forms, cursor, out ReadOnlySpan<byte> op, out bool opensScope)) return;
            if (op[0] == 0x29)
            {
                if (opensScope || op.Length != 2 || --depth < 0) return;
                ScopeState state = saved.Pop();
                formSetGuid = state.FormSet;
                formId = state.FormId;
                suppressed = state.Suppressed;
                grayedOut = state.GrayedOut;
                disabled = state.Disabled;
                suppressStart = state.SuppressStart;
                suppressEnd = state.SuppressEnd;
                suppressOpcodes = state.SuppressOpcodes;
                suppressSingle = state.SuppressSingleEqIdVal ? 1 : 0;
                suppressQuestion = state.SuppressQuestionId;
            }
            else if (opensScope)
            {
                if (++depth > 64) return;
                saved.Push(new ScopeState(formSetGuid, formId, suppressed, grayedOut, disabled,
                    suppressStart, suppressEnd, suppressOpcodes, suppressSingle != 0, suppressQuestion));
                if (op[0] == 0x01 && op.Length >= 6) // EFI_IFR_FORM
                {
                    formId = AmiHii.ReadUInt16(op[2..]);
                }
                // EFI_IFR_SUPPRESS_IF / GRAY_OUT_IF / DISABLE_IF scopes.
                else if (op[0] == 0x0A) {
                    ++suppressed;
                    suppressStart = cursor + op.Length;
                    suppressEnd = suppressStart;
                    suppressOpcodes = 0;
                    suppressSingle = 1;
                    suppressQuestion = 0;
                }
                else if (op[0] == 0x19) ++grayedOut;
                else if (op[0] == 0x1E) ++disabled;
            }
            if (suppressStart >= 0 && cursor >= suppressStart && IsExpressionOpcode(op[0])) {
                if (op[0] == 0x12 && op.Length >= 6 && suppressOpcodes == 0)
                    suppressQuestion = AmiHii.ReadUInt16(op[2..]);
                suppressEnd = cursor + op.Length;
                ++suppressOpcodes;
                if (op[0] != 0x12) suppressSingle = 0; // EFI_IFR_EQ_ID_VAL
            }
            // The formset opens the package; keep its GUID even when the opcode
            // does not carry a scope in this firmware.
            if (op[0] == 0x0E && op.Length >= 18) formSetGuid = new Guid(op.Slice(2, 16));

            if (op[0] == 0x24 && op.Length >= 23 && op[^1] == 0) // EFI_IFR_VARSTORE
            {
                ushort id = AmiHii.ReadUInt16(op[18..]);
                var declared = (Guid: new Guid(op.Slice(2, 16)), Size: AmiHii.ReadUInt16(op[20..]),
                    Name: Encoding.ASCII.GetString(op[22..^1]));
                varStores?.Add(new HiiSetupVarStore(id, declared.Guid, declared.Size, declared.Name));
                // A repeated store id makes every later reference ambiguous.
                if (!stores.TryAdd(id, declared))
                {
                    issues?.Add($"duplicate varstore id {id}");
                    return;
                }
            }
            else if (op[0] == 0x05 && op.Length >= 14) // EFI_IFR_ONE_OF
            {
                string? prompt = AmiHii.StringAt(strings, AmiHii.ReadUInt16(op[2..]));
                if (prompt is not null &&
                    (prompts is null || prompts.Contains(prompt, StringComparer.OrdinalIgnoreCase)))
                {
                    found.Add((cursor, AmiHii.ReadUInt16(op[8..]), AmiHii.ReadUInt16(op[10..]),
                        1 << (op[13] & 0x3), prompt,
                        ReadOptions(forms, cursor + op.Length, packageOffset, strings),
                        AmiHii.ReadUInt16(op[6..]), formSetGuid, formId,
                        suppressed > 0, grayedOut > 0, disabled > 0,
                        suppressStart >= 0 && suppressOpcodes > 0 ? packageOffset + suppressStart : 0,
                        suppressStart >= 0 && suppressOpcodes > 0 ? suppressEnd - suppressStart : 0,
                        suppressStart >= 0 && suppressOpcodes > 0 && suppressSingle != 0,
                        suppressQuestion));
                }
            }
            else if (includeNumeric && op[0] == 0x07 && op.Length >= 14) // EFI_IFR_NUMERIC
            {
                string? prompt = AmiHii.StringAt(strings, AmiHii.ReadUInt16(op[2..]));
                if (prompt is not null &&
                    (prompts is null || prompts.Contains(prompt, StringComparer.OrdinalIgnoreCase)))
                {
                    found.Add((cursor, AmiHii.ReadUInt16(op[8..]), AmiHii.ReadUInt16(op[10..]),
                        1 << (op[12] & 0x3), prompt, [],
                        AmiHii.ReadUInt16(op[6..]), formSetGuid, formId,
                        suppressed > 0, grayedOut > 0, disabled > 0,
                        suppressStart >= 0 && suppressOpcodes > 0 ? packageOffset + suppressStart : 0,
                        suppressStart >= 0 && suppressOpcodes > 0 ? suppressEnd - suppressStart : 0,
                        suppressStart >= 0 && suppressOpcodes > 0 && suppressSingle != 0,
                        suppressQuestion));
                }
            }
            cursor += op.Length;
        }

        if (depth != 0 || saved.Count != 0) return; // a damaged package must not be reported
        foreach (var item in found)
        {
            if (!stores.TryGetValue(item.Store, out var store))
            {
                issues?.Add($"question {item.Prompt} references unknown varstore {item.Store}");
                continue;
            }
            matches.Add(new HiiSetupQuestion(file.Guid, file.Offset, packageOffset, packageOffset + item.Question,
                item.Store, store.Guid, store.Size, store.Name, item.Offset, item.Width, item.Prompt,
                item.Options, nestedVolume, item.FormSet, item.FormId, item.QuestionId,
                item.Suppressed, item.GrayedOut, item.Disabled,
                item.SuppressOffset, item.SuppressLength, item.SuppressSingle, item.SuppressQuestion));
        }
    }

    // UEFI IFR operands and operators that can appear inside an expression.
    private static bool IsExpressionOpcode(byte opcode) => opcode switch
    {
        0x12 or 0x13 or 0x14 or 0x15 or 0x16 or 0x17 or 0x18 => true, // Eq*/And/Or/Not/Rule
        0x20 or 0x21 or 0x22 => true,                                 // ToLower/ToUpper/Map
        >= 0x40 and <= 0x53 => true,                                  // refs, constants, casts, string ops
        0x57 => true,                                                // Catenate
        0x5D => true,                                                // Match
        _ => false
    };

    private static List<HiiSetupOption> ReadOptions(ReadOnlySpan<byte> forms, int cursor, int packageOffset,
        List<string?> strings)
    {
        var options = new List<HiiSetupOption>();
        int nested = 0;
        while (AmiHii.TryReadOpcode(forms, cursor, out ReadOnlySpan<byte> op, out bool opensScope))
        {
            if (op[0] == 0x29)
            {
                if (nested == 0) break;
                nested--;
            }
            else if (op[0] == 0x09 && !opensScope && op.Length >= 7 && op[5] == 0) // EFI_IFR_ONE_OF_OPTION
            {
                string? label = AmiHii.StringAt(strings, AmiHii.ReadUInt16(op[2..]));
                if (label is not null)
                    options.Add(new HiiSetupOption(label, op[6], packageOffset + cursor + 4, (op[4] & 0x10) != 0));
            }
            if (opensScope) nested++;
            cursor += op.Length;
        }
        return options;
    }
}
