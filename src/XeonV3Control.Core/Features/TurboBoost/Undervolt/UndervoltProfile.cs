using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace XeonV3Control.Core;

public readonly record struct UndervoltPackage(uint Id, int CoreMv, int CacheMv, int SaMv = 0)
{
    public const int DomainCount = 3;
    [JsonIgnore]
    public bool HasOffsets => CoreMv != 0 || CacheMv != 0 || SaMv != 0;
    public const int MinimumCoreMv = -120;
    public const int MaximumCoreMv = 120;
    public const int MinimumCacheMv = -150;
    public const int MaximumCacheMv = 150;
    public const int MinimumSaMv = -60;
    public const int MaximumSaMv = 60;
    public static int MinimumOffset(int domain) => domain switch
    {
        0 => MinimumCoreMv, 1 => MinimumCacheMv, 2 => MinimumSaMv, _ => throw new ArgumentOutOfRangeException(nameof(domain))
    };
    public static int MaximumOffset(int domain) => domain switch
    {
        0 => MaximumCoreMv, 1 => MaximumCacheMv, 2 => MaximumSaMv, _ => throw new ArgumentOutOfRangeException(nameof(domain))
    };
    public static bool IsValidOffset(int domain, int mv) => domain switch
    {
        0 => mv is >= MinimumCoreMv and <= MaximumCoreMv,
        1 => mv is >= MinimumCacheMv and <= MaximumCacheMv,
        2 => mv is >= MinimumSaMv and <= MaximumSaMv,
        _ => throw new ArgumentOutOfRangeException(nameof(domain))
    };
    public bool IsValid => CoreMv is >= MinimumCoreMv and <= MaximumCoreMv &&
        CacheMv is >= MinimumCacheMv and <= MaximumCacheMv &&
        SaMv is >= MinimumSaMv and <= MaximumSaMv;
    public int Offset(int domain) => domain switch { 0 => CoreMv, 1 => CacheMv, 2 => SaMv, _ => throw new ArgumentOutOfRangeException(nameof(domain)) };
    public UndervoltPackage WithOffset(int domain, int mv) => domain switch
    {
        0 => this with { CoreMv = mv }, 1 => this with { CacheMv = mv }, 2 => this with { SaMv = mv },
        _ => throw new ArgumentOutOfRangeException(nameof(domain))
    };
}

/// <summary>Fixed-size image profile with package-specific offsets or one profile shared by all packages.</summary>
public readonly record struct UndervoltProfile(int Count, UndervoltPackage P0, UndervoltPackage P1, UndervoltPackage P2, UndervoltPackage P3)
{
    private const uint AllPackageIds = uint.MaxValue;
    public static UndervoltProfile Disabled => default;
    public const int ByteSize = 68;
    public const uint OffsetMask = 0xFFE00000;
    public bool Enabled => Count > 0;
    [JsonIgnore]
    public bool AppliesToAllPackages => Count == 1 && P0.Id == AllPackageIds;
    [JsonIgnore]
    public bool HasOffsets => IsValid && (P0.HasOffsets || P1.HasOffsets || P2.HasOffsets || P3.HasOffsets);
    public UndervoltPackage Entry(int index) => index switch
    { 0 => P0, 1 => P1, 2 => P2, 3 => P3, _ => throw new ArgumentOutOfRangeException(nameof(index)) };
    public UndervoltProfile WithEntry(int index, UndervoltPackage value) => index switch
    { 0 => this with { P0 = value }, 1 => this with { P1 = value }, 2 => this with { P2 = value }, 3 => this with { P3 = value },
      _ => throw new ArgumentOutOfRangeException(nameof(index)) };
    public UndervoltProfile WithOffset(int index, int domain, int mv) => WithEntry(index, Entry(index).WithOffset(domain, mv));
    public bool IsValid
    {
        get
        {
            if (Count is < 0 or > 4) return false;
            for (int i = 0; i < 4; i++)
            {
                var p = Entry(i);
                if (i >= Count) { if (p != default) return false; }
                else if (!p.IsValid || (p.Id == AllPackageIds && !AppliesToAllPackages) ||
                    (i > 0 && Entry(i-1).Id >= p.Id)) return false;
            }
            return true;
        }
    }
    public static UndervoltProfile Create(IEnumerable<UndervoltPackage> packages)
    {
        var entries = packages.OrderBy(p => p.Id).ToArray();
        if (entries.Length is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(packages));
        var profile = new UndervoltProfile(entries.Length, default, default, default, default);
        for (int i = 0; i < entries.Length; i++) profile = profile.WithEntry(i, entries[i]);
        if (!profile.IsValid) throw new ArgumentException("Invalid voltage profile.", nameof(packages));
        return profile;
    }
    public static UndervoltProfile CreateManual(UndervoltProfile? existing, int coreMv, int cacheMv, int saMv)
    {
        if (coreMv == 0 && cacheMv == 0 && saMv == 0) return Disabled;
        return existing is { Enabled: true } layout
            ? Create(Enumerable.Range(0, layout.Count)
                .Select(index => new UndervoltPackage(layout.Entry(index).Id, coreMv, cacheMv, saMv)))
            : Create([new UndervoltPackage(AllPackageIds, coreMv, cacheMv, saMv)]);
    }
    public byte[] ToBytes()
    {
        if (!IsValid) throw new InvalidDataException("Invalid voltage profile.");
        byte[] bytes = new byte[ByteSize];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, Count);
        for (int i = 0; i < 4; i++)
        {
            var p = Entry(i); var span = bytes.AsSpan(4 + i*16);
            BinaryPrimitives.WriteUInt32LittleEndian(span, p.Id);
            BinaryPrimitives.WriteInt32LittleEndian(span[4..], p.CoreMv);
            BinaryPrimitives.WriteInt32LittleEndian(span[8..], p.CacheMv);
            // The final 4 bytes of each entry carry the SA offset.
            BinaryPrimitives.WriteInt32LittleEndian(span[12..], p.SaMv);
        }
        return bytes;
    }
    public static bool TryParse(ReadOnlySpan<byte> bytes, out UndervoltProfile profile) =>
        TryParse(bytes, out profile, legacy: false);

    internal static bool TryParse(ReadOnlySpan<byte> bytes, out UndervoltProfile profile, bool legacy)
    {
        profile = default;
        if (bytes.Length != ByteSize) return false;
        var p = new UndervoltProfile(BinaryPrimitives.ReadInt32LittleEndian(bytes), default, default, default, default);
        for (int i = 0; i < 4; i++)
        {
            var s = bytes[(4+i*16)..];
            int sa = BinaryPrimitives.ReadInt32LittleEndian(s[12..]);
            // SA offset: -60..+60 mV (0 = leave unchanged).
            if (!UndervoltPackage.IsValidOffset(2, sa)) return false;
            p = p.WithEntry(i, new(BinaryPrimitives.ReadUInt32LittleEndian(s), BinaryPrimitives.ReadInt32LittleEndian(s[4..]),
                BinaryPrimitives.ReadInt32LittleEndian(s[8..]), sa));
        }
        if (!p.IsValid) return false;
        profile = p; return true;
    }
    public static uint EncodeOffset(int mv)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mv, UndervoltPackage.MinimumCacheMv);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(mv, UndervoltPackage.MaximumCacheMv);
        int ticks = (mv * 1024 + (mv >= 0 ? 500 : -500)) / 1000;
        return ((uint)ticks & 0x7FFu) << 21;
    }
    public static double DecodeOffset(uint payload)
    {
        int ticks = (int)(payload >> 21);
        if ((ticks & 0x400) != 0) ticks -= 2048;
        return ticks * 1000.0 / 1024;
    }
}

/// <summary>Fixed VCCIN setpoint used by Bug FIVR, in 1/1024 V units (code / 1024 = volts).</summary>
public static class UndervoltVccin
{
    public const uint Minimum = 0x667;  // 1.600 V
    public const uint Maximum = 0x867;  // 2.100 V
    public const uint ManualSetpoint = 0x73F; // Existing 1.81 V manual Bug FIVR preset
    public const uint Default = 0x74D;   // 1.825 V, platform default setpoint
    public static double ToVolts(uint code) => code / 1024.0;
    public static uint FromVolts(double volts) => (uint)Math.Round(volts * 1024);
}

public readonly record struct TurboBootAppearance(bool Compact, byte Seconds)
{
    public static TurboBootAppearance Default => new(false, 10);
    public bool IsValid => Seconds is 0 or 2 or 5 or 10;

    internal static bool TryRead(byte mode, byte seconds, out TurboBootAppearance appearance)
    {
        appearance = new(mode == 1, seconds);
        return mode <= 1 && appearance.IsValid;
    }
}

internal static class UndervoltFfsProfile
{
    private static ReadOnlySpan<byte> Magic => "SLIMRG_UV_CFG03\0"u8;
    // Normalized fingerprint of the stock v.24 FFS before the removed options became reserved.
    private static ReadOnlySpan<byte> V24Fingerprint =>
        [0x6A, 0xC7, 0x37, 0xE3, 0x6B, 0x43, 0x2A, 0x8F, 0xB2, 0x34, 0x49, 0x76, 0x8A, 0x32, 0xAE, 0x39,
         0x43, 0xDC, 0x30, 0x5E, 0x74, 0x38, 0xA7, 0x2D, 0x2F, 0x94, 0x8A, 0x64, 0x0B, 0x2A, 0xBD, 0x64];
    private static ReadOnlySpan<byte> V25Fingerprint =>
        [0xF9, 0xDF, 0x99, 0xA9, 0x2A, 0xE8, 0x3B, 0x2B, 0xD1, 0x2D, 0xD3, 0x8C, 0x60, 0x5B, 0x28, 0xA2,
         0xEC, 0xA4, 0x9A, 0x9B, 0xE1, 0xC5, 0xDA, 0x04, 0x92, 0xB1, 0x3B, 0xED, 0xA3, 0x48, 0x0A, 0x8C];
    // v.28 may already carry the Bug FIVR flag and setpoint, so its reserved words are not required clear.
    private static ReadOnlySpan<byte> V28Fingerprint =>
        [0x98, 0x97, 0x0C, 0x50, 0x9D, 0xB2, 0x26, 0xD1, 0xE6, 0x0B, 0xCB, 0x4D, 0x55, 0x79, 0xCF, 0xEE,
         0xC5, 0x90, 0x8E, 0xF0, 0x51, 0xBE, 0xDA, 0x91, 0xE0, 0xA4, 0x39, 0x0E, 0x7F, 0xC1, 0xAB, 0x47];
    private static ReadOnlySpan<byte> V31Fingerprint =>
        [0xA5, 0x02, 0xA1, 0x14, 0x4B, 0xAA, 0x7E, 0x63, 0xCD, 0x99, 0x88, 0x07, 0x3D, 0x03, 0xAB, 0x53,
         0x13, 0x63, 0x03, 0xDF, 0x03, 0xA9, 0x68, 0x19, 0xC7, 0x0D, 0x0A, 0x91, 0x2A, 0x7D, 0x7A, 0xB6];
    private static ReadOnlySpan<byte> V32Fingerprint =>
        [0x38, 0xA8, 0x76, 0x08, 0x0D, 0x0F, 0x1E, 0x1D, 0x6C, 0xD6, 0xB9, 0x46, 0xF9, 0x27, 0xDE, 0xC2,
         0x37, 0xD2, 0x56, 0xD0, 0x6B, 0xF2, 0x32, 0xF7, 0x24, 0x1D, 0x71, 0xA0, 0x1D, 0x58, 0x91, 0x62];
    private static ReadOnlySpan<byte> AppearanceMagic => "SLIMRG_DISPLAY1\0"u8;
    private static ReadOnlySpan<byte> PolicyMagic => "SLIMRG_POLICY01\0"u8;
    private static int PolicyOffset(ReadOnlySpan<byte> stream)
    {
        int marker = stream.IndexOf(PolicyMagic);
        int offset = marker + PolicyMagic.Length;
        return marker >= 0 && offset + 2 <= stream.Length && stream[offset..].IndexOf(PolicyMagic) < 0
            ? offset : -1;
    }

    // The prepared ACPI T-States / Power Technology policy is carried in the driver image.
    private static bool NormalizePolicy(Span<byte> stream, int offset,
        out (byte TStates, byte PowerTechnology) policy)
    {
        policy = (stream[offset], stream[offset + 1]);
        if (policy.TStates > 2 || policy.PowerTechnology > 3) return false;
        stream.Slice(offset, 2).Clear();
        return true;
    }

    private static int AppearanceOffset(ReadOnlySpan<byte> stream)
    {
        int marker = stream.IndexOf(AppearanceMagic);
        int offset = marker + AppearanceMagic.Length;
        return marker >= 0 && offset <= stream.Length - 2 && stream[offset..].IndexOf(AppearanceMagic) < 0
            ? offset : -1;
    }

    // Only the two validated bytes following the unique marker may vary in a recognized driver.
    private static bool NormalizeAppearance(Span<byte> stream, int offset, out TurboBootAppearance appearance)
    {
        if (!TurboBootAppearance.TryRead(stream[offset], stream[offset + 1], out appearance)) return false;
        stream[offset] = 0;
        stream[offset + 1] = TurboBootAppearance.Default.Seconds;
        return true;
    }

    internal const int ConfigSize = UndervoltProfile.ByteSize + 8;
    private static int ConfigOffset(ReadOnlySpan<byte> stream)
    {
        int offset = stream.IndexOf(Magic);
        return offset >= 0 && offset + 16 + ConfigSize <= stream.Length && stream[(offset + 16)..].IndexOf(Magic) < 0
            ? offset + 16 : -1;
    }
    private static bool TryExpand(ReadOnlySpan<byte> ffs, CancellationToken token, out byte[] expanded,
        out int guidedOffset, out int guidedDataOffset)
    {
        expanded = []; guidedOffset = guidedDataOffset = 0;
        // The known templates are small and contain just DEPEX and a final LZMA section.
        return ffs.Length is >= 64 and <= 65536 &&
            AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(ffs, token, out expanded,
                out guidedOffset, out int size, out guidedDataOffset) && guidedOffset + size == ffs.Length;
    }
    internal static byte[] Customize(byte[] template, UndervoltProfile profile, CancellationToken token) =>
        Customize(template, profile, false, 0, token);
    internal static byte[] Customize(byte[] template, UndervoltProfile profile, bool powerCut, uint vccin,
        CancellationToken token, TurboBootAppearance? appearance = null, byte tStates = 0, byte powerTechnology = 0,
        TurboPowerLimits powerLimits = default)
    {
        token.ThrowIfCancellationRequested();
        TurboBootAppearance display = appearance ?? TurboBootAppearance.Default;
        if (!display.IsValid) throw new ArgumentOutOfRangeException(nameof(appearance));
        if (!profile.IsValid) throw new ArgumentOutOfRangeException(nameof(profile));
        if (!powerCut && vccin != 0) throw new ArgumentOutOfRangeException(nameof(vccin));
        if (powerCut && vccin is < UndervoltVccin.Minimum or > UndervoltVccin.Maximum)
            throw new ArgumentOutOfRangeException(nameof(vccin));
        if (tStates > 2) throw new ArgumentOutOfRangeException(nameof(tStates));
        if (powerTechnology > 3) throw new ArgumentOutOfRangeException(nameof(powerTechnology));
        if (!powerLimits.IsCompletePair) throw new ArgumentOutOfRangeException(nameof(powerLimits));
        if (!profile.Enabled && !powerCut && display == TurboBootAppearance.Default &&
            tStates == 0 && powerTechnology == 0 && powerLimits == default) return template;
        if (!TryExpand(template, token, out byte[] expanded, out _, out _))
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        int offset = ConfigOffset(expanded);
        if (offset < 0 || !expanded.AsSpan(offset, ConfigSize).SequenceEqual(new byte[ConfigSize]))
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        int policy = PolicyOffset(expanded);
        if ((tStates != 0 || powerTechnology != 0) &&
            (policy < 0 || expanded[policy] != 0 || expanded[policy + 1] != 0))
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        if (display != TurboBootAppearance.Default)
        {
            int index = AppearanceOffset(expanded);
            if (index < 0 || expanded[index] != 0 || expanded[index + 1] != TurboBootAppearance.Default.Seconds)
                throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
            expanded[index] = display.Compact ? (byte)1 : (byte)0;
            expanded[index + 1] = display.Seconds;
        }
        profile.ToBytes().CopyTo(expanded, offset);
        BinaryPrimitives.WriteUInt32LittleEndian(expanded.AsSpan(offset + UndervoltProfile.ByteSize), powerCut ? 1u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(expanded.AsSpan(offset + UndervoltProfile.ByteSize + 4), vccin);
        if (policy >= 0)
        {
            expanded[policy] = tStates;
            expanded[policy + 1] = powerTechnology;
        }
        if (powerLimits != default) TurboPowerLimitsProfile.Write(expanded, powerLimits);
        byte[] result = AmiLzmaFfsEditor.RepackFinalGuidedSection(template, expanded, token);
        if (!TryRecognize(result, template, token, out UndervoltProfile actual, out bool actualCut, out uint actualVccin,
                out TurboBootAppearance actualDisplay, out var actualPolicy, out var actualPowerLimits) ||
            actualDisplay != display || actualPowerLimits != powerLimits ||
            actualPolicy != (tStates, powerTechnology) || actual != profile || actualCut != powerCut || actualVccin != vccin)
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        return result;
    }
    internal static bool TryRecognize(ReadOnlySpan<byte> candidate, byte[] template, CancellationToken token,
        out UndervoltProfile profile, bool allowLegacyOptions = false, bool legacySystemAgent = false) =>
        TryRecognize(candidate, template, token, out profile, out _, out _, out _, allowLegacyOptions, legacySystemAgent);
    internal static bool TryRecognize(ReadOnlySpan<byte> candidate, byte[] template, CancellationToken token,
        out UndervoltProfile profile, out bool powerCut, out uint vccin, out TurboBootAppearance appearance,
        bool allowLegacyOptions = false, bool legacySystemAgent = false) =>
        TryRecognize(candidate, template, token, out profile, out powerCut, out vccin, out appearance,
            out _, allowLegacyOptions, legacySystemAgent);

    internal static bool TryRecognize(ReadOnlySpan<byte> candidate, byte[] template, CancellationToken token,
        out UndervoltProfile profile, out bool powerCut, out uint vccin, out TurboBootAppearance appearance,
        out (byte TStates, byte PowerTechnology) policy,
        bool allowLegacyOptions = false, bool legacySystemAgent = false) =>
        TryRecognize(candidate, template, token, out profile, out powerCut, out vccin, out appearance,
            out policy, out _, allowLegacyOptions, legacySystemAgent);

    internal static bool TryRecognize(ReadOnlySpan<byte> candidate, byte[] template, CancellationToken token,
        out UndervoltProfile profile, out bool powerCut, out uint vccin, out TurboBootAppearance appearance,
        out (byte TStates, byte PowerTechnology) policy, out TurboPowerLimits powerLimits,
        bool allowLegacyOptions = false, bool legacySystemAgent = false)
    {
        policy = default;
        powerLimits = default;
        profile = default; powerCut = false; vccin = 0;
        appearance = TurboBootAppearance.Default;
        if (!TryExpand(candidate, token, out byte[] actual, out int offset, out int dataOffset) ||
            !TryExpand(template, token, out byte[] expected, out int expectedOffset, out int expectedDataOffset) ||
            offset != expectedOffset || dataOffset != expectedDataOffset || actual.Length != expected.Length ||
            !candidate[..16].SequenceEqual(template.AsSpan(0, 16)) || candidate[17] != template[17] ||
            !candidate.Slice(18, 2).SequenceEqual(template.AsSpan(18, 2)) ||
            !candidate.Slice(24, offset - 24).SequenceEqual(template.AsSpan(24, offset - 24)) ||
            !candidate.Slice(offset + 3, dataOffset - 3).SequenceEqual(template.AsSpan(offset + 3, dataOffset - 3)))
            return false;
        int config = ConfigOffset(expected);
        if (config < 0 || ConfigOffset(actual) != config ||
            !expected.AsSpan(config, ConfigSize).SequenceEqual(new byte[ConfigSize])) return false;
        int displayOffset = AppearanceOffset(expected);
        if (displayOffset >= 0 && !NormalizeAppearance(actual, displayOffset, out appearance)) return false;
        int policyOffset = PolicyOffset(expected);
        if (policyOffset >= 0 && !NormalizePolicy(actual, policyOffset, out policy)) return false;
        if (TurboPowerLimitsProfile.TryRead(expected, out int expectedPowerOffset, out var templateLimits))
        {
            if (templateLimits != default || !TurboPowerLimitsProfile.TryRead(actual, out int powerOffset, out powerLimits) ||
                powerOffset != expectedPowerOffset) return false;
            actual.AsSpan(powerOffset, sizeof(uint)).Clear();
        }
        if (!HasValidHeader(candidate) ||
            !TryNormalizeConfig(actual.AsSpan(config, ConfigSize), allowLegacyOptions, legacySystemAgent,
                out UndervoltProfile parsed, out bool cut, out uint setpoint) ||
            !actual.AsSpan().SequenceEqual(expected)) return false;
        profile = parsed; powerCut = cut; vccin = setpoint;
        return true;
    }

    internal static bool TryRecognizePreviousFingerprint(ReadOnlySpan<byte> ffs, CancellationToken token, out UndervoltProfile profile)
        => TryRecognizePreviousFingerprint(ffs, token, out profile, out _, out _, out _);

    internal static bool TryRecognizePreviousFingerprint(ReadOnlySpan<byte> ffs, CancellationToken token,
        out UndervoltProfile profile, out bool powerCut, out uint vccin, out TurboBootAppearance appearance) =>
        TryRecognizePreviousFingerprint(ffs, token, out profile, out powerCut, out vccin, out appearance, out _);

    internal static bool TryRecognizePreviousFingerprint(ReadOnlySpan<byte> ffs, CancellationToken token,
        out UndervoltProfile profile, out bool powerCut, out uint vccin, out TurboBootAppearance appearance,
        out (byte TStates, byte PowerTechnology) policy) =>
        TryRecognizePreviousFingerprint(ffs, token, out profile, out powerCut, out vccin, out appearance,
            out policy, out _);

    internal static bool TryRecognizePreviousFingerprint(ReadOnlySpan<byte> ffs, CancellationToken token,
        out UndervoltProfile profile, out bool powerCut, out uint vccin, out TurboBootAppearance appearance,
        out (byte TStates, byte PowerTechnology) policy, out TurboPowerLimits powerLimits)
    {
        policy = default;
        profile = default;
        powerLimits = default;
        powerCut = false;
        vccin = 0;
        appearance = TurboBootAppearance.Default;
        if (!TryExpand(ffs, token, out byte[] expanded, out int guidedOffset, out int dataOffset) ||
            !HasValidHeader(ffs)) return false;
        int config = ConfigOffset(expanded);
        if (config < 0) return false;
        Span<byte> configBytes = expanded.AsSpan(config, ConfigSize);
        // v.25 required both reserved words to be zero.
        bool reservedFieldsClear = BinaryPrimitives.ReadUInt64LittleEndian(configBytes[UndervoltProfile.ByteSize..]) == 0;
        if (!TryNormalizeConfig(configBytes, true, false, out UndervoltProfile parsed, out bool cut, out uint setpoint)) return false;
        int displayOffset = AppearanceOffset(expanded);
        if (displayOffset >= 0 && !NormalizeAppearance(expanded, displayOffset, out appearance)) return false;
        int policyOffset = PolicyOffset(expanded);
        if (policyOffset >= 0 && !NormalizePolicy(expanded, policyOffset, out policy)) return false;
        // 0.53 carries optional image power limits in the same driver. Normalize the
        // marker for fingerprinting and return its values for upgrade preservation.
        if (TurboPowerLimitsProfile.TryRead(expanded, out int powerOffset, out powerLimits))
            expanded.AsSpan(powerOffset, sizeof(uint)).Clear();

        // Repacking changes the lengths, header checksum and potentially the erase polarity.
        byte[] header = ffs[..(guidedOffset + dataOffset)].ToArray();
        header[16] = 0;
        header.AsSpan(20, 4).Clear();
        header.AsSpan(guidedOffset, 3).Clear();
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        hash.AppendData(expanded);
        ReadOnlySpan<byte> fingerprint = hash.GetHashAndReset();
        if (!fingerprint.SequenceEqual(V24Fingerprint) && !fingerprint.SequenceEqual(V28Fingerprint) &&
            !fingerprint.SequenceEqual(V31Fingerprint) && !fingerprint.SequenceEqual(V32Fingerprint) &&
            (!reservedFieldsClear || !fingerprint.SequenceEqual(V25Fingerprint)) &&
            Convert.ToHexString(fingerprint) is not
                ("3A6E58D6DE0288CDAFA5DE71C6550C5A4F0A67C1145C37781B0B516AEDF02D19" or // v.35
                 "6AC4AFD9547143A433308D856C94A0623463D08ADC24A1C4C33BE580390705F1" or // v.36
                 "4EA8AE50C85033779E9F762410AD34261A718A68841B5CBC7BCBF56619C2DB84" or // v.38
                 "530CCD951D052F0141145F3E4579FC50FD8EF359177D21612C5638E390AA92CE" or // v.39
                 "87B4675005B4AE07072D260B99981F2824C2F8A9B54F1A2EA2ABFFBE6EBC7E4B" or // 94c27c0
                 "90B80DF39D2B16E47F358FF7AED9F716C0E0044681323FC137813BB7F1FC105F" or // 6FA8F96F candidate
                 "698F74F8EDBBF4F8F17D45B022388F3667C3DB3C6A9D95AF13E17FCD8D00E8BC" or // ce10c11
                 "F5539DAB0B828041FBF64B5F37CA7FB79718190AEF96A58E503C2C27D090A7F0" or // efc8651
                 "1BD35DAE0804C9453E47F00C54267E6292039FF2E0F3703FA5CEF0C633A93403" or // 675dda4
                 "1A7B3546B19A59D2669E17B1EC4BB717839789E45D9BCB0F93A002C27AB834FB" or // 2564123
                  "FF9B65762986A4DD3813AD2E06511FD083FDC7AD6F77AC1397F465CF17A35CBC" or // 05dd511
                  "93223F7D87247928C81131521897DCA1CE1979761E28764396A7AE9E1832675A" or // 0.46
                  "B110702D18ADA6F7202E9FFFC9ABE199A95DA5DEDCB03A4AFD8CB059D65D6FD7" or // 0.47
                  "67A91A70FE03FAAF7ADA61DDECA314B2E4AECD7D503AB29891DA897D34BF44A6" or // 0.48
                  "C16379FDEA9C2BAA2AFA4F7BD4CE54C50E62B62C658054C1498867B2B4B894BC" or // 0.49
                  "E91CE75D2F6F370C5924FF838AB3B2B6D26A5DA752024B4CFAF43E4191214F01" or // 0.50
                  "9016B95EA3AAEF0D4489C2D68216ECA95DA537CBFE9A164000DA22D304369D3C" or // 0.51
                  "B975078128C6077BF3ACB2D9A2A859D255D9CBD2FB99056270BD6760E60EE5ED" or // 0.52
                  "B680DA3608373FDA3EAE8E0DDCB8E252A6E70EC9FE58C5DF4850509FC20715B2" or // 0.53
                  "605006700285194A89ED5DD454103AC25E94E46D3699A90682C4DBE1C8B2ADE1" or // 0.54
                  "CC733C4C9B0E59D34909655ACF7BCF3E888B4064C8A7F56C6E650CAB8BB75FCE")) // 0.55
        {
            // Retired three-byte policy builds can be identified for replacement/removal only.
            // The third byte must never be normalized in the current two-byte policy.
            if (policyOffset < 0 || policyOffset + 2 >= expanded.Length || expanded[policyOffset + 2] > 7)
                return false;
            expanded[policyOffset + 2] = 0;
            hash.AppendData(header);
            hash.AppendData(expanded);
            if (Convert.ToHexString(hash.GetHashAndReset()) is not
                ("665818FE69ABB22C3BCB137B42CCD67C3F40D4E06FA46EA64675BAFAF9BD48B9" or // 558bc6a
                 "6E9511BD31BC284240598B11D7C499689E448A38B442FFE66607C9E08149AADC" or // 5c96c32
                 "EB15D8CCF938759BC60F1E2F072A4A7398C83F2820965BE17EF944398436F484" or // b0d8da2
                 "0F0747B243CB35727F9A9DF13F7A5CB67CF3116385911E8039590985856581D2")) // d6e87de
                return false;
        }
        powerCut = cut;
        vccin = setpoint;
        profile = parsed;
        return true;
    }

    private static bool HasValidHeader(ReadOnlySpan<byte> candidate)
    {
        int declared = candidate[20] | candidate[21] << 8 | candidate[22] << 16;
        if (declared != candidate.Length || candidate[23] is not (0xF8 or 7)) return false;
        byte[] header = candidate.ToArray();
        return UefiFfsChecksum.TryRecalculate(header, 24) && header[16] == candidate[16] && header[17] == candidate[17];
    }

    private static bool TryNormalizeConfig(Span<byte> config, bool allowLegacyOptions, bool legacySystemAgent,
        out UndervoltProfile profile, out bool powerCut, out uint vccin)
    {
        powerCut = false; vccin = 0;
        if (!UndervoltProfile.TryParse(config[..UndervoltProfile.ByteSize], out profile, legacySystemAgent)) return false;
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(config[UndervoltProfile.ByteSize..]);
        uint setpoint = BinaryPrimitives.ReadUInt32LittleEndian(config[(UndervoltProfile.ByteSize + 4)..]);
        // Same 8 bytes in every build: Bug FIVR flag(s) plus the fixed VCCIN setpoint.
        _ = allowLegacyOptions;
        if ((flags & ~3u) != 0 || ((flags & 1u) == 0 ? setpoint != 0 : setpoint is < UndervoltVccin.Minimum or > UndervoltVccin.Maximum))
            return false;
        powerCut = (flags & 1u) != 0;
        vccin = setpoint;
        // Identity matching ignores the settings bytes so a configured FFS still matches its template.
        config.Clear();
        return true;
    }
}
