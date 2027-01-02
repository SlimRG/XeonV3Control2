using System.Buffers.Binary;
using System.Security.Cryptography;

namespace XeonV3Control.Core;

public enum TurboS3ResumeState { Unsupported, Available, Installed, Conflict }

/// <summary>Why the S3 resume module is (not) available for an image.</summary>
public enum TurboS3ResumeBlock
{
    None,
    NotIntelSpiImage,
    SizeMismatch,
    ModuleConflict,
    MissingProfile,
    MissingUnlockDriver,
    SetupNotPrepared,
    MissingS3Modules,
    ForeignUnlock,
    PeiVolumeInvalid,
    TemplateMissing,
    LayoutUnknown,
    SleepNotSupported,
    Installed
}

/// <summary>Opt-in S3 voltage offsets. Never relocate a PEIM or patch a vendor S3 handler.</summary>
public static class TurboS3ResumeImageUpdater
{
    // These Intel SPI images map the final PEI FV at FFDA0000. The IA32 PE32 section
    // must start at FFEF0000. Its FFS header, DEPEX and UI occupy the preceding 112 bytes.
    private const int ImageSize = 0x1000000;
    private const int Pei = 0xDA0000;
    private const int FileOffset = 0xEF0000 - 112;
    private const int PadEnd = 0xFFDEB8;
    private const int HeaderSize = AmiSecureBootSpecification.FfsFileHeaderBytes;
    private static readonly Guid FileGuid = new("5fef476a-718b-43c2-8204-7e5ac708c414");
    private static readonly Lazy<byte[]> Resource = new(LoadTemplate);
    private static readonly Lazy<byte[]> RelocatedResource = new(LoadRelocatedTemplate);
    private static byte[] Template => Resource.Value;
    private static byte[] RelocatedTemplate => RelocatedResource.Value;
    private static ReadOnlySpan<byte> Marker => "SLIMRG_S3_UV01\0\0"u8;
    private static int RightPad => FileOffset + Template.Length;

    // Unlike a DXE driver, this PEIM is linked to a fixed address and a single erase polarity.
    private static byte[] LoadTemplate() => LoadTemplate(relocated: false);
    private static byte[] LoadRelocatedTemplate() => LoadTemplate(relocated: true);

    private static byte[] LoadTemplate(bool relocated)
    {
        const byte peim = 0x06;
        byte attributes = relocated ? (byte)0x40 : (byte)0x44;  // CHECKSUM, FIXED only when XIP
        string name = EmbeddedResourceNames.File("Firmware.TurboUnlock",
            relocated ? "XeonV3TurboS3PeiReloc.ffs" : "XeonV3TurboS3Pei.ffs");
        using Stream? stream = typeof(TurboS3ResumeImageUpdater).Assembly.GetManifestResourceStream(name);
        if (stream is null || (stream.Length & 7) != 0 ||
            (!relocated && stream.Length > PadEnd - FileOffset - HeaderSize))
            return [];
        byte[] file = new byte[stream.Length];
        stream.ReadExactly(file);
        if (!UefiFfsFileParser.TryRead(file, 0, file.Length, byte.MaxValue, out FfsFileHeaderInfo header) ||
            header.Guid != FileGuid || header.Type != peim || header.Attributes != attributes ||
            header.State != FfsFileState.DataValid || header.Size != file.Length ||
            !TurboPowerLimitsProfile.TryRead(file, out _, out var limits) || limits != default)
            return [];
        int marker = file.AsSpan().IndexOf(Marker);
        return marker >= 0 && marker == file.AsSpan().LastIndexOf(Marker) &&
            marker + Marker.Length + UndervoltProfile.ByteSize <= file.Length ? file : [];
    }

    // Full prepared PEI volume digests, including the FIT and the non-erased tail of
    // the vendor's pad. A matching board name or an apparently empty gap is insufficient.
    internal sealed record Layout(int Pad, string Digest, int Volume, int End, bool Relocated = false,
        int Module = -1, int StoredLength = -1);
    private static readonly Layout[] Layouts =
    [
        new(0xEB3990, "1A39C2AD1137FA1DA6392B1A40E9E5BA54CB1846DAC52583319541C826B12E0C", Pei, PadEnd), // F8D PLUS
        new(0xEB1140, "A0550F2A788D8656307DA6897BEA8D581285020851D6E82D074D931E4F54B874", Pei, PadEnd), // 8DP V1.1
        new(0xEDE0E0, "EFC6DF1EBEEC9F800DB1B3FE724990BF7EE5A6094893DA2B2D1DED4B0F7412B6", Pei, PadEnd), // X10 X99
    ];

    // The fixed-slot PEIM is linked to run in place; the relocated one is placed at the
    // end of the discovered pad and moved by the dispatcher.
    private static byte[] TemplateFor(Layout layout) => layout.Relocated ? RelocatedTemplate : Template;
    private static int StoredLengthFor(Layout layout) =>
        layout.StoredLength >= 0 ? layout.StoredLength : TemplateFor(layout).Length;
    private static int ModuleOffset(Layout layout) =>
        layout.Module >= 0 ? layout.Module : layout.Relocated ? layout.End - RelocatedTemplate.Length : FileOffset;

    // The PEI volume that owns the fixed XIP slot. Its start differs between boards
    // (F8D: 0xDA0000, many others: 0xE00000), while the tail offsets are anchored to
    // the end of the flash and stay absolute. On some boards the slot volume ends
    // before the tail pad, so the volume is selected by the slot alone.
    private static int VolumeStart(BiosImage image)
    {
        FirmwareVolume? slotVolume = null;
        foreach (FirmwareVolume volume in image.Volumes)
        {
            if (!volume.HeaderChecksumValid || volume.Offset > FileOffset ||
                FileOffset >= volume.Offset + volume.Length)
                continue;
            if (volume.Offset + volume.Length >= PadEnd)
                return (int)volume.Offset;
            if (slotVolume is null || volume.Length < slotVolume.Length)
                slotVolume = volume;
        }
        return slotVolume is null ? Pei : (int)slotVolume.Offset;
    }

    public static TurboS3ResumeState Inspect(BiosImage image) => image.TurboS3Resume;

    // A customized unlock module differs from the template only inside the
    // profile block. The catalog cannot identify it, so compare the expanded
    // streams here before treating it as foreign.
    private static bool HasForeignUnlock(ReadOnlySpan<byte> data, BiosImage image)
    {
        if (!TurboBoostUnlockImageUpdater.HasForeignUnlockModule(image)) return false;
        UefiDriverInfo[] drivers = EmbeddedTurboDriver.AllDrivers(image)
            .Where(driver => driver.FileGuid == TurboBoostUnlockImageUpdater.FileGuid).ToArray();
        if (drivers.Length != 1) return true;
        UefiDriverInfo installed = drivers[0];
        if (installed.FileOffset < 0 || installed.FileOffset > data.Length - installed.FileSize) return true;
        return !UndervoltFfsProfile.TryRecognize(
            data.Slice((int)installed.FileOffset, installed.FileSize),
            TurboBoostUnlockImageUpdater.Driver.TemplateBytes, default, out _);
    }

    internal static TurboS3ResumeState Inspect(ReadOnlySpan<byte> data, BiosImage image)
    {
        bool present = data.IndexOf(FileGuid.ToByteArray()) != -1;
        TurboS3ResumeBlock block = Diagnose(data, image);
        return block switch
        {
            TurboS3ResumeBlock.Installed => TurboS3ResumeState.Installed,
            TurboS3ResumeBlock.None => TurboS3ResumeState.Available,
            TurboS3ResumeBlock.ModuleConflict => TurboS3ResumeState.Conflict,
            _ => present ? TurboS3ResumeState.Conflict : TurboS3ResumeState.Unsupported
        };
    }

    /// <summary>First condition that prevents installing or recognizing the S3 resume module.</summary>
    public static TurboS3ResumeBlock Diagnose(ReadOnlySpan<byte> data, BiosImage image, bool preferRelocated = false)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Kind != ImageKind.IntelSpiImage) return TurboS3ResumeBlock.NotIntelSpiImage;
        if (data.Length != ImageSize) return TurboS3ResumeBlock.SizeMismatch;
        int volumeStart = VolumeStart(image);
        ReadOnlySpan<byte> guid = FileGuid.ToByteArray();
        int offset = data.IndexOf(guid);
        bool present = offset != -1;
        if (present && data[(offset + 16)..].IndexOf(guid) >= 0 ||
            !present && data[volumeStart..].IndexOf(Marker) >= 0)
            return TurboS3ResumeBlock.ModuleConflict;

        UndervoltProfile profile = TurboBoostUnlockImageUpdater.InstalledUndervolt(image) ?? default;
        // A recognized previous DXE can be upgraded or removed together with its
        // matching PEIM. New PEIM installations still require the current DXE.
        bool supportedDriver = TurboBoostUnlockImageUpdater.IsInstalled(image) ||
            (present && IsPreviousDriver(data, image, profile));
        if (!HasOffsets(profile)) return TurboS3ResumeBlock.MissingProfile;
        if (!supportedDriver) return TurboS3ResumeBlock.MissingUnlockDriver;
        if (!TurboBoostSetupImageUpdater.IsPrepared(image)) return TurboS3ResumeBlock.SetupNotPrepared;
        if (!TurboBoostUnlockImageUpdater.HasS3ResumeProfile(image)) return TurboS3ResumeBlock.MissingS3Modules;
        if (HasForeignUnlock(data, image)) return TurboS3ResumeBlock.ForeignUnlock;
        if (!image.Volumes.Any(v => v.HeaderChecksumValid && v.Offset == volumeStart))
            return TurboS3ResumeBlock.PeiVolumeInvalid;
        if (Template.Length == 0) return TurboS3ResumeBlock.TemplateMissing;
        if (!present)
        {
            if (image.SleepSupport.State == PlatformSleepSupport.NotSupported)
                return TurboS3ResumeBlock.SleepNotSupported;
            return IdentifyLayout(data[volumeStart..], false, volumeStart, preferRelocated) is null
                ? TurboS3ResumeBlock.LayoutUnknown : TurboS3ResumeBlock.None;
        }
        return InstalledLayout(data[volumeStart..], profile, volumeStart, preferRelocated) is not null
            ? TurboS3ResumeBlock.Installed : TurboS3ResumeBlock.LayoutUnknown;
    }

    private static bool IsPreviousDriver(ReadOnlySpan<byte> data, BiosImage image, UndervoltProfile profile)
    {
        if (image.UefiDrivers.Drivers.Where(d => d.FileGuid == TurboBoostUnlockImageUpdater.FileGuid)
            .ToArray() is not [var driver] || !TurboBoostUnlockImageUpdater.Driver.IsAtSupportedLocation(image, driver) ||
            driver.FileOffset < 0 || driver.FileOffset > data.Length - driver.FileSize) return false;
        return UndervoltFfsProfile.TryRecognizePreviousFingerprint(
            data.Slice((int)driver.FileOffset, driver.FileSize), default, out var recognized) && recognized == profile;
    }

    public static async Task<BiosImage> SetEnabledFileAsync(string sourcePath, string destinationPath,
        string expectedSourceSha256, bool enabled, CancellationToken token = default, bool preferRelocated = false)
    {
        byte[] bytes = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(bytes, expectedSourceSha256, TurboCheckDriverReason.SourceChanged);
        BiosImage image = BiosImageLoader.Analyze(bytes, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        if (image.TurboS3Resume != (enabled ? TurboS3ResumeState.Available : TurboS3ResumeState.Installed))
            throw new InvalidDataException(TurboBoostUnlockImageUpdater.ModuleConflict);

        UndervoltProfile profile = TurboBoostUnlockImageUpdater.InstalledUndervolt(image)!.Value;
        Apply(bytes, image, enabled ? null : profile, enabled ? profile : default, preferRelocated,
            TurboBoostUnlockImageUpdater.InstalledPowerLimits(image));
        BiosImage result = BiosImageLoader.Analyze(bytes, Path.GetFullPath(destinationPath), token);
        BiosImageLoader.EnsureValidBiosImage(result);
        if (enabled)
        {
            if (result.TurboS3Resume != TurboS3ResumeState.Installed)
                throw new InvalidDataException(OperationError.S3StateUnstable);
        }
        else if (result.TurboS3Resume is TurboS3ResumeState.Installed or TurboS3ResumeState.Conflict)
        {
            throw new InvalidDataException(OperationError.S3StateUnstable);
        }
        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(result.FilePath, bytes, token);
        return result;
    }

    // Existing installations track changes to the DXE profile. With allowInstall, an available
    // module is embedded automatically when the platform supports sleep and the profile has offsets.
    internal static void Synchronize(BiosImage image, byte[] output, UndervoltProfile profile,
        bool allowInstall = false, bool preferRelocated = false, TurboPowerLimits powerLimits = default)
    {
        if (image.TurboS3Resume == TurboS3ResumeState.Installed)
        {
            Apply(output, image, TurboBoostUnlockImageUpdater.InstalledUndervolt(image)!.Value, profile,
                preferRelocated, powerLimits);
        }
        else if (allowInstall && image.TurboS3Resume == TurboS3ResumeState.Available &&
                 image.SleepSupport.State != PlatformSleepSupport.NotSupported && HasOffsets(profile))
        {
            Apply(output, image, null, profile, preferRelocated, powerLimits);
        }
    }

    private static bool HasOffsets(UndervoltProfile profile)
        => profile.Count is 1 or 2 or 4 && profile.HasOffsets;

    private static byte[] Customize(byte[] template, UndervoltProfile profile, TurboPowerLimits powerLimits)
    {
        byte[] file = template.ToArray();
        int marker = file.AsSpan().IndexOf(Marker);
        if (marker < 0)
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        profile.ToBytes().CopyTo(file, marker + Marker.Length);
        TurboPowerLimitsProfile.Write(file, powerLimits);
        if (!UefiFfsChecksum.TryRecalculate(file, HeaderSize))
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        return file;
    }

    private static readonly Guid VolumeTopFile = new("1ba0062e-c779-4582-8566-336ae8f78f09");

    // Derives the layout of an unrecognized board: the pad chain ends at the
    // volume top file, and the digest is of the restored (stock) volume.
    private static Layout? Discover(ReadOnlySpan<byte> volume, int volumeStart, bool relocated = false)
    {
        FirmwareVolume record = new(0, volume.Length, new Guid(volume.Slice(0x10, 16)), true);
        if (!UefiFfsVolumeScanner.TryReadFiles(volume, record, default, out _,
                out IReadOnlyList<UefiFfsFileLocation> files))
            return null;
        List<int> offsets = files.Select(file => file.Offset).ToList();
        List<Guid> guids = files.Select(file => file.Guid).ToList();
        List<byte> types = files.Select(file => file.Type).ToList();
        List<int> sizes = files.Select(file => file.Size).ToList();
        int top = guids.IndexOf(VolumeTopFile);
        if (top < 1) return null;
        int first = top - 1;
        while (first > 0 && (types[first] == 0xF0 || guids[first] == FileGuid)) --first;
        if (first + 1 >= top || types[first + 1] != 0xF0) return null;
        int pad = offsets[first + 1] + volumeStart;
        int end = offsets[top] + volumeStart;
        int module = FileOffset;
        int moduleLength = Template.Length;
        int storedLength = Template.Length;
        int ourFileIndex = guids.IndexOf(FileGuid);
        if (relocated)
        {
            int length = RelocatedTemplate.Length;
            if (length == 0) return null;
            moduleLength = length;
            if (ourFileIndex >= 0)
            {
                module = offsets[ourFileIndex] + volumeStart;
                moduleLength = sizes[ourFileIndex];
                storedLength = moduleLength;
                if (moduleLength < HeaderSize) return null;
            }
            else
            {
                // Choose the last erased run that can hold the module and its trailing pad
                // header. Everything between `pad` and the VTF is pad space or our own file,
                // so the trailing pad header cannot overlap a real file, and removal restores
                // exactly the erased bytes that were overwritten.
                module = -1;
                int runEnd = end - volumeStart;
                while (runEnd > 0)
                {
                    int index = runEnd - 1;
                    while (index >= 0 && volume[index] == byte.MaxValue) index--;
                    int runStart = index + 1;
                    if (runEnd - runStart >= length + HeaderSize)
                    {
                        int candidate = (runEnd - length - HeaderSize) & ~7;
                        if (candidate >= runStart && candidate >= pad - volumeStart + HeaderSize)
                        {
                            module = candidate + volumeStart;
                            break;
                        }
                    }
                    runEnd = runStart;
                    while (runEnd > 0 && volume[runEnd - 1] != byte.MaxValue) runEnd--;
                }
                if (module < 0) return null;
            }
            if (module < pad + HeaderSize || module + moduleLength + HeaderSize > end) return null;
        }
        else
        {
            if (FileOffset < pad || FileOffset >= end) return null;
            if (ourFileIndex >= 0)
            {
                storedLength = sizes[ourFileIndex];
                if (storedLength < HeaderSize || storedLength > Template.Length ||
                    FileOffset + storedLength + HeaderSize > end ||
                    FileOffset - volumeStart + storedLength + HeaderSize > volume.Length)
                    return null;
            }
            else if (FileOffset + Template.Length + HeaderSize > end)
            {
                return null;
            }
        }
        byte[] restored = volume.ToArray();
        PadHeader(end - pad).CopyTo(restored.AsSpan(pad - volumeStart));
        if (ourFileIndex >= 0)
        {
            if (relocated)
                restored.AsSpan(module - volumeStart, moduleLength + HeaderSize).Fill(0xFF);
            else
                restored.AsSpan(FileOffset - volumeStart, storedLength + HeaderSize).Fill(0xFF);
        }
        string digest = Convert.ToHexString(SHA256.HashData(restored));
        return new Layout(pad, digest, volumeStart, end, relocated, module, storedLength);
    }

    private static Layout? IdentifyLayout(ReadOnlySpan<byte> volume, bool installed, int volumeStart,
        bool preferRelocated = false)
    {
        ReadOnlySpan<byte> bounded = BoundedVolume(volume);
        if (preferRelocated)
        {
            // Test-only opt-in: exercise the relocatable PEIM on a board whose fixed slot is free.
            // Strictly no fallback, otherwise the legacy path would shadow the new placement.
            return Discover(bounded, volumeStart, relocated: true) is { } preferred &&
                (!installed || ModulePresent(bounded, preferred)) &&
                Matches(bounded, installed, preferred, checkPadHeader: false) ? preferred : null;
        }
        foreach (Layout layout in Layouts)
            if (layout.Volume == volumeStart && Matches(volume, installed, layout, checkPadHeader: true)) return layout;
        // Only the discovered path is bounded by the slot volume: the fixed layouts keep
        // digesting the span up to the end of the flash, as their digests were computed.
        Layout? relocated = Discover(bounded, volumeStart, relocated: true);
        // An installed module sits at exactly one of the two placements; prefer the
        // relocated one only when the fixed slot is not where the module lives.
        if (installed && relocated is { } placed &&
            ModuleOffset(placed) != FileOffset && ModulePresent(bounded, placed))
            return Matches(bounded, installed, placed, checkPadHeader: false) ? placed : null;
        if (Discover(bounded, volumeStart) is { } candidate &&
            Matches(bounded, installed, candidate, checkPadHeader: false))
            return candidate;
        return relocated is { } other && ModuleOffset(other) != FileOffset &&
            Matches(bounded, installed, other, checkPadHeader: false) ? other : null;
    }

    private static bool ModulePresent(ReadOnlySpan<byte> volume, Layout layout)
    {
        int module = ModuleOffset(layout);
        return module >= layout.Volume &&
            module <= layout.Volume + volume.Length - 16 &&
            volume.Slice(module - layout.Volume, 16).SequenceEqual(FileGuid.ToByteArray());
    }

    // The span handed in starts at the volume but may run to the end of the image, across
    // the next volume. Discover walks FFS files, so it must see exactly this volume.
    private static ReadOnlySpan<byte> BoundedVolume(ReadOnlySpan<byte> volume)
    {
        if (volume.Length < UefiFirmwareSpecification.FirmwareVolumeMinimumLengthBytes)
            return volume;
        ulong declared = BinaryPrimitives.ReadUInt64LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeLengthOffset..]);
        return declared >= UefiFirmwareSpecification.FirmwareVolumeMinimumLengthBytes &&
            declared <= (ulong)volume.Length ? volume[..(int)declared] : volume;
    }

    // Fixed layouts must already carry the prepared pad header; a discovered one
    // is normalized first, so its digest covers the state the installer creates.
    private static bool Matches(ReadOnlySpan<byte> volume, bool installed, Layout layout, bool checkPadHeader)
    {
        int module = ModuleOffset(layout);
        int storedLength = StoredLengthFor(layout);
        if (checkPadHeader && !volume.Slice(layout.Pad - layout.Volume, HeaderSize).SequenceEqual(
            PadHeader((installed ? module : layout.End) - layout.Pad))) return false;
        if (checkPadHeader && installed && !layout.Relocated)
        {
            int trailing = module + storedLength - layout.Volume;
            if (trailing < 0 || trailing > volume.Length - HeaderSize ||
                !volume.Slice(trailing, HeaderSize).SequenceEqual(
                    PadHeader(layout.End - (module + storedLength)))) return false;
        }
        byte[] candidate = volume.ToArray();
        if (installed || !checkPadHeader) RestorePad(candidate, layout);
        return Convert.ToHexString(SHA256.HashData(candidate)) == layout.Digest;
    }

    private static Layout? InstalledLayout(ReadOnlySpan<byte> volume, UndervoltProfile profile, int volumeStart,
        bool preferRelocated = false)
    {
        if (volume.Length < PadEnd - FileOffset + (FileOffset - volumeStart)) return null;
        ReadOnlySpan<byte> slot = volume.Slice(FileOffset - volumeStart, PadEnd - FileOffset);
        bool validFixed = UefiFfsFileParser.TryRead(slot, 0, slot.Length, byte.MaxValue, out FfsFileHeaderInfo header);
        if (validFixed && (RecognizesTemplate(slot[..header.Size], profile, Template) ||
            MatchesPreviousPeim(slot[..header.Size], profile)))
            return IdentifyLayout(volume, true, volumeStart, preferRelocated);
        // A smaller historical PEIM can be upgraded within its pad or removed even
        // when the current template no longer fits before the volume top file.
        ReadOnlySpan<byte> bounded = BoundedVolume(volume);
        if (validFixed &&
            header.Size < Template.Length && header.Size + HeaderSize <= Template.Length &&
            header.Size + HeaderSize <= slot.Length &&
            MatchesPreviousPeim(slot[..header.Size], profile) &&
            Discover(bounded, volumeStart) is { } historical &&
            historical.StoredLength == header.Size &&
            historical.Pad <= FileOffset - HeaderSize &&
            ((FileOffset - historical.Pad) & 7) == 0 &&
            historical.End >= FileOffset + header.Size + HeaderSize &&
            ((historical.End - (FileOffset + header.Size)) & 7) == 0 &&
            volume.Slice(historical.Pad - volumeStart).StartsWith(PadHeader(FileOffset - historical.Pad)) &&
            volume.Slice(FileOffset + header.Size - volumeStart, HeaderSize).SequenceEqual(
                PadHeader(historical.End - (FileOffset + header.Size))) &&
            Matches(bounded, true, historical, checkPadHeader: false))
        {
            return historical;
        }

        // Pad-placed relocatable PEIM: the module ends at the volume top file.
        if (Discover(bounded, volumeStart, relocated: true) is { } relocated)
        {
            int module = ModuleOffset(relocated);
            int moduleLength = RelocatedModuleLength(bounded, relocated);
            if (module >= volumeStart && moduleLength > 0 &&
                module <= volumeStart + volume.Length - moduleLength - HeaderSize &&
                RecognizesRelocatedTemplate(bounded.Slice(module - volumeStart, moduleLength), profile))
                return IdentifyLayout(volume, true, volumeStart, preferRelocated);
        }
        return null;
    }

    private static bool RecognizesRelocatedTemplate(ReadOnlySpan<byte> file, UndervoltProfile profile) =>
        RecognizesTemplate(file, profile, RelocatedTemplate) || MatchesPreviousRelocatedPeim(file, profile);

    private static bool RecognizesTemplate(ReadOnlySpan<byte> file, UndervoltProfile profile, byte[] template) =>
        file.Length == template.Length && TurboPowerLimitsProfile.TryRead(file, out _, out var limits) &&
        file.SequenceEqual(Customize(template, profile, limits));

    internal static bool MatchesPreviousPeim(ReadOnlySpan<byte> file, UndervoltProfile profile) =>
        MatchesNormalizedPreviousPeim(file, profile, isRelocated: false);

    internal static bool MatchesPreviousRelocatedPeim(ReadOnlySpan<byte> file, UndervoltProfile profile) =>
        MatchesNormalizedPreviousPeim(file, profile, isRelocated: true);

    private static bool MatchesNormalizedPreviousPeim(
        ReadOnlySpan<byte> file, UndervoltProfile profile, bool isRelocated)
    {
        if (!HasOffsets(profile) ||
            !UefiFfsFileParser.TryRead(file, 0, file.Length, byte.MaxValue, out FfsFileHeaderInfo header) ||
            header.Guid != FileGuid || header.Type != 0x06)
        {
            return false;
        }
        int marker = file.IndexOf(Marker);
        if (marker < 0 || marker != file.LastIndexOf(Marker) ||
            marker > file.Length - Marker.Length - UndervoltProfile.ByteSize)
        {
            return false;
        }
        int start = marker + Marker.Length;
        if (!file[start..].StartsWith(profile.ToBytes()))
        {
            return false;
        }
        byte[] normalized = file.ToArray();
        if (!UefiFfsChecksum.TryRecalculate(normalized, HeaderSize) ||
            !file[..HeaderSize].SequenceEqual(normalized.AsSpan(0, HeaderSize)))
        {
            return false;
        }
        normalized.AsSpan(start, UndervoltProfile.ByteSize).Clear();
        if (!UefiFfsChecksum.TryRecalculate(normalized, HeaderSize))
        {
            return false;
        }
        string hash = Convert.ToHexString(SHA256.HashData(normalized));
        return isRelocated
            ? hash is
                "39A1AD09A25F61B110D30767B813E41ACAA609EE3E34846727D884A5397C0A5B" or // 6024
                "34AF5AB3172B2B94CFE32E45E882FBFCB70C6E8C0F776A1DC884EFA8AF21A8DF" or // 6216
                "DACBBABC058AE167AB4B19017915603FA94ACD3B8BB21BB06EEB459A469C33D6" or // 6504
                "1475C6C2EF546AD82C7BF72D4E40D73156898A79202519983FDDA154B6C4283F" or // 7304
                "74E7ABB834BA347B2DA37FA37144B8E0D3F6668F6DECAA519171D7B7A161A546" or // 7368
                "45139AEB7B010178A59951BB7690473CBB08DB1F71510D222C4209C5B7CBC339" or // 7464
                "5F6503E8CB9FE42A4AF27767A13CE4A7C03E54191934FF43DB138F967A024154"    // 7464 (0.53)
            : hash is
                "D52E65EBEEF45C498FD022BD83F0CFD1ACF172CAD269A87B0708A936DECD8F42" or
                "A268AA70DAC16664828F6DE2536BE6F3132D8CA76E5B1D59C2D97A08F04EFA29" or
                "1EF9AEAC1D4663F66FA04DA6BA61A0D876077689E0287206EEBE61AB759D81FB" or // 6000
                "498F10CAA790A3D5CEB6716D50AA5062623EC69F45582A39DF419ACD89557A08" or // 6160
                "23FA7B6E74CF01650780BC64779BC4077F8DD4CFA1FB3E0D5745E00880F3572E" or // 6192
                "C5F87B86BCBA569BE4D04F889B6C5A2A2F3490213818CD36A403AF6160EC520F" or // 6480
                "42E36D34606AD01757DB7C3BE0181273F87D21A6F0AFF0E7E084A8C6FEB4D145" or // 7280
                "4CD3ECD61211211D707710BAD68BCA76A17D1DEF400AF630A59AA64D21F10AA5" or // 7312
                "7A857F55AAEAEAE859A6DDB408388F41B1604A306130CF3BF2AFFD68C98CDF15" or // 7408
                "DB77AABA1307186ACF56D25DB018427FB44F565BF2F8F4D6713D850AF87F4310";   // 7408 (0.53)
    }

    private static void Apply(Span<byte> bytes, BiosImage image, UndervoltProfile? installed, UndervoltProfile profile,
        bool preferRelocated, TurboPowerLimits powerLimits)
    {
        int volumeStart = VolumeStart(image);
        Layout layout = (installed is { } previous
                ? InstalledLayout(bytes[volumeStart..], previous, volumeStart, preferRelocated)
                : IdentifyLayout(bytes[volumeStart..], false, volumeStart, preferRelocated))
            ?? throw new InvalidDataException(TurboBoostUnlockImageUpdater.ModuleConflict);
        Apply(bytes, layout, profile, powerLimits);
    }

    // Works on a copy and publishes it only after the result re-identifies as the same layout.
    internal static void Apply(Span<byte> bytes, Layout layout, UndervoltProfile profile,
        TurboPowerLimits powerLimits = default)
    {
        byte[] candidate = bytes.ToArray();
        Span<byte> volume = candidate.AsSpan(layout.Volume);
        bool enable = HasOffsets(profile);
        Layout target = layout;
        if (enable && layout.Relocated &&
            RelocatedModuleLength(volume, layout) != RelocatedTemplate.Length)
        {
            // Remove the recognized previous relocated template and place the current one.
            RestorePad(volume, layout);
            target = IdentifyLayout(volume, false, layout.Volume, preferRelocated: true)
                ?? throw new InvalidDataException(OperationError.S3LayoutUnstable);
        }
        if (enable)
        {
            if (target.Relocated)
            {
                int module = ModuleOffset(target);
                PadHeader(module - target.Pad).CopyTo(candidate.AsSpan(target.Pad));
                Customize(RelocatedTemplate, profile, powerLimits).CopyTo(candidate.AsSpan(module));
                PadHeader(target.End - (module + RelocatedTemplate.Length)).CopyTo(
                    candidate.AsSpan(module + RelocatedTemplate.Length));
            }
            else
            {
                int storedLength = StoredLengthFor(target);
                ReadOnlySpan<byte> bounded = BoundedVolume(volume);
                int relative = FileOffset - target.Volume;
                int growthStart = relative + storedLength + HeaderSize;
                int growthEnd = relative + Template.Length + HeaderSize;
                if (target.End < RightPad + HeaderSize || ((target.End - RightPad) & 7) != 0 ||
                    target.End - RightPad >= ImageSize || growthStart < 0 || growthEnd < growthStart ||
                    growthEnd > bounded.Length ||
                    bounded[growthStart..growthEnd].IndexOfAnyExcept(byte.MaxValue) >= 0)
                    throw new InvalidDataException(OperationError.S3LayoutUnstable);
                PadHeader(FileOffset - target.Pad).CopyTo(candidate.AsSpan(target.Pad));
                Customize(Template, profile, powerLimits).CopyTo(candidate.AsSpan(FileOffset));
                PadHeader(target.End - RightPad).CopyTo(candidate.AsSpan(RightPad));
            }
        }
        else RestorePad(volume, target);
        if (enable)
        {
            Layout? verified = IdentifyLayout(volume, true, target.Volume);
            if (verified is null ||
                verified.Volume != target.Volume || verified.Pad != target.Pad ||
                verified.End != target.End || verified.Relocated != target.Relocated ||
                ModuleOffset(verified) != ModuleOffset(target) || verified.Digest != target.Digest ||
                StoredLengthFor(verified) != TemplateFor(verified).Length)
                throw new InvalidDataException(OperationError.S3LayoutUnstable);
        }
        else if (!Matches(BoundedVolume(volume), false, target, checkPadHeader: false))
        {
            throw new InvalidDataException(OperationError.S3LayoutUnstable);
        }
        candidate.CopyTo(bytes);
    }

    private static int RelocatedModuleLength(ReadOnlySpan<byte> volume, Layout layout)
    {
        if (!layout.Relocated || layout.Module < layout.Volume) return RelocatedTemplate.Length;
        int offset = layout.Module - layout.Volume;
        if (offset > volume.Length - HeaderSize) return RelocatedTemplate.Length;
        int size = volume[offset + AmiSecureBootSpecification.FfsSizeOffset] |
            volume[offset + AmiSecureBootSpecification.FfsSizeOffset + 1] << 8 |
            volume[offset + AmiSecureBootSpecification.FfsSizeOffset + 2] << 16;
        return size >= HeaderSize && size <= volume.Length - offset - HeaderSize
            ? size : RelocatedTemplate.Length;
    }

    private static void RestorePad(Span<byte> volume, Layout layout)
    {
        PadHeader(layout.End - layout.Pad).CopyTo(volume[(layout.Pad - layout.Volume)..]);
        if (layout.Relocated)
            volume.Slice(ModuleOffset(layout) - layout.Volume,
                RelocatedModuleLength(volume, layout) + HeaderSize).Fill(byte.MaxValue);
        else
            volume.Slice(FileOffset - layout.Volume, StoredLengthFor(layout) + HeaderSize).Fill(byte.MaxValue);
    }

    internal static byte[] PadHeader(int length)
    {
        if (length < HeaderSize || length >= ImageSize || (length & 7) != 0)
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        byte[] header = new byte[HeaderSize];
        header.AsSpan(0, 16).Fill(byte.MaxValue);
        header[AmiSecureBootSpecification.FfsTypeOffset] = UefiPiCode.FfsPad;
        // The FFS size is a 24-bit field; the state byte follows it.
        header[AmiSecureBootSpecification.FfsSizeOffset] = (byte)length;
        header[AmiSecureBootSpecification.FfsSizeOffset + 1] = (byte)(length >> 8);
        header[AmiSecureBootSpecification.FfsSizeOffset + 2] = (byte)(length >> 16);
        header[AmiSecureBootSpecification.FfsStateOffset] = 0xF8;
        if (!UefiFfsChecksum.TryRecalculate(header, HeaderSize))
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        return header;
    }
}
