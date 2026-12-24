namespace XeonV3Control.Core;

public readonly record struct FanCurvePoint(int Temperature, int Duty);

/// <summary>
/// Smart Fan curve used by the configuration UI. The firmware has a fixed
/// number of hardware points; extra points are a piecewise-linear overlay that
/// is sampled onto the hardware thresholds. Temperatures rise, duties never
/// fall, and the critical point always runs at full duty.
/// </summary>
public sealed class FanCurve
{
    public const int MinimumPoints = 2;
    public const int MaximumPoints = 16;
    public const int HardwarePoints = 4;
    public const int MaximumTemperature = 100;
    public const int MinimumTemperature = 0;
    public const int MinimumDuty = 0;
    public const int MaximumDuty = 100;

    private readonly FanCurvePoint[] points;

    private FanCurve(FanCurvePoint[] points, int criticalTemperature)
    {
        this.points = points;
        CriticalTemperature = criticalTemperature;
    }

    public IReadOnlyList<FanCurvePoint> Points => points;
    public int CriticalTemperature { get; }

    public static FanCurve Create(IEnumerable<FanCurvePoint> points, int criticalTemperature)
    {
        FanCurvePoint[] array = points.ToArray();
        Validate(array, criticalTemperature);
        return new FanCurve(array, criticalTemperature);
    }

    public static void Validate(IReadOnlyList<FanCurvePoint> points, int criticalTemperature)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count is < MinimumPoints or > MaximumPoints)
            throw new ArgumentException($"A curve needs {MinimumPoints}..{MaximumPoints} points.", nameof(points));
        for (int i = 0; i < points.Count; i++)
        {
            FanCurvePoint point = points[i];
            if (point.Temperature is < MinimumTemperature or > MaximumTemperature)
                throw new ArgumentException("Temperature out of range.", nameof(points));
            if (point.Duty is < MinimumDuty or > MaximumDuty)
                throw new ArgumentException("Duty out of range.", nameof(points));
            if (i == 0) continue;
            if (point.Temperature <= points[i - 1].Temperature)
                throw new ArgumentException("Temperatures must be strictly increasing.", nameof(points));
            if (point.Duty < points[i - 1].Duty)
                throw new ArgumentException("Duty must not decrease.", nameof(points));
        }
        if (criticalTemperature <= points[^1].Temperature || criticalTemperature > MaximumTemperature)
            throw new ArgumentException("Critical temperature must be above the last point.", nameof(criticalTemperature));
    }

    /// <summary>Piecewise-linear duty; flat before the first point and full at the critical temperature.</summary>
    public int DutyAt(int temperature)
    {
        if (temperature >= CriticalTemperature) return MaximumDuty;
        if (temperature <= points[0].Temperature) return points[0].Duty;
        for (int i = 1; i < points.Length; i++)
        {
            FanCurvePoint right = points[i];
            if (temperature > right.Temperature) continue;
            FanCurvePoint left = points[i - 1];
            int span = right.Temperature - left.Temperature;
            return left.Duty + (right.Duty - left.Duty) * (temperature - left.Temperature) / span;
        }
        return points[^1].Duty;
    }

    /// <summary>Duty the hardware would apply for the given threshold registers.</summary>
    public int[] SampleToHardware(IReadOnlyList<int> thresholds)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        if (thresholds.Count != HardwarePoints)
            throw new ArgumentException($"Exactly {HardwarePoints} hardware thresholds are required.", nameof(thresholds));
        for (int i = 0; i < thresholds.Count; i++)
        {
            if (thresholds[i] is < MinimumTemperature or > MaximumTemperature)
                throw new ArgumentException("Threshold out of range.", nameof(thresholds));
            if (i > 0 && thresholds[i] <= thresholds[i - 1])
                throw new ArgumentException("Thresholds must be strictly increasing.", nameof(thresholds));
        }
        return thresholds.Select(DutyAt).ToArray();
    }
}
