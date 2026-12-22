namespace XeonV3Control.Core;

/// <summary>A one-byte Setup question and its value in the AMI NVAR store.</summary>
public sealed record SetupQuestionValue(Guid FormSet, ushort FormId, ushort QuestionId, string Prompt,
    string StoreName, ushort Offset, int Width, byte Value, IReadOnlyList<(string Label, byte Value)> Options);

/// <summary>Read-only access to HII Setup questions by prompt.</summary>
public static class SetupQuestionAccess
{
    private static readonly Guid NvarStoreFile = new("cef5b9a3-476d-497f-9fdc-e98143e0422c");
    private static readonly Guid AmiDefaultsGuid = new("4599d26f-1a11-49b8-b91f-858745cff824");

    public static SetupQuestionValue? Read(ReadOnlySpan<byte> image, string prompt, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        BiosImage bios;
        try
        {
            bios = BiosImageLoader.Analyze(image, cancellationToken: token);
        }
        catch (InvalidDataException)
        {
            return null;
        }

        // Scan all volumes so identical prompts in different stores cannot be missed.
        HiiSetupQuestion[] matches = AmiSetupPackageScanner.FindAll(image, bios, token)
            .Where(item => item.Prompt.Equals(prompt, StringComparison.Ordinal))
            .DistinctBy(item => (item.StoreGuid, item.Offset))
            .ToArray();
        if (matches.Length != 1) return null;

        HiiSetupQuestion question = matches[0];
        if (question.Width != 1 || question.Offset >= question.StoreSize) return null;

        byte? current = null;
        foreach (FirmwareVolume volume in bios.Volumes)
        {
            if (!volume.HeaderChecksumValid ||
                !UefiFirmwareSpecification.StandardFirmwareFileSystems.Contains(volume.FileSystem) ||
                !UefiFfsVolumeScanner.TryReadFiles(image, volume, token, out _, out IReadOnlyList<UefiFfsFileLocation> files))
            {
                continue;
            }
            foreach (UefiFfsFileLocation file in files)
            {
                token.ThrowIfCancellationRequested();
                if (file.Guid != NvarStoreFile || file.State != FfsFileState.DataValid ||
                    file.Offset < 0 || file.Size <= file.HeaderSize || file.Offset > image.Length - file.Size)
                {
                    continue;
                }

                ReadOnlySpan<byte> raw = image.Slice(file.Offset + file.HeaderSize, file.Size - file.HeaderSize);
                if (!TryReadValue(raw, question, out byte value)) continue;
                // Two store copies must agree; a differing backup is a conflict.
                if (current.HasValue) {
                    if (current.Value != value) return null;
                    continue;
                }
                current = value;
            }
        }

        if (!current.HasValue || !question.Options.Any(option => option.Value == current.Value)) return null;
        return new SetupQuestionValue(question.FormSetGuid, question.FormId, question.QuestionId, question.Prompt,
            question.StoreName, question.Offset, question.Width, current.Value,
            question.Options.Select(option => (option.Label, option.Value)).ToArray());
    }

    private static bool TryReadValue(ReadOnlySpan<byte> raw, HiiSetupQuestion question, out byte value)
    {
        value = 0;
        ReadOnlySpan<byte> store = raw;
        if (AmiCStateDefaultsEditor.TryFindNvar(raw, "StdDefaults", AmiDefaultsGuid,
                out int defaultsOffset, out int defaultsSize))
        {
            store = raw.Slice(defaultsOffset, defaultsSize);
            if (AmiCStateDefaultsEditor.TryFindNvar(store, question.StoreName, question.StoreGuid,
                    out int variableOffset, out int variableSize))
            {
                if (variableSize != question.StoreSize) return false;
                value = store[variableOffset + question.Offset];
                return true;
            }
        }

        if (question.StoreName != "IntelSetup" ||
            !AmiCStateDefaultsEditor.TryFindNvar(raw, question.StoreName, question.StoreGuid,
                out int directOffset, out int directSize) || directSize != question.StoreSize)
        {
            return false;
        }
        value = raw[directOffset + question.Offset];
        return true;
    }
}
