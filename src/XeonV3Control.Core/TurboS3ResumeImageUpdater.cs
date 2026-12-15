using System.Security.Cryptography;

namespace XeonV3Control.Core;

public enum TurboS3ResumeState { Unsupported, Available, Installed, Conflict }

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
    private static byte[] Template => Resource.Value;
    private static ReadOnlySpan<byte> Marker => "SLIMRG_S3_UV01\0\0"u8;
    private static int RightPad => FileOffset + Template.Length;

    // Unlike a DXE driver, this PEIM is linked to a fixed address and a single erase polarity.
    private static byte[] LoadTemplate()
    {
        const byte peim = 0x06, fixedWithChecksum = 0x44;
        string name = EmbeddedResourceNames.File("Firmware.TurboUnlock", "XeonV3TurboS3Pei.ffs");
        using Stream? stream = typeof(TurboS3ResumeImageUpdater).Assembly.GetManifestResourceStream(name);
        if (stream is null || stream.Length > PadEnd - FileOffset - HeaderSize || (stream.Length & 7) != 0)
            return [];
        byte[] file = new byte[stream.Length];
        stream.ReadExactly(file);
        if (!UefiFfsFileParser.TryRead(file, 0, file.Length, byte.MaxValue, out FfsFileHeaderInfo header) ||
            header.Guid != FileGuid || header.Type != peim || header.Attributes != fixedWithChecksum ||
            header.State != FfsFileState.DataValid || header.Size != file.Length)
            return [];
        int marker = file.AsSpan().IndexOf(Marker);
        return marker >= 0 && marker == file.AsSpan().LastIndexOf(Marker) &&
            marker + Marker.Length + UndervoltProfile.ByteSize <= file.Length ? file : [];
    }

    // Full prepared PEI volume digests, including the FIT and the non-erased tail of
    // the vendor's pad. A matching board name or an apparently empty gap is insufficient.
    internal sealed record Layout(int Pad, string Digest);
    private static readonly Layout[] Layouts =
    [
        new(0xEB3990, "1A39C2AD1137FA1DA6392B1A40E9E5BA54CB1846DAC52583319541C826B12E0C"), // F8D PLUS
        new(0xEB1140, "A0550F2A788D8656307DA6897BEA8D581285020851D6E82D074D931E4F54B874"), // 8DP V1.1
        new(0xEDE0E0, "EFC6DF1EBEEC9F800DB1B3FE724990BF7EE5A6094893DA2B2D1DED4B0F7412B6"), // X10 X99
    ];

    public static TurboS3ResumeState Inspect(BiosImage image) => image.TurboS3Resume;

    internal static TurboS3ResumeState Inspect(ReadOnlySpan<byte> data, BiosImage image)
    {
        if (data.Length != ImageSize || image.Kind != ImageKind.IntelSpiImage)
            return TurboS3ResumeState.Unsupported;
        ReadOnlySpan<byte> guid = FileGuid.ToByteArray();
        int offset = data.IndexOf(guid);
        bool present = offset != -1;
        if (present && (offset != FileOffset || data[(offset + 16)..].IndexOf(guid) >= 0) ||
            !present && data[Pei..].IndexOf(Marker) >= 0)
            return TurboS3ResumeState.Conflict;

        UndervoltProfile profile = TurboBoostUnlockImageUpdater.InstalledUndervolt(image) ?? default;
        if (!HasOffsets(profile) || !TurboBoostUnlockImageUpdater.IsInstalled(image) ||
            !TurboBoostSetupImageUpdater.IsPrepared(image) || !TurboBoostUnlockImageUpdater.HasS3ResumeProfile(image) ||
            TurboBoostUnlockImageUpdater.HasForeignUnlockModule(image) ||
            !image.Volumes.Any(v => v.Offset == Pei && v.Length == ImageSize - Pei && v.HeaderChecksumValid) ||
            Template.Length == 0)
            return present ? TurboS3ResumeState.Conflict : TurboS3ResumeState.Unsupported;

        if (!present) return IdentifyLayout(data[Pei..], false) is null
            ? TurboS3ResumeState.Unsupported : TurboS3ResumeState.Available;
        return IdentifyLayout(data[Pei..], true) is not null &&
            data.Slice(FileOffset, Template.Length).SequenceEqual(Customize(profile))
            ? TurboS3ResumeState.Installed : TurboS3ResumeState.Conflict;
    }

    public static async Task<BiosImage> SetEnabledFileAsync(string sourcePath, string destinationPath,
        string expectedSourceSha256, bool enabled, CancellationToken token = default)
    {
        byte[] bytes = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(bytes, expectedSourceSha256, TurboCheckDriverReason.SourceChanged);
        BiosImage image = BiosImageLoader.Analyze(bytes, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        if (image.TurboS3Resume != (enabled ? TurboS3ResumeState.Available : TurboS3ResumeState.Installed))
            throw new InvalidDataException(TurboBoostUnlockImageUpdater.ModuleConflict);

        UndervoltProfile profile = TurboBoostUnlockImageUpdater.InstalledUndervolt(image)!.Value;
        Apply(bytes, !enabled, enabled ? profile : default);
        BiosImage result = BiosImageLoader.Analyze(bytes, Path.GetFullPath(destinationPath), token);
        BiosImageLoader.EnsureValidBiosImage(result);
        if (result.TurboS3Resume != (enabled ? TurboS3ResumeState.Installed : TurboS3ResumeState.Available))
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(result.FilePath, bytes, token);
        return result;
    }

    // Existing installations track changes to the DXE profile. Never install implicitly.
    internal static void Synchronize(BiosImage image, byte[] output, UndervoltProfile profile)
    {
        if (image.TurboS3Resume == TurboS3ResumeState.Installed) Apply(output, true, profile);
    }

    private static bool HasOffsets(UndervoltProfile profile)
    {
        if (!profile.IsValid || profile.Count is not (1 or 2 or 4)) return false;
        for (int i = 0; i < profile.Count; ++i)
            if (profile.Entry(i) is not { CoreMv: 0, CacheMv: 0 }) return true;
        return false;
    }

    private static byte[] Customize(UndervoltProfile profile)
    {
        byte[] file = Template.ToArray();
        int marker = file.AsSpan().IndexOf(Marker);
        if (marker < 0)
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        profile.ToBytes().CopyTo(file, marker + Marker.Length);
        if (!UefiFfsChecksum.TryRecalculate(file, HeaderSize))
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        return file;
    }

    private static Layout? IdentifyLayout(ReadOnlySpan<byte> volume, bool installed)
    {
        foreach (Layout layout in Layouts)
        {
            if (!volume.Slice(layout.Pad - Pei, HeaderSize).SequenceEqual(
                PadHeader((installed ? FileOffset : PadEnd) - layout.Pad))) continue;
            if (installed)
            {
                if (!volume.Slice(RightPad - Pei, HeaderSize).SequenceEqual(PadHeader(PadEnd - RightPad))) continue;
                byte[] original = volume.ToArray();
                RestorePad(original, layout);
                if (Convert.ToHexString(SHA256.HashData(original)) == layout.Digest) return layout;
            }
            else if (Convert.ToHexString(SHA256.HashData(volume)) == layout.Digest) return layout;
        }
        return null;
    }

    private static void Apply(Span<byte> bytes, bool installed, UndervoltProfile profile)
    {
        Layout layout = IdentifyLayout(bytes[Pei..], installed)
            ?? throw new InvalidDataException(TurboBoostUnlockImageUpdater.ModuleConflict);
        Apply(bytes, layout, profile);
    }

    // Works on a copy and publishes it only after the result re-identifies as the same layout.
    internal static void Apply(Span<byte> bytes, Layout layout, UndervoltProfile profile)
    {
        byte[] candidate = bytes.ToArray();
        Span<byte> volume = candidate.AsSpan(Pei);
        bool enable = HasOffsets(profile);
        if (enable)
        {
            PadHeader(FileOffset - layout.Pad).CopyTo(candidate.AsSpan(layout.Pad));
            Customize(profile).CopyTo(candidate.AsSpan(FileOffset));
            PadHeader(PadEnd - RightPad).CopyTo(candidate.AsSpan(RightPad));
        }
        else RestorePad(volume, layout);
        if (IdentifyLayout(volume, enable) != layout)
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        candidate.CopyTo(bytes);
    }

    private static void RestorePad(Span<byte> volume, Layout layout)
    {
        PadHeader(PadEnd - layout.Pad).CopyTo(volume[(layout.Pad - Pei)..]);
        volume.Slice(FileOffset - Pei, Template.Length + HeaderSize).Fill(byte.MaxValue);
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
