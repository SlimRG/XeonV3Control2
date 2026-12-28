namespace XeonV3Control.Core;

public enum AmiSetupEditState
{
    Unsupported,
    NeedsUpdate,
    Configured
}

/// <summary>
/// Writes the platform "Setup" variable values that a large Resizable BAR
/// window needs: Above 4G Decoding = Enabled and CSM Support = Disabled.
/// The questions are located by prompt text in the HII package, never by a
/// hardcoded offset, and ambiguity is rejected.
/// </summary>
internal static class AmiSetupEditor
{
    private static readonly Guid NvarStoreFile = new("cef5b9a3-476d-497f-9fdc-e98143e0422c");
    private static readonly Guid AmiDefaultsGuid = new("4599d26f-1a11-49b8-b91f-858745cff824");
    internal const string Above4GPrompt = "Above 4G Decoding";
    internal const string CsmPrompt = "CSM Support";

    private sealed record Target(string Prompt, string[] DesiredLabels);
    private static readonly Target[] Targets =
    [
        new(Above4GPrompt, ["Enabled", "Enable"]),
        new(CsmPrompt, ["Disabled", "Disable"])
    ];

    private sealed record Plan(HiiSetupQuestion[] Questions, byte[] Desired, UefiFfsFileLocation File, int DataOffset);

    internal static IReadOnlyList<string> ManagedPrompts => Targets.Select(target => target.Prompt).ToArray();

    internal static AmiSetupEditState Inspect(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token) =>
        Inspect(image, bios, token, out _);

    internal static AmiSetupEditState Inspect(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token,
        out bool csmEnabled)
    {
        csmEnabled = false;
        if (!TryLocate(image, bios, token, out Plan? plan))
            return AmiSetupEditState.Unsupported;
        bool configured = true;
        for (int index = 0; index < plan.Questions.Length; ++index)
        {
            byte current = image[plan.DataOffset + plan.Questions[index].Offset];
            if (current != plan.Desired[index]) configured = false;
            if (plan.Questions[index].Prompt.Equals(CsmPrompt, StringComparison.OrdinalIgnoreCase))
                csmEnabled = current != plan.Desired[index];
        }
        return configured ? AmiSetupEditState.Configured : AmiSetupEditState.NeedsUpdate;
    }

    internal static bool TryRead(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token,
        out IReadOnlyList<(HiiSetupQuestion Question, byte Current)> values)
    {
        values = [];
        if (!TryLocate(image, bios, token, out Plan? plan)) return false;
        var read = new (HiiSetupQuestion Question, byte Current)[plan.Questions.Length];
        for (int index = 0; index < plan.Questions.Length; ++index)
            read[index] = (plan.Questions[index], image[plan.DataOffset + plan.Questions[index].Offset]);
        values = read;
        return true;
    }

    internal static byte[] Apply(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token)
    {
        if (!TryLocate(image, bios, token, out Plan? plan))
            throw new InvalidDataException(OperationError.TurboBoostCStateUnsupported);

        byte[] output = image.ToArray();
        for (int index = 0; index < plan.Questions.Length; ++index)
            output[plan.DataOffset + plan.Questions[index].Offset] = plan.Desired[index];
        if (!UefiFfsChecksum.TryRecalculate(output.AsSpan(plan.File.Offset, plan.File.Size), plan.File.HeaderSize))
            throw new InvalidDataException(OperationError.TurboBoostCStateOutputInvalid);

        BiosImage result = BiosImageLoader.Analyze(output, cancellationToken: token);
        if (Inspect(output, result, token) != AmiSetupEditState.Configured)
            throw new InvalidDataException(OperationError.TurboBoostCStateOutputInvalid);
        return output;
    }

    private static bool TryLocate(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Plan? plan)
    {
        plan = null;
        IReadOnlyList<HiiSetupQuestion> found =
            AmiSetupPackageScanner.FindPrompts(image, bios, token, ManagedPrompts.ToArray());
        var questions = new HiiSetupQuestion[Targets.Length];
        for (int index = 0; index < Targets.Length; ++index)
        {
            HiiSetupQuestion[] matches = found
                .Where(item => item.Width == 1 && item.Prompt.Equals(Targets[index].Prompt, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matches.Length != 1) return false;
            questions[index] = matches[0];
        }
        if (questions.Any(item => item.StoreGuid != questions[0].StoreGuid ||
                item.StoreName != questions[0].StoreName || item.FileGuid != questions[0].FileGuid))
        {
            return false;
        }
        byte[] desired = new byte[questions.Length];
        for (int index = 0; index < questions.Length; ++index)
        {
            if (!TryResolveDesired(questions[index], out desired[index])) return false;
        }

        UefiFfsFileLocation? store = null;
        int dataOffset = 0;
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
                if (file.Guid != NvarStoreFile || file.State != FfsFileState.DataValid ||
                    file.Offset < 0 || file.Size <= file.HeaderSize || file.Offset > image.Length - file.Size)
                {
                    continue;
                }
                ReadOnlySpan<byte> raw = image.Slice(file.Offset + file.HeaderSize, file.Size - file.HeaderSize);
                if (!AmiCStateDefaultsEditor.TryFindNvar(raw, "StdDefaults", AmiDefaultsGuid,
                        out int defaultsOffset, out int defaultsSize) ||
                    !AmiCStateDefaultsEditor.TryFindNvar(raw.Slice(defaultsOffset, defaultsSize),
                        questions[0].StoreName, questions[0].StoreGuid, out int variableOffset, out int variableSize) ||
                    variableSize != questions[0].StoreSize)
                {
                    continue;
                }
                if (store is not null) return false; // several candidate stores: refuse
                store = file;
                dataOffset = file.Offset + file.HeaderSize + defaultsOffset + variableOffset;
            }
        }
        if (store is not { } selected) return false;

        foreach (HiiSetupQuestion question in questions)
        {
            if (question.Offset + question.Width > questions[0].StoreSize) return false;
            byte current = image[dataOffset + question.Offset];
            if (!question.Options.Any(option => option.Value == current)) return false;
        }
        plan = new Plan(questions, desired, selected, dataOffset);
        return true;
    }

    internal static bool TryResolveDesired(HiiSetupQuestion question, out byte desired)
    {
        ArgumentNullException.ThrowIfNull(question);
        desired = 0;
        Target? target = Targets.FirstOrDefault(item =>
            item.Prompt.Equals(question.Prompt, StringComparison.OrdinalIgnoreCase));
        if (target is null) return false;
        HiiSetupOption[] matches = question.Options
            .Where(option => target.DesiredLabels.Contains(option.Label.Trim(), StringComparer.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length != 1 ||
            question.Options.Count(option => option.Value == matches[0].Value) != 1)
        {
            return false;
        }
        desired = matches[0].Value;
        return true;
    }
}
