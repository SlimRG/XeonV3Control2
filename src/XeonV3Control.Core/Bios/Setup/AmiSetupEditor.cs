namespace XeonV3Control.Core;

public enum AmiSetupEditState
{
    Unsupported,
    NeedsUpdate,
    Configured
}

/// <summary>
/// Reads the PCI and CSM options from the platform "Setup" variable and can enable
/// Above 4G Decoding. The HII prompts identify the fields, and ambiguity is rejected.
/// </summary>
internal static class AmiSetupEditor
{
    private static readonly Guid NvarStoreFile = new("cef5b9a3-476d-497f-9fdc-e98143e0422c");
    private static readonly Guid AmiDefaultsGuid = new("4599d26f-1a11-49b8-b91f-858745cff824");
    internal const string Above4GPrompt = "Above 4G Decoding";
    internal const string CsmPrompt = "CSM Support";

    private sealed record Plan(HiiSetupQuestion Above4G, HiiSetupQuestion Csm, byte EnabledValue,
        UefiFfsFileLocation File, int DataOffset);

    internal static IReadOnlyList<string> ReadablePrompts => [Above4GPrompt, CsmPrompt];

    internal static AmiSetupEditState Inspect(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token)
    {
        if (!TryLocate(image, bios, token, out Plan? plan))
            return AmiSetupEditState.Unsupported;
        return image[plan.DataOffset + plan.Above4G.Offset] == plan.EnabledValue
            ? AmiSetupEditState.Configured : AmiSetupEditState.NeedsUpdate;
    }

    internal static bool TryRead(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token,
        out IReadOnlyList<(HiiSetupQuestion Question, byte Current)> values)
    {
        values = [];
        if (!TryLocate(image, bios, token, out Plan? plan)) return false;
        values =
        [
            (plan.Above4G, image[plan.DataOffset + plan.Above4G.Offset]),
            (plan.Csm, image[plan.DataOffset + plan.Csm.Offset])
        ];
        return true;
    }

    internal static byte[] Apply(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token)
    {
        if (!TryLocate(image, bios, token, out Plan? plan))
            throw new InvalidDataException(OperationError.TurboBoostCStateUnsupported);

        byte[] output = image.ToArray();
        output[plan.DataOffset + plan.Above4G.Offset] = plan.EnabledValue;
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
            AmiSetupPackageScanner.FindPrompts(image, bios, token, Above4GPrompt, CsmPrompt);
        if (found.Where(item => item.Width == 1 && item.Prompt.Equals(Above4GPrompt, StringComparison.OrdinalIgnoreCase))
                .ToArray() is not [var above4G] ||
            found.Where(item => item.Width == 1 && item.Prompt.Equals(CsmPrompt, StringComparison.OrdinalIgnoreCase))
                .ToArray() is not [var csm] ||
            above4G.StoreGuid != csm.StoreGuid || above4G.StoreName != csm.StoreName ||
            above4G.FileGuid != csm.FileGuid || above4G.Offset == csm.Offset ||
            !TryResolveAbove4GEnabled(above4G, out byte enabledValue))
            return false;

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
                         above4G.StoreName, above4G.StoreGuid, out int variableOffset, out int variableSize) ||
                    variableSize != above4G.StoreSize)
                {
                    continue;
                }
                if (store is not null) return false; // several candidate stores: refuse
                store = file;
                dataOffset = file.Offset + file.HeaderSize + defaultsOffset + variableOffset;
            }
        }
        if (store is not { } selected) return false;

        foreach (HiiSetupQuestion question in new[] { above4G, csm })
        {
            if (question.Offset + question.Width > above4G.StoreSize) return false;
            byte current = image[dataOffset + question.Offset];
            if (!question.Options.Any(option => option.Value == current)) return false;
        }
        plan = new Plan(above4G, csm, enabledValue, selected, dataOffset);
        return true;
    }

    internal static bool TryResolveAbove4GEnabled(HiiSetupQuestion question, out byte desired)
    {
        ArgumentNullException.ThrowIfNull(question);
        desired = 0;
        if (!question.Prompt.Equals(Above4GPrompt, StringComparison.OrdinalIgnoreCase)) return false;
        HiiSetupOption[] matches = question.Options
            .Where(option => option.Label.Trim().Equals("Enabled", StringComparison.OrdinalIgnoreCase) ||
                option.Label.Trim().Equals("Enable", StringComparison.OrdinalIgnoreCase))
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
