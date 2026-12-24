namespace XeonV3Control.Core;

/// <summary>
/// Maps the Nuvoton NCT5532D Smart Fan IV bank onto <see cref="FanCurve"/>.
/// The bank keeps four temperature/duty pairs plus the critical temperature;
/// any additional curve points are virtual and sampled onto those thresholds.
/// </summary>
public static class Nct5532FanCurve
{
    public const int BankSize = 0x40;
    public const int CriticalIndex = 0x35;
    public static readonly int[] TemperatureIndices = [0x21, 0x22, 0x23, 0x24];
    public static readonly int[] DutyIndices = [0x27, 0x28, 0x29, 0x2A];

    public static FanCurve Decode(ReadOnlySpan<byte> bank)
    {
        if (bank.Length < BankSize) throw new ArgumentException("Bank image is truncated.", nameof(bank));
        var points = new FanCurvePoint[TemperatureIndices.Length];
        for (int i = 0; i < points.Length; i++)
            points[i] = new FanCurvePoint(bank[TemperatureIndices[i]], bank[DutyIndices[i]]);
        return FanCurve.Create(points, bank[CriticalIndex]);
    }

    /// <summary>Copy of the bank with duties sampled from the curve and the critical temperature updated.</summary>
    public static byte[] Encode(FanCurve curve, ReadOnlySpan<byte> bank)
    {
        ArgumentNullException.ThrowIfNull(curve);
        if (bank.Length < BankSize) throw new ArgumentException("Bank image is truncated.", nameof(bank));
        int[] thresholds = new int[TemperatureIndices.Length];
        for (int i = 0; i < thresholds.Length; i++) thresholds[i] = bank[TemperatureIndices[i]];
        int[] duties = curve.SampleToHardware(thresholds);
        byte[] result = bank[..BankSize].ToArray();
        for (int i = 0; i < duties.Length; i++) result[DutyIndices[i]] = (byte)duties[i];
        result[CriticalIndex] = (byte)curve.CriticalTemperature;
        return result;
    }
}
