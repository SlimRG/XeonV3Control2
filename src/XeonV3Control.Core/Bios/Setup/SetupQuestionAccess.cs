namespace XeonV3Control.Core;

/// <summary>A one-byte Setup question and its value in the AMI NVAR store.</summary>
public sealed record SetupQuestionValue(Guid FormSet, ushort FormId, ushort QuestionId, string Prompt,
    string StoreName, ushort Offset, int Width, byte Value, IReadOnlyList<(string Label, byte Value)> Options);

/// <summary>Access to one-byte HII Setup questions by prompt.</summary>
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

        HiiSetupQuestion? question = FindQuestion(image, bios, prompt, token);
        if (question is null || !TryLocateValues(image, bios, question, token, out _, out byte current))
            return null;

        return new SetupQuestionValue(question.FormSetGuid, question.FormId, question.QuestionId, question.Prompt,
            question.StoreName, question.Offset, question.Width, current,
            question.Options.Select(option => (option.Label, option.Value)).ToArray());
    }

    public static byte[] Write(ReadOnlySpan<byte> image, string prompt, byte value, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        BiosImage bios = BiosImageLoader.Analyze(image, cancellationToken: token);
        HiiSetupQuestion question = FindQuestion(image, bios, prompt, token)
            ?? throw new InvalidDataException("Setup question is missing, ambiguous or unsupported.");
        if (!question.Options.Any(option => option.Value == value))
            throw new ArgumentOutOfRangeException(nameof(value), value, "Value is not an option for the Setup question.");
        if (!TryLocateValues(image, bios, question, token, out var locations, out _))
            throw new InvalidDataException("Setup variable is missing, invalid or inconsistent.");

        byte[] output = image.ToArray();
        foreach (var group in locations.GroupBy(location => location.File))
        {
            token.ThrowIfCancellationRequested();
            foreach (var location in group)
                output[location.Offset] = value;

            UefiFfsFileLocation file = group.Key;
            if (!UefiFfsChecksum.TryRecalculate(output.AsSpan(file.Offset, file.Size), file.HeaderSize))
                throw new InvalidDataException("Cannot recalculate the Setup variable FFS checksum.");
        }

        if (Read(output, prompt, token)?.Value != value)
            throw new InvalidDataException("Written Setup value could not be verified.");
        return output;
    }

    private static HiiSetupQuestion? FindQuestion(ReadOnlySpan<byte> image, BiosImage bios, string prompt,
        CancellationToken token)
    {
        // Scan all volumes so identical prompts in different stores cannot be missed.
        HiiSetupQuestion[] matches = AmiSetupPackageScanner.FindAll(image, bios, token)
            .Where(item => item.Prompt.Equals(prompt, StringComparison.Ordinal))
            .DistinctBy(item => (item.StoreGuid, item.Offset))
            .ToArray();
        if (matches.Length != 1) return null;

        HiiSetupQuestion question = matches[0];
        return question.Width == 1 && question.Offset < question.StoreSize ? question : null;
    }

    private static bool TryLocateValues(ReadOnlySpan<byte> image, BiosImage bios, HiiSetupQuestion question,
        CancellationToken token, out List<(UefiFfsFileLocation File, int Offset)> locations, out byte current)
    {
        locations = [];
        current = 0;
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

                int rawOffset = file.Offset + file.HeaderSize;
                ReadOnlySpan<byte> raw = image.Slice(rawOffset, file.Size - file.HeaderSize);
                AmiCStateDefaultsEditor.NvarLookupStatus defaults = AmiCStateDefaultsEditor.FindNvar(
                    raw, "StdDefaults", AmiDefaultsGuid, out int defaultsOffset, out int defaultsSize);
                if (defaults == AmiCStateDefaultsEditor.NvarLookupStatus.Invalid)
                {
                    return false;
                }
                if (defaults == AmiCStateDefaultsEditor.NvarLookupStatus.Found)
                {
                    AmiCStateDefaultsEditor.NvarLookupStatus nested = AmiCStateDefaultsEditor.FindNvar(
                        raw.Slice(defaultsOffset, defaultsSize),
                        question.StoreName, question.StoreGuid, out int variableOffset, out int variableSize);
                    if (nested == AmiCStateDefaultsEditor.NvarLookupStatus.Invalid)
                    {
                        return false;
                    }
                    if (nested == AmiCStateDefaultsEditor.NvarLookupStatus.Found)
                    {
                        if (variableSize != question.StoreSize) return false;
                        locations.Add((file, rawOffset + defaultsOffset + variableOffset + question.Offset));
                    }
                }

                // IntelSetup may also have a direct record alongside the defaults.
                if (question.StoreName == "IntelSetup")
                {
                    AmiCStateDefaultsEditor.NvarLookupStatus direct = AmiCStateDefaultsEditor.FindNvar(
                        raw, question.StoreName, question.StoreGuid, out int directOffset, out int directSize);
                    if (direct == AmiCStateDefaultsEditor.NvarLookupStatus.Invalid)
                    {
                        return false;
                    }
                    if (direct == AmiCStateDefaultsEditor.NvarLookupStatus.Found)
                    {
                        if (directSize != question.StoreSize) return false;
                        locations.Add((file, rawOffset + directOffset + question.Offset));
                    }
                }
            }
        }

        if (locations.Count == 0) return false;
        current = image[locations[0].Offset];
        foreach (var location in locations)
        {
            // All store copies must agree before any mutation.
            if (image[location.Offset] != current) return false;
        }

        byte value = current;
        return question.Options.Any(option => option.Value == value);
    }
}
