using System.Buffers.Binary;
using System.Text;
using static XeonV3Control.Core.AmiHii;

namespace XeonV3Control.Core;

public enum TurboBoostCStateDefaults
{
    Unsupported,
    NeedsUpdate,
    Configured
}

/// <summary>Edits the AMI standard-default store and its corresponding UEFI HII form defaults.</summary>
internal static class AmiCStateDefaultsEditor
{
    private static readonly Guid PlatformFile = new("abbce13d-e25a-4d9f-a1f9-2f7710786892");
    private static readonly Guid NvarStoreFile = new("cef5b9a3-476d-497f-9fdc-e98143e0422c");
    private static readonly Guid AmiDefaultsGuid = new("4599d26f-1a11-49b8-b91f-858745cff824");

    private static readonly (string[] Prompts, string[] Selections, bool Required)[] Settings =
    [
        // Optional: enables the platform's stored current limit without changing it.
        (["Current Limitation"], ["Manual"], false),
        // Optional: ACPI T-state throttling and the Turbo engagement policy.
        (["ACPI T-States"], ["Disable", "Disabled"], false),
        (["Power Technology"], ["Custom"], false),
        // Optional: boards may expose only C0/C1, C3, C6 instead of C2. Skipping keeps
        // the platform's power policy untouched until a fallback choice is agreed.
        (["Package C State limit", "Package C State Support"], ["C2 state"], false),
        (["CPU C3 report", "CPU C3 State Support"], ["Enable", "Enabled"], true),
        (["CPU C6 report", "CPU C6 State Support"], ["Disable", "Disabled"], true),
        // Optional: some platforms do not expose package clamping at all.
        (["Pkg Clmp Lim1", "Package Clamping Limit1"], ["Bewtee P1/P0"], false),
        (["Pkg Clmp Lim2", "Package Clamping Limit2"], ["Bewtee P1/P0"], false),
        (["Turbo Pwr Limit Lock", "Turbo Power Limit Lock"], ["Disable", "Disabled"], true),
        (["Long Pwr Limit Ovrd", "Long Power Limit Override"], ["Enable", "Enabled"], true),
        (["Short Dur Pwr Limit En", "Short Duration Power Limit Enable"], ["Enable", "Enabled"], true),
        // Optional: images without the prompt are still supported.
        (["Current Config"], ["Disable"], false),
        // Optional platform performance switches (the performance mod preset).
        // Missing questions are skipped, so other boards keep working.
        (["APIC Physical Mode"], ["Enabled"], false),
        (["xHCI Mode"], ["Smart Auto"], false),
        (["Port 60/64 Emulation"], ["Disabled"], false),
        (["USB Precondition"], ["Enabled"], false),
        (["MemTest"], ["Disabled"], false),
        (["PERF_P_LIMIT_EN"], ["Disable", "Disabled"], false)
    ];

    // Numeric RAPL policy (EFI_IFR_NUMERIC): prompt and desired raw value.
    // KeepCurrent leaves the stored value untouched.
    internal const ushort KeepCurrent = 0xFFFF;
    internal const string IccPrompt = "Current limitation in 1/8 A increments";
    private const string Pl1Prompt = "Long Dur Pwr Limit";
    private const string Pl2Prompt = "Short Dur Pwr Limit";
    private static readonly (string Prompt, ushort Desired)[] NumericSettings =
    [
        (Pl1Prompt, TurboPowerLimits.DefaultPl1Watts),
        ("Long Dur Time Window", 56),
        (Pl2Prompt, TurboPowerLimits.DefaultPl2Watts),
        (IccPrompt, 2048),
        ("FAST_RAPL_NSTRIKE_PL2_DUTY_CYCLE", 64)
    ];

    private const byte StandardDefault = 0x10;

    // Section titles that are renamed to a warning. The replacement keeps the
    // exact UTF-16 length (padding with spaces), so no HII package grows.
    private const string WarningTitle = "[DON'T TOUCH!]";
    private static readonly string[] ProtectedTitles =
        ["SOCKET RAPL Config", "CPU - Advanced PM Tuning", "CPU C State Control"];

    internal static IReadOnlyList<string> ManagedSettings =>
        Settings.SelectMany(item => item.Prompts).Concat(NumericSettings.Select(item => item.Prompt))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private readonly record struct Variable(Guid Guid, ushort Size, string Name);
    private readonly record struct FormDefault(int CurrentFlagsOffset, int DesiredFlagsOffset);
    private sealed record Setting(ushort StoreId, ushort Offset, ushort Current, ushort Desired,
        HashSet<byte> Options, List<FormDefault> Defaults, ushort Maximum = 0xFF, int Width = 1,
        bool Numeric = false, ushort Minimum = 0, bool Required = true, ushort Step = 0, string? PowerPrompt = null);

    private readonly record struct DefaultsStore(UefiFfsFileLocation File, int VariableDataOffset);

    private sealed record Layout(
        FirmwareVolume PlatformVolume, UefiFfsFileLocation Platform, List<DefaultsStore> Stores,
        Setting[] Settings, bool Configured, LzmaFirmwareVolume? Nested, int FormsOffset, int InPlaceForms = -1);

    internal static TurboBoostCStateDefaults Inspect(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token,
        out bool packageCStateSkipped, out TurboPowerLimits? powerLimits, LzmaFirmwareVolume? openedVolume = null)
    {
        powerLimits = null;
        if (!TryLocate(image, bios, token, out Layout? layout, out packageCStateSkipped, openedVolume))
            return TurboBoostCStateDefaults.Unsupported;

        powerLimits = ReadPowerLimits(image, layout);
        return layout.Configured ? TurboBoostCStateDefaults.Configured : TurboBoostCStateDefaults.NeedsUpdate;
    }

    private static TurboPowerLimits? ReadPowerLimits(ReadOnlySpan<byte> image, Layout layout)
    {
        Setting? pl1 = layout.Settings.FirstOrDefault(item => item.PowerPrompt == Pl1Prompt);
        Setting? pl2 = layout.Settings.FirstOrDefault(item => item.PowerPrompt == Pl2Prompt);
        if (pl1 is null || pl2 is null) return null;

        DefaultsStore first = layout.Stores[0];
        var result = new TurboPowerLimits(ReadSetting(image, first, pl1), ReadSetting(image, first, pl2));
        if (!result.IsValid) return null;
        foreach (DefaultsStore store in layout.Stores)
        {
            if (ReadSetting(image, store, pl1) != result.Pl1Watts || ReadSetting(image, store, pl2) != result.Pl2Watts)
                return null;
        }
        return result;
    }

    internal static byte[] ApplyPowerLimits(
        ReadOnlySpan<byte> image, BiosImage bios, TurboPowerLimits requested, CancellationToken token)
    {
        if (!requested.IsValid) throw new InvalidDataException(OperationError.TurboPowerLimitsInvalid);
        if (!TryLocate(image, bios, token, out Layout? layout, out _) ||
            ReadPowerLimits(image, layout) is not { } current)
            throw new InvalidDataException(OperationError.TurboPowerLimitsUnsupported);

        Setting pl1 = layout.Settings.Single(item => item.PowerPrompt == Pl1Prompt);
        Setting pl2 = layout.Settings.Single(item => item.PowerPrompt == Pl2Prompt);
        var replacement = new TurboPowerLimits(
            requested.Pl1Watts == 0 ? current.Pl1Watts : requested.Pl1Watts,
            requested.Pl2Watts == 0 ? current.Pl2Watts : requested.Pl2Watts);
        if (!replacement.IsValid || !AllowsValue(pl1, requested.Pl1Watts) || !AllowsValue(pl2, requested.Pl2Watts))
            throw new InvalidDataException(OperationError.TurboPowerLimitsInvalid);
        if (replacement == current) throw new InvalidDataException(TurboCheckDriverReason.AlreadyCurrent);

        byte[] output = image.ToArray();
        foreach (DefaultsStore store in layout.Stores)
        {
            token.ThrowIfCancellationRequested();
            WriteSetting(output, store, pl1, checked((ushort)replacement.Pl1Watts));
            WriteSetting(output, store, pl2, checked((ushort)replacement.Pl2Watts));
            UpdateStoreChecksum(output, store);
        }
        return output;
    }

    private static bool AllowsValue(Setting field, int watts) => watts == 0 ||
        watts >= field.Minimum && watts <= field.Maximum && (field.Step == 0 || (watts - field.Minimum) % field.Step == 0);

    private static int ReadSetting(ReadOnlySpan<byte> image, DefaultsStore store, Setting field)
    {
        int at = store.VariableDataOffset + field.Offset;
        return field.Width == 1 ? image[at] : ReadUInt16(image[at..]);
    }

    private static void WriteSetting(Span<byte> image, DefaultsStore store, Setting field, ushort value)
    {
        int at = store.VariableDataOffset + field.Offset;
        if (field.Width == 1) image[at] = checked((byte)value);
        else BinaryPrimitives.WriteUInt16LittleEndian(image[at..], value);
    }

    private static void UpdateStoreChecksum(Span<byte> image, DefaultsStore store)
    {
        if (!UefiFfsChecksum.TryRecalculate(image.Slice(store.File.Offset, store.File.Size), store.File.HeaderSize))
            throw new InvalidDataException(OperationError.TurboBoostCStateOutputInvalid);
    }

    internal readonly record struct Overrides(int IccMax, bool? TStatesDisabled, string? PowerTechnology);

    internal static byte[] Apply(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token,
        int iccMax = 2048, bool? tStatesDisabled = null, string? powerTechnology = null)
    {
        var overrides = new Overrides(iccMax, tStatesDisabled, powerTechnology);
        if (!TryLocate(image, bios, token, out Layout? layout, out _, overrides: overrides))
        {
            throw new InvalidDataException(OperationError.TurboBoostCStateUnsupported);
        }

        byte[] output = image.ToArray();
        if (layout.Settings.Any(item => !item.Numeric && item.Current != item.Desired))
        {
            RewritePlatform(image, output, layout, token);
        }

        foreach (DefaultsStore store in layout.Stores)
        {
            foreach (Setting item in layout.Settings)
            {
                if (item.Numeric && item.Desired == KeepCurrent)
                {
                    continue; // the platform's stored current limit is kept
                }
                WriteSetting(output, store, item, item.Desired);
            }
            UpdateStoreChecksum(output, store);
        }
        BiosImage result = BiosImageLoader.Analyze(output, cancellationToken: token);
        TurboBoostSetupImageUpdater.ValidatePreparationStage(image, bios, output, result);
        if (result.CStateDefaults != TurboBoostCStateDefaults.Configured)
        {
            throw new InvalidDataException(OperationError.TurboBoostCStateOutputInvalid);
        }
        return output;
    }

    private static void RewritePlatform(ReadOnlySpan<byte> image, byte[] output, Layout layout, CancellationToken token)
    {
        var platform = layout.Platform;
        if (layout.InPlaceForms >= 0)
        {
            SetFormDefaults(output.AsSpan(layout.InPlaceForms), layout.Settings);
            if (!UefiFfsChecksum.TryRecalculate(
                    output.AsSpan(platform.Offset, platform.Size), platform.HeaderSize))
            {
                throw new InvalidDataException(OperationError.TurboBoostCStateOutputInvalid);
            }
            return;
        }
        byte[] replacement;
        try
        {
            if (layout.Nested is { } nested)
            {
                byte[] updated = nested.Expanded.ToArray();
                SetFormDefaults(updated.AsSpan(layout.FormsOffset), layout.Settings);
                if (!UefiFfsChecksum.TryRecalculate(updated.AsSpan(platform.Offset, platform.Size), platform.HeaderSize))
                {
                    throw new InvalidDataException(OperationError.TurboBoostCStateOutputInvalid);
                }
                nested.Rewrite(image, output, updated, token);
                return;
            }

            replacement = AmiLzmaFfsEditor.RewriteExpandedSectionStream(
                image.Slice(platform.Offset, platform.Size),
                expanded =>
                {
                    SetFormDefaults(expanded, layout.Settings);
                    return expanded;
                },
                token);
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException(OperationError.TurboBoostCStateOutputInvalid, error);
        }

        if (!UefiFfsVolumeScanner.TryGetLayout(image, layout.PlatformVolume, out UefiFfsVolumeLayout volume) ||
            UefiFfsVolumeScanner.Align(
                volume.Start, platform.Offset + replacement.Length, AmiSecureBootSpecification.FfsAlignmentBytes) !=
                platform.NextOffset ||
            !UefiFfsFileParser.TryRead(replacement, 0, replacement.Length, volume.EraseByte, out FfsFileHeaderInfo header) ||
            header.Size != replacement.Length || header.Guid != platform.Guid || header.Type != platform.Type ||
            header.Attributes != platform.Attributes || header.State != FfsFileState.DataValid)
        {
            throw new InvalidDataException(OperationError.TurboBoostCStateOutputInvalid);
        }

        Span<byte> slot = output.AsSpan(platform.Offset, platform.NextOffset - platform.Offset);
        replacement.CopyTo(slot);
        slot[replacement.Length..].Fill(volume.EraseByte);
    }

    private static bool TryLocate(
        ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Layout? layout,
        out bool packageCStateSkipped, LzmaFirmwareVolume? nested = null, Overrides overrides = default)
    {
        layout = null;
        packageCStateSkipped = false;
        int formsOffset = 0;
        Variable variable;
        Setting[] settings;
        UefiFfsFileLocation platform = default;
        FirmwareVolume platformVolume = default!;
        variable = default;
        settings = [];
        bool direct = AmiLzmaFfsEditor.TryLocateUniqueFile(
            image, bios, PlatformFile, token, out var located, out bool ambiguous);
        bool decoded = false;
        int inPlaceForms = -1;
        if (direct)
        {
            platform = located.File;
            platformVolume = located.Volume;
            ReadOnlySpan<byte> fileData = image.Slice(platform.Offset, platform.Size);
            decoded = AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
                    fileData, token, out byte[] expanded, out _, out _, out _) &&
                TryReadHii(expanded, token, out variable, out settings, out packageCStateSkipped, overrides);
            if (!decoded && AmiLzmaFfsEditor.TryReadSections(fileData[platform.HeaderSize..], out _) &&
                TryReadHii(
                    fileData[platform.HeaderSize..], token, out variable, out settings, out bool rawSkipped, overrides))
            {
                // The HII package is embedded in the module's own sections (for example the
                // PE32), so the settings are patched in place instead of re-encoding a stream.
                decoded = true;
                packageCStateSkipped = rawSkipped;
                inPlaceForms = platform.Offset + platform.HeaderSize;
            }
        }
        if (!decoded)
        {
            // The direct module can carry a section stream this build cannot decode:
            // fall back to the nested firmware volume, as on images where it is only there.
            if (ambiguous) return false;
            if ((nested is not null || LzmaFirmwareVolume.TryOpen(image, bios, token, out nested)) &&
                TryReadNestedPlatform(nested!, token, out platform, out formsOffset, out variable, out settings,
                    out packageCStateSkipped, overrides))
            {
                platformVolume = nested!.Volume;
                decoded = true;
            }
        }
        if (!decoded)
        {
            // The fixed GUID can point at a module without HII. The content scanner knows
            // which FFS really holds the first managed question; it never returns hints
            // from signed content.
            IReadOnlyList<HiiSetupQuestion> hints = AmiSetupPackageScanner.FindPrompts(
                image, bios, token, Settings[0].Prompts);
            if (hints.Count == 0 || hints[0].FileGuid == PlatformFile ||
                !AmiLzmaFfsEditor.TryLocateUniqueFile(image, bios, hints[0].FileGuid, token, out var hinted, out _))
            {
                return false;
            }
            platform = hinted.File;
            platformVolume = hinted.Volume;
            if (!AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
                    image.Slice(platform.Offset, platform.Size), token, out byte[] hintedExpanded, out _, out _, out _) ||
                !TryReadHii(hintedExpanded, token, out variable, out settings, out packageCStateSkipped, overrides))
            {
                return false;
            }
            nested = null;
            formsOffset = 0;
        }

        if (nested is not null &&
            UefiFfsVolumeScanner.TryReadFiles(nested.Expanded, nested.Volume, token, out _, out var nestedFiles) &&
            nestedFiles.Any(file => file.State == FfsFileState.DataValid && file.Guid == NvarStoreFile))
        {
            // A nested NVAR copy would remain stale when only top-level/default stores are updated.
            return false;
        }

        var stores = new List<DefaultsStore>();
        UefiFfsFileLocation platformContainer = nested?.Container ?? platform;
        bool configured = settings.All(item => item.Numeric || item.Current == item.Desired);
        foreach (FirmwareVolume volume in bios.Volumes)
        {
            if (!volume.HeaderChecksumValid ||
                !UefiFirmwareSpecification.StandardFirmwareFileSystems.Contains(volume.FileSystem) ||
                !UefiFfsVolumeScanner.TryReadFiles(image, volume, token, out _, out var files))
            {
                continue;
            }
            foreach (UefiFfsFileLocation file in files)
            {
                if (file.Guid != NvarStoreFile || file.State != FfsFileState.DataValid)
                {
                    continue;
                }
                if (!TryReadDefaultsStore(image, file, variable, out int dataOffset) ||
                    stores.Any(store => file.Offset < store.File.NextOffset && file.NextOffset > store.File.Offset) ||
                    file.Offset < platformContainer.NextOffset && file.NextOffset > platformContainer.Offset)
                {
                    return false;
                }
                foreach (Setting item in settings)
                {
                    int stored = item.Width == 1
                        ? image[dataOffset + item.Offset]
                        : ReadUInt16(image[(dataOffset + item.Offset)..]);
                    if (item.Numeric)
                    {
                        if (stored < item.Minimum || stored > item.Maximum)
                        {
                            return false;
                        }
                    }
                    else if (item.Width != 1 || !item.Options.Contains((byte)stored))
                    {
                        return false;
                    }
                    if (!item.Numeric)
                    {
                        configured &= stored == item.Desired;
                    }
                }
                stores.Add(new(file, dataOffset));
            }
        }

        if (stores.Count == 0)
        {
            return false;
        }
        layout = new(platformVolume, platform, stores, settings, configured, nested, formsOffset, inPlaceForms);
        return true;
    }

    private static bool TryReadNestedPlatform(
        LzmaFirmwareVolume nested, CancellationToken token, out UefiFfsFileLocation platform,
        out int formsOffset, out Variable variable, out Setting[] settings, out bool packageCStateSkipped,
        Overrides overrides)
    {
        platform = default;
        formsOffset = 0;
        variable = default;
        settings = [];
        packageCStateSkipped = false;
        if (!UefiFfsVolumeScanner.TryReadFiles(nested.Expanded, nested.Volume, token, out _, out var files))
        {
            return false;
        }
        var platforms = files.Where(file => file.State == FfsFileState.DataValid && file.Guid == PlatformFile).ToArray();
        if (platforms.Length != 1 || platforms[0].Type != UefiPiCode.FfsDriver ||
            files.Any(file => file.State == FfsFileState.DataValid && file.Guid == NvarStoreFile))
        {
            return false;
        }
        UefiFfsFileLocation file = platforms[0];
        int ffsPayloadOffset = file.Offset + file.HeaderSize;
        if (!AmiLzmaFfsEditor.TryReadSections(
                nested.Expanded.AsSpan(ffsPayloadOffset, file.Size - file.HeaderSize), out var sections, token))
        {
            return false;
        }

        var containers = sections.Where(section => section.Type == UefiPiCode.SectionCompression).ToArray();
        if (containers.Length != 1)
        {
            return false;
        }
        var container = containers[0];
        const int compressionHeaderSize = UefiPiCode.CompressionUncompressedLengthBytes + UefiPiCode.CompressionTypeBytes;
        var data = nested.Expanded.AsSpan(
            ffsPayloadOffset + container.Offset + container.HeaderSize, container.Size - container.HeaderSize);
        if (data.Length < compressionHeaderSize ||
            data[UefiPiCode.CompressionUncompressedLengthBytes] != UefiPiCode.CompressionNone ||
            BinaryPrimitives.ReadUInt32LittleEndian(data) != data.Length - compressionHeaderSize ||
            !TryReadHii(data[compressionHeaderSize..], token, out variable, out settings, out packageCStateSkipped,
                overrides))
        {
            return false;
        }
        platform = file;
        formsOffset = ffsPayloadOffset + container.Offset + container.HeaderSize + compressionHeaderSize;
        return true;
    }

    private static void SetFormDefaults(Span<byte> expanded, Setting[] settings)
    {
        foreach (Setting item in settings)
        {
            foreach (FormDefault form in item.Defaults)
            {
                // A verified explicit default needs no flag rewrite.
                if (form.CurrentFlagsOffset == 0 || form.DesiredFlagsOffset == 0)
                {
                    continue;
                }
                expanded[form.CurrentFlagsOffset] &= unchecked((byte)~StandardDefault);
                expanded[form.DesiredFlagsOffset] |= StandardDefault;
            }
        }
        RenameProtectedSections(expanded);
    }

    // Marks the power submenus as off-limits. Same-length UTF-16 replacement
    // (space padding keeps the NUL at its original position), so package
    // lengths and all following offsets stay unchanged.
    private static void RenameProtectedSections(Span<byte> expanded)
    {
        foreach (string title in ProtectedTitles)
        {
            byte[] original = Encoding.Unicode.GetBytes(title + "\0");
            byte[] replacement = Encoding.Unicode.GetBytes(WarningTitle.PadRight(title.Length) + "\0");
            if (replacement.Length != original.Length)
            {
                continue;
            }
            for (int at = 0; at <= expanded.Length - original.Length; at++)
            {
                if (expanded[at..].StartsWith(original))
                {
                    replacement.CopyTo(expanded[at..]);
                }
            }
        }
    }

    private static bool TryReadDefaultsStore(
        ReadOnlySpan<byte> image, UefiFfsFileLocation file, Variable variable, out int dataOffset)
    {
        dataOffset = 0;
        int rawOffset = file.Offset + file.HeaderSize;
        ReadOnlySpan<byte> raw = image.Slice(rawOffset, file.Size - file.HeaderSize);
        if (file.Type != 0x01 || // EFI_FV_FILETYPE_RAW
            !TryFindNvar(raw, "StdDefaults", AmiDefaultsGuid, out int defaultsOffset, out int defaultsSize) ||
            !TryFindNvar(raw.Slice(defaultsOffset, defaultsSize), variable.Name, variable.Guid,
                out int variableOffset, out int variableSize) ||
            variableSize != variable.Size)
        {
            return false;
        }
        dataOffset = rawOffset + defaultsOffset + variableOffset;
        return true;
    }

    internal enum NvarLookupStatus
    {
        Found,
        NotFound,
        Invalid
    }

    internal static bool TryFindNvar(
        ReadOnlySpan<byte> store, string name, Guid guid, out int dataOffset, out int dataSize,
        bool followDataLinks = false) =>
        FindNvar(store, name, guid, out dataOffset, out dataSize, followDataLinks) == NvarLookupStatus.Found;

    internal static NvarLookupStatus FindNvar(
        ReadOnlySpan<byte> store, string name, Guid guid, out int dataOffset, out int dataSize,
        bool followDataLinks = false)
    {
        // AMI NVAR GuidIndex entries count backwards from the end of each store, including nested stores.
        dataOffset = dataSize = 0;
        const int HeaderSize = 10;
        const byte Valid = 0x80;
        const byte DataOnly = 0x08;
        const byte InlineGuid = 0x04;
        const byte AsciiName = 0x02;
        const int EndOfChain = 0xFFFFFF;
        byte[] asciiName = Encoding.ASCII.GetBytes(name);
        int guidTableStart = store.Length;
        int nextRecord = EndOfChain;
        HashSet<int>? linkedRecords = followDataLinks ? [] : null;
        int offset = 0;
        while (offset <= guidTableStart - HeaderSize && store[offset..].StartsWith("NVAR"u8))
        {
            ReadOnlySpan<byte> remaining = store[offset..guidTableStart];
            int size = ReadUInt16(remaining[4..]);
            if (size <= HeaderSize || size > remaining.Length)
            {
                return NvarLookupStatus.Invalid;
            }
            byte attributes = remaining[9];
            if (linkedRecords is not null && (attributes & Valid) != 0 &&
                TryReadNvarLink(remaining, offset, size, out int link) && link != EndOfChain &&
                !linkedRecords.Add(link))
            {
                // Two valid records sharing a data record make ownership ambiguous.
                return NvarLookupStatus.Invalid;
            }
            if (nextRecord != EndOfChain && offset >= nextRecord)
            {
                if (offset != nextRecord || attributes != (Valid | DataOnly) || size != HeaderSize + dataSize)
                {
                    return NvarLookupStatus.Invalid;
                }
                dataOffset = offset + HeaderSize;
                if (!TryReadNvarLink(remaining, offset, size, out nextRecord))
                {
                    return NvarLookupStatus.Invalid;
                }
            }
            if ((attributes & (Valid | DataOnly)) != Valid)
            {
                offset += size;
                continue;
            }

            bool inline = (attributes & InlineGuid) != 0;
            int nameOffset = HeaderSize + (inline ? 16 : 1);
            if (size <= nameOffset)
            {
                return NvarLookupStatus.Invalid;
            }
            int guidOffset = inline ? offset + HeaderSize : store.Length - 16 * (remaining[HeaderSize] + 1);
            if (!inline)
            {
                guidTableStart = Math.Min(guidTableStart, guidOffset);
                if (offset + size > guidTableStart)
                {
                    return NvarLookupStatus.Invalid;
                }
            }

            ReadOnlySpan<byte> payload = remaining[nameOffset..size];
            bool ascii = (attributes & AsciiName) != 0;
            int terminator = FindNameEnd(payload, ascii);
            if (terminator <= 0)
            {
                return NvarLookupStatus.Invalid;
            }
            if (new Guid(store.Slice(guidOffset, 16)) == guid &&
                (ascii ? payload[..terminator].SequenceEqual(asciiName) :
                    string.Equals(Encoding.Unicode.GetString(payload[..terminator]), name, StringComparison.Ordinal)))
            {
                // Defaults editors still accept only unlinked records. For a live variable,
                // follow forward links to same-size, valid data-only records in this bank.
                if (dataOffset != 0 || (attributes & 0x70) != 0 ||
                    !TryReadNvarLink(remaining, offset, size, out nextRecord) ||
                    (!followDataLinks && nextRecord != EndOfChain))
                {
                    return NvarLookupStatus.Invalid;
                }
                terminator += ascii ? 1 : 2;
                dataOffset = offset + nameOffset + terminator;
                dataSize = payload.Length - terminator;
            }
            offset += size;
        }

        if (offset > guidTableStart ||
            store[offset..guidTableStart].IndexOfAnyExcept(byte.MaxValue) >= 0)
        {
            return NvarLookupStatus.Invalid;
        }
        if (dataOffset == 0)
        {
            return NvarLookupStatus.NotFound;
        }
        return nextRecord == EndOfChain ? NvarLookupStatus.Found : NvarLookupStatus.Invalid;
    }

    private static bool TryReadNvarLink(ReadOnlySpan<byte> record, int offset, int size, out int next)
    {
        const int EndOfChain = 0xFFFFFF;
        int relative = ReadUInt24(record[6..]);
        if (relative == EndOfChain)
        {
            next = EndOfChain;
            return true;
        }
        if (relative < size || offset > int.MaxValue - relative)
        {
            next = 0;
            return false;
        }
        next = offset + relative;
        return true;
    }

    private static int FindNameEnd(ReadOnlySpan<byte> payload, bool ascii)
    {
        if (ascii)
        {
            return payload.IndexOf((byte)0);
        }
        for (int index = 0; index <= payload.Length - 2; index += 2)
        {
            if (ReadUInt16(payload[index..]) == 0)
            {
                return index;
            }
        }
        return -1;
    }

    private static bool TryReadHii(
        ReadOnlySpan<byte> expanded, CancellationToken token, out Variable variable, out Setting[] settings,
        out bool packageCStateSkipped, Overrides overrides)
    {
        variable = default;
        settings = [];
        packageCStateSkipped = false;
        int cursor = 0;
        while (TryFindForms(expanded, ref cursor, token, out var forms, out int offset, out var strings))
        {
            bool accepted = TryReadForms(forms, offset, strings,
                out Variable candidate, out Setting[] found, out bool skipped, overrides);
            if (!accepted)
            {
                continue;
            }
            if (settings.Length != 0)
            {
                return false;
            }
            variable = candidate;
            settings = found;
            packageCStateSkipped = skipped;
        }
        return settings.Length != 0;
    }

    private static bool TryReadForms(
        ReadOnlySpan<byte> forms, int packageOffset, List<string?> strings, out Variable variable,
        out Setting[] settings, out bool packageCStateSkipped, Overrides overrides)
    {
        variable = default;
        settings = [];
        packageCStateSkipped = false;
        var matched = new Setting?[Settings.Length];
        var numericMatched = new Setting?[NumericSettings.Length];
        var variables = new Dictionary<ushort, Variable>();
        int depth = 0;
        for (int cursor = PackageHeaderSize; cursor < forms.Length;)
        {
            if (!TryReadOpcode(forms, cursor, out var op, out bool opensScope))
            {
                return false;
            }
            if (op[0] == 0x29)
            {
                if (opensScope || op.Length != 2 || --depth < 0 ||
                    depth == 0 && cursor + op.Length != forms.Length)
                {
                    return false;
                }
            }
            else if (opensScope)
            {
                depth++;
            }

            if (op[0] == 0x24 && op.Length >= 23 && op[^1] == 0) // EFI_IFR_VARSTORE
            {
                ushort id = ReadUInt16(op[18..]);
                var declared = new Variable(new Guid(op.Slice(2, 16)), ReadUInt16(op[20..]),
                    Encoding.ASCII.GetString(op[22..^1]));
                if (!variables.TryAdd(id, declared))
                {
                    return false;
                }
            }

            if (op[0] == 0x05 && op.Length >= 14) // EFI_IFR_ONE_OF
            {
                string? prompt = StringAt(strings, ReadUInt16(op[2..]));
                for (int index = 0; index < Settings.Length; index++)
                {
                    if (prompt is null || !Settings[index].Prompts.Contains(prompt, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string[] selections = Settings[index].Selections;
                    if (overrides.TStatesDisabled is bool tstates &&
                        Settings[index].Prompts.Contains("ACPI T-States", StringComparer.OrdinalIgnoreCase))
                        selections = tstates ? new[] { "Disable", "Disabled" } : new[] { "Enable", "Enabled" };
                    if (overrides.PowerTechnology is string technology &&
                        Settings[index].Prompts.Contains("Power Technology", StringComparer.OrdinalIgnoreCase))
                        selections = new[] { technology };
                    if (!opensScope || (op[13] & 0x03) != 0 ||
                        !TryReadOptions(forms, cursor + op.Length, packageOffset, strings, selections,
                            out byte current, out byte desired, out int currentFlags, out int desiredFlags,
                            out HashSet<byte> options))
                    {
                        if (!Settings[index].Required)
                        {
                            packageCStateSkipped = true;
                            continue;
                        }
                        return false;
                    }
                    ushort store = ReadUInt16(op[8..]);
                    ushort offset = ReadUInt16(op[10..]);
                    var form = new FormDefault(currentFlags, desiredFlags);
                    if (matched[index] is { } existing)
                    {
                        // Firmware can expose one setting in more than one form.
                        if (existing.StoreId != store || existing.Offset != offset || existing.Current != current ||
                            existing.Desired != desired || !existing.Options.SetEquals(options))
                        {
                            return false;
                        }
                        existing.Defaults.Add(form);
                    }
                    else
                    {
                        matched[index] = new(store, offset, current, desired, options, [form],
                            Required: Settings[index].Required);
                    }
                }
            }
            if (op[0] == 0x07 && op.Length >= 15) // EFI_IFR_NUMERIC
            {
                string? prompt = StringAt(strings, ReadUInt16(op[2..]));
                for (int index = 0; index < NumericSettings.Length; index++)
                {
                    if (prompt is null ||
                        !NumericSettings[index].Prompt.Equals(prompt, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    int width = 1 << (op[13] & 0x3);
                    if (width > 2 || op.Length < 14 + 3 * width)
                    {
                        continue; // wider or malformed numerics are not managed here
                    }
                    ushort minimum = width == 1 ? op[14] : ReadUInt16(op[14..]);
                    ushort maximum = width == 1 ? op[15] : ReadUInt16(op[16..]);
                    ushort step = width == 1 ? op[16] : ReadUInt16(op[18..]);
                    ushort desired;
                    if (NumericSettings[index].Prompt == IccPrompt)
                    {
                        if (overrides.IccMax is < 0 or > ushort.MaxValue)
                        {
                            return false;
                        }
                        desired = (ushort)overrides.IccMax;
                    }
                    else
                    {
                        desired = NumericSettings[index].Desired;
                    }
                    if (desired != KeepCurrent && (minimum > maximum || desired < minimum || desired > maximum))
                    {
                        continue;
                    }
                    ushort store = ReadUInt16(op[8..]);
                    ushort offset = ReadUInt16(op[10..]);
                    string? powerPrompt = NumericSettings[index].Prompt is Pl1Prompt or Pl2Prompt
                        ? NumericSettings[index].Prompt : null;
                    if (numericMatched[index] is { } existing)
                    {
                        // Repeated forms may expose the same slot. Ambiguous slots cannot be manually edited.
                        if (powerPrompt is not null && (existing.StoreId != store || existing.Offset != offset ||
                            existing.Width != width || existing.Minimum != minimum || existing.Maximum != maximum || existing.Step != step))
                            numericMatched[index] = existing with { PowerPrompt = null };
                        continue;
                    }
                    numericMatched[index] = new Setting(store, offset, desired, desired, [], [], maximum, width,
                        true, minimum, Required: false, Step: step, PowerPrompt: powerPrompt);
                }
            }
            cursor += op.Length;
        }
        Setting[] complete = matched.OfType<Setting>().Concat(numericMatched.OfType<Setting>()).ToArray();
        if (depth != 0 || complete.Count(item => item.Required) != Settings.Count(item => item.Required) ||
            complete.Length == 0 ||
            !variables.TryGetValue(complete[0].StoreId, out variable) ||
            !string.Equals(variable.Name, "IntelSetup", StringComparison.Ordinal))
        {
            return false;
        }
        complete = complete.Where(item => !item.Numeric || item.StoreId == complete[0].StoreId).ToArray();

        ushort storeSize = variable.Size;
        if (!TryValidateFieldLayout(
                complete.Select(item => ((int)item.StoreId, (int)item.Offset, item.Width)), storeSize))
        {
            return false;
        }
        settings = complete;
        return true;
    }

    internal static bool TryValidateFieldLayout(
        IEnumerable<(int StoreId, int Offset, int Width)> fields, int storeSize)
    {
        (int StoreId, int Offset, int Width)[] items = fields.ToArray();
        if (items.Length == 0 || storeSize <= 0)
        {
            return false;
        }
        int storeId = items[0].StoreId;
        for (int index = 0; index < items.Length; index++)
        {
            (int itemStore, int offset, int width) = items[index];
            if (itemStore != storeId || offset < 0 || width <= 0 || width > storeSize ||
                offset > storeSize - width)
            {
                return false;
            }
        }
        for (int left = 0; left < items.Length; left++)
        {
            int leftStart = items[left].Offset;
            int leftEnd = leftStart + items[left].Width;
            for (int right = left + 1; right < items.Length; right++)
            {
                int rightStart = items[right].Offset;
                int rightEnd = rightStart + items[right].Width;
                if (leftStart < rightEnd && rightStart < leftEnd)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool TryReadOptions(
        ReadOnlySpan<byte> forms, int cursor, int packageOffset, List<string?> strings, string[] selections,
        out byte current, out byte desired, out int currentFlags, out int desiredFlags, out HashSet<byte> values)
    {
        current = desired = 0;
        currentFlags = desiredFlags = 0;
        int nested = 0;
        int explicitDefault = -1;
        bool desiredFound = false;
        values = [];
        while (TryReadOpcode(forms, cursor, out var op, out bool opensScope))
        {
            if (op[0] == 0x29) // EFI_IFR_END
            {
                if (nested == 0)
                {
                    if (explicitDefault >= 0)
                    {
                        // An explicit standard default overrides the option flags. It can
                        // only be accepted when it already equals the requested option.
                        if (!desiredFound || explicitDefault != desired)
                        {
                            return false;
                        }
                        current = desired;
                        currentFlags = desiredFlags = 0;
                        return true;
                    }
                    return currentFlags != 0 && desiredFlags != 0;
                }
                nested--;
            }
            if (op[0] == 0x5b) // EFI_IFR_DEFAULT
            {
                // Only a standard U8 default is verifiable here.
                if (op.Length < 6 || op[2] != 0 || op[3] != 0 || op[4] != 0 || explicitDefault >= 0)
                {
                    return false;
                }
                explicitDefault = op[5];
            }
            if (op[0] == 0x09) // EFI_IFR_ONE_OF_OPTION
            {
                if (opensScope || op.Length < 7 || op[5] != 0 || !values.Add(op[6]))
                {
                    return false;
                }
                if ((op[4] & StandardDefault) != 0)
                {
                    if (currentFlags != 0)
                    {
                        return false;
                    }
                    current = op[6];
                    currentFlags = packageOffset + cursor + 4;
                }
                if (StringAt(strings, ReadUInt16(op[2..])) is string label &&
                    selections.Contains(label, StringComparer.OrdinalIgnoreCase))
                {
                    if (desiredFlags != 0)
                    {
                        return false;
                    }
                    desired = op[6];
                    desiredFlags = packageOffset + cursor + 4;
                    desiredFound = true;
                }
            }
            if (opensScope)
            {
                nested++;
            }
            cursor += op.Length;
        }
        return false;
    }
}
