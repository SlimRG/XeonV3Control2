namespace XeonV3Control.Core;

/// <summary>
/// Curve block carried inside the SmartFan firmware image. The block keeps the
/// four hardware thresholds, their duties, the critical temperature and a flag
/// that tells whether a user curve was ever saved. Encoding samples a curve of
/// any length onto the stored thresholds, so extra editor points survive as an
/// approximation rather than as new hardware points.
/// </summary>
public static class FanProfileCodec
{
    public const int MagicLength = 16;
    public const int PayloadSize = 10; // 4 thresholds, 4 duties, critical, flags
    public const int BlockSize = MagicLength + PayloadSize;
    public const byte Configured = 1;
    private static ReadOnlySpan<byte> Magic => "SLIMRG_FAN_CFG1"u8;
    private const int Thresholds = 0, Duties = 4, Critical = 8, Flags = 9;

    /// <summary>Writes the curve into the unique block; the source span is unchanged on failure.</summary>
    public static bool TryEncode(FanCurve curve, Span<byte> expanded)
    {
        ArgumentNullException.ThrowIfNull(curve);
        int offset = FindBlockOffset(expanded);
        if (offset < 0) return false;
        Span<byte> block = expanded.Slice(offset + MagicLength, PayloadSize);
        int[] thresholds = new int[4];
        for (int i = 0; i < thresholds.Length; i++) thresholds[i] = block[Thresholds + i];
        if (!UsableThresholds(thresholds)) thresholds = Spread(curve);
        int[] duties;
        try { duties = curve.SampleToHardware(thresholds); }
        catch (ArgumentException) { return false; }
        for (int i = 0; i < thresholds.Length; i++) block[Thresholds + i] = (byte)thresholds[i];
        for (int i = 0; i < duties.Length; i++) block[Duties + i] = (byte)duties[i];
        block[Critical] = (byte)curve.CriticalTemperature;
        block[Flags] = Configured;
        return true;
    }

    public static bool TryDecode(ReadOnlySpan<byte> expanded, out FanCurve curve)
    {
        curve = null!;
        int offset = FindBlockOffset(expanded);
        if (offset < 0) return false;
        ReadOnlySpan<byte> block = expanded.Slice(offset + MagicLength, PayloadSize);
        if ((block[Flags] & Configured) == 0) return false;
        var points = new FanCurvePoint[4];
        for (int i = 0; i < points.Length; i++)
            points[i] = new FanCurvePoint(block[Thresholds + i], block[Duties + i]);
        try
        {
            curve = FanCurve.Create(points, block[Critical]);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool UsableThresholds(int[] thresholds)
    {
        for (int i = 0; i < thresholds.Length; i++)
        {
            if (thresholds[i] is < FanCurve.MinimumTemperature or > FanCurve.MaximumTemperature) return false;
            if (i > 0 && thresholds[i] <= thresholds[i - 1]) return false;
        }
        return true;
    }

    // An untouched block has no thresholds yet: spread four over the curve range.
    private static int[] Spread(FanCurve curve)
    {
        int first = curve.Points[0].Temperature, last = curve.Points[^1].Temperature;
        var result = new int[4];
        for (int i = 0; i < result.Length; i++) result[i] = first + (last - first) * i / (result.Length - 1);
        return result;
    }

    internal static int FindBlockOffset(ReadOnlySpan<byte> expanded)    {
        int offset = expanded.IndexOf(Magic);
        if (offset < 0 || expanded[(offset + MagicLength)..].IndexOf(Magic) >= 0 ||
            offset + BlockSize > expanded.Length) return -1;
        return offset;
    }
}
