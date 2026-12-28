using System.Diagnostics.CodeAnalysis;

namespace XeonV3Control.Core;

public enum NumaTopologyProfileKind
{
    SingleSocket,
    MultiSocket
}

public sealed record NumaTopologyReport(string? Numa, string? Cod, string? EarlySnoop, string? HomeSnoop,
    bool StoredSettings, bool Configured, bool CanPrepare,
    NumaTopologyProfileKind? Profile = null);

/// <summary>Reads IntelSetup and stages the verified 1S or multi-socket NUMA profile in a full SPI image.</summary>
public static class NumaTopologyProfile
{
    public const string Unsupported = "NumaTopologyUnsupported";
    private static readonly Guid StoreFile = new("cef5b9a3-476d-497f-9fdc-e98143e0422c");
    private static readonly Guid IntelSetup = new("ec87d643-eba4-4bb5-a1e5-3f3e36b20da9");
    private static readonly Guid AmiDefaults = new("4599d26f-1a11-49b8-b91f-858745cff824");

    private static readonly string[] Prompts =
        ["Numa", "COD Enable", "Early Snoop", "Home Dir Snoop with IVT- Style OSB Enable"];
    // Indexed by Prompt: Numa=Enable, COD=Disable, Early Snoop=Enable.
    private static readonly byte[] Desired = [1, 0, 1];
    // A single socket has no inter-socket snoop path, so its profile preserves Early Snoop.
    private static readonly NumaProfile SingleSocket = new(NumaTopologyProfileKind.SingleSocket, [0, 1]);
    private static readonly NumaProfile MultiSocket = new(NumaTopologyProfileKind.MultiSocket, [0, 1, 2]);
    private sealed record Store(UefiFfsFileLocation File, int Offset, int Size);
    private sealed record NumaProfile(NumaTopologyProfileKind Kind, int[] TargetPrompts);
    private sealed record Inspection(NumaTopologyReport Report, UefiFfsFileLocation? File, int[] Targets);

    public static bool SupportsPackageCount(int physicalPackages) => physicalPackages is >= 1 and <= 4;

    public static NumaTopologyReport Inspect(ReadOnlySpan<byte> source, BiosImage image,
        int physicalPackages, CancellationToken token = default) =>
        InspectImage(source, image, physicalPackages, token).Report;

    public static async Task<BiosImage> PrepareFileAsync(BiosImage verifiedSystemImage, string destination,
        int physicalPackages, CancellationToken token = default)
    {
        NumaProfile? profile = ProfileForPackages(physicalPackages);
        if (profile is null)
            throw new InvalidDataException(Unsupported);

        byte[] source = await BiosImageLoader.ReadVerifiedBytesAsync(verifiedSystemImage, token).ConfigureAwait(false);
        BiosImage bios = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(bios);
        Inspection before = InspectImage(source, bios, physicalPackages, token);
        if (!before.Report.CanPrepare || before.File is not { } file)
            throw new InvalidDataException(Unsupported);

        byte[] output = (byte[])source.Clone();
        for (int position = 0; position < profile.TargetPrompts.Length; position++)
            output[before.Targets[position]] = Desired[profile.TargetPrompts[position]];
        if (!UefiFfsChecksum.TryRecalculate(output.AsSpan(file.Offset, file.Size), file.HeaderSize))
            throw new InvalidDataException(OperationError.OutputVerification);

        BiosImage result = BiosImageLoader.Analyze(output, Path.GetFullPath(destination), token);
        BiosImageLoader.EnsureValidBiosImage(result);
        Inspection after = InspectImage(output, result, physicalPackages, token);
        if (!after.Report.Configured || after.Report.Profile != profile.Kind ||
            after.File != before.File ||
            !after.Targets.SequenceEqual(before.Targets) ||
            !bios.Volumes.SequenceEqual(result.Volumes) || !bios.Regions.SequenceEqual(result.Regions) ||
            !bios.TurboBoostUnlock.Microcodes.SequenceEqual(result.TurboBoostUnlock.Microcodes) ||
            !bios.TurboBoostUnlock.Modules.Select(module => module.FfsSha256)
                .SequenceEqual(result.TurboBoostUnlock.Modules.Select(module => module.FfsSha256)))
        {
            throw new InvalidDataException(OperationError.OutputVerification);
        }

        // The only writable ranges are the exact IntelSetup bytes and the FFS checksums,
        // all inside the descriptor's BIOS region. Compare every other byte independently.
        int[] allowed = [file.Offset + AmiSecureBootSpecification.FfsHeaderChecksumOffset,
            file.Offset + AmiSecureBootSpecification.FfsFileChecksumOffset, .. before.Targets];
        Array.Sort(allowed);
        int cursor = 0;
        foreach (int offset in allowed)
        {
            if (!source.AsSpan(cursor, offset - cursor).SequenceEqual(output.AsSpan(cursor, offset - cursor)))
                throw new InvalidDataException(OperationError.OutputVerification);
            cursor = offset + 1;
        }
        if (!source.AsSpan(cursor).SequenceEqual(output.AsSpan(cursor)))
            throw new InvalidDataException(OperationError.OutputVerification);

        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(destination, output, token).ConfigureAwait(false);
        return result;
    }

    private static NumaProfile? ProfileForPackages(int physicalPackages) => physicalPackages switch
    {
        1 => SingleSocket,
        >= 2 and <= 4 => MultiSocket,
        _ => null
    };

    private static Inspection InspectImage(ReadOnlySpan<byte> source, BiosImage bios, int physicalPackages,
        CancellationToken token)
    {
        NumaProfile? profile = ProfileForPackages(physicalPackages);
        var questions = new (HiiSetupQuestion? Question, string? Label, byte Value)[Prompts.Length];
        if (!TryFindStore(source, bios, token, out Store? store, out bool storedSettings))
            return new(new(null, null, null, null, false, false, false, profile?.Kind), null, []);

        IReadOnlyList<HiiSetupQuestion> all = AmiSetupPackageScanner.FindAll(source, bios, token);
        for (int index = 0; index < Prompts.Length; index++)
        {
            string prompt = Prompts[index];
            HiiSetupQuestion[] matches = all.Where(item =>
                item.Prompt.Equals(prompt, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                continue;
            HiiSetupQuestion question = matches[0];
            if (question.Width != 1 || question.StoreSize != store.Size || question.Offset >= store.Size ||
                question.StoreName != "IntelSetup" || question.StoreGuid != IntelSetup)
                continue;
            byte value = source[store.Offset + question.Offset];
            HiiSetupOption[] options = question.Options.Where(option => option.Value == value).ToArray();
            questions[index] = (question, options.Length == 1 ? options[0].Label : null, value);
        }

        HiiSetupQuestion? first = questions[0].Question;
        var targets = new List<int>(profile?.TargetPrompts.Length ?? 0);
        bool valid = storedSettings && profile is not null && first is not null;
        bool configured = valid;
        if (valid)
        {
            foreach (int index in profile!.TargetPrompts)
            {
                var (question, label, value) = questions[index];
                if (question is null || string.IsNullOrWhiteSpace(label) ||
                    question.FileGuid != first!.FileGuid || question.FileOffset != first.FileOffset ||
                    question.FormSetGuid == Guid.Empty || question.FormSetGuid != first.FormSetGuid ||
                    !HasExpectedOption(question, Desired[index]))
                {
                    valid = false;
                    break;
                }
                int target = store.Offset + question.Offset;
                if (targets.Contains(target))
                {
                    valid = false;
                    break;
                }
                targets.Add(target);
                configured &= value == Desired[index];
            }
            if (valid)
            {
                for (int index = 0; index < questions.Length; index++)
                {
                    if (profile.TargetPrompts.Contains(index)) continue;
                    if (questions[index].Question is { } preserved &&
                        targets.Contains(store.Offset + preserved.Offset))
                    {
                        valid = false;
                        break;
                    }
                }
            }
        }
        if (!valid)
        {
            targets.Clear();
            configured = false;
        }
        bool canPrepare = valid && !configured && storedSettings && IsInsideBios(store.File, bios);
        return new(new(questions[0].Label, questions[1].Label, questions[2].Label, questions[3].Label,
            storedSettings, configured, canPrepare, profile?.Kind), store.File, targets.ToArray());
    }

    private static bool HasExpectedOption(HiiSetupQuestion question, byte value)
    {
        string verb = value == 1 ? "Enable" : "Disable";
        HiiSetupOption[] choices = question.Options.Where(option =>
            option.Label.Trim().Equals(verb, StringComparison.OrdinalIgnoreCase) ||
            option.Label.Trim().Equals(verb + "d", StringComparison.OrdinalIgnoreCase)).ToArray();
        return choices.Length == 1 && choices[0].Value == value &&
            question.Options.Count(option => option.Value == value) == 1;
    }

    private static bool IsInsideBios(UefiFfsFileLocation file, BiosImage bios)
    {
        if (bios.Kind != ImageKind.IntelSpiImage || bios.Issues.Count != 0)
            return false;
        FlashRegion[] regions = bios.Regions.Where(region => region.Kind == FlashRegionKind.BIOS).ToArray();
        return regions is [{ WithinImage: true } region] &&
            file.Offset >= region.Offset && file.Offset + (long)file.Size <= region.Offset + region.Length;
    }

    private static bool TryFindStore(ReadOnlySpan<byte> source, BiosImage bios, CancellationToken token,
        [NotNullWhen(true)] out Store? store, out bool storedSettings)
    {
        store = null;
        storedSettings = false;
        UefiFfsFileLocation? activeFile = null;
        foreach (FirmwareVolume volume in bios.Volumes)
        {
            if (!volume.HeaderChecksumValid ||
                !UefiFirmwareSpecification.StandardFirmwareFileSystems.Contains(volume.FileSystem) ||
                !UefiFfsVolumeScanner.TryReadFiles(source, volume, token, out _, out IReadOnlyList<UefiFfsFileLocation> files))
                continue;
            foreach (UefiFfsFileLocation file in files)
            {
                token.ThrowIfCancellationRequested();
                if (file.Guid != StoreFile || file.State != FfsFileState.DataValid)
                    continue;
                if (activeFile is not null || file.Type != 0x01 || file.Offset < 0 ||
                    file.HeaderSize >= file.Size || file.Offset > source.Length - file.Size)
                    return false;
                activeFile = file;
            }
        }
        if (activeFile is not { } selected)
            return false;

        int rawOffset = selected.Offset + selected.HeaderSize;
        ReadOnlySpan<byte> raw = source.Slice(rawOffset, selected.Size - selected.HeaderSize);
        if (AmiCStateDefaultsEditor.TryFindNvar(raw, "IntelSetup", IntelSetup,
                out int directOffset, out int directSize, followDataLinks: true))
        {
            store = new(selected, rawOffset + directOffset, directSize);
            storedSettings = true;
            return true;
        }
        if (!AmiCStateDefaultsEditor.TryFindNvar(raw, "StdDefaults", AmiDefaults,
                out int defaultsOffset, out int defaultsSize) ||
            !AmiCStateDefaultsEditor.TryFindNvar(raw.Slice(defaultsOffset, defaultsSize), "IntelSetup", IntelSetup,
                out int variableOffset, out int variableSize))
            return false;
        store = new(selected, rawOffset + defaultsOffset + variableOffset, variableSize);
        return true;
    }
}
