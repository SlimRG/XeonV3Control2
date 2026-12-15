namespace XeonV3Control.Core;

/// <summary>
/// Editing state behind the graphical fan curve editor: chart geometry,
/// handle hit-testing and point mutations that keep the curve valid. Pure
/// math, so the WinUI canvas only draws and forwards pointer positions.
/// </summary>
public sealed class FanCurveEditor
{
    public const int MinimumTemperature = 0;
    public const int MaximumTemperature = 100;

    public FanCurveEditor(FanCurve curve)
    {
        Curve = curve ?? throw new ArgumentNullException(nameof(curve));
    }

    public FanCurve Curve { get; private set; }

    public (double X, double Y) Plot(FanCurvePoint point, double width, double height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        double x = (point.Temperature - MinimumTemperature) * width / (MaximumTemperature - MinimumTemperature);
        double y = (1 - point.Duty / (double)FanCurve.MaximumDuty) * height;
        return (x, y);
    }

    /// <summary>Index of the handle nearest to the pointer, or null when none is within radius.</summary>
    public int? HitTest(double x, double y, double width, double height, double radius)
    {
        int? best = null;
        double bestDistance = radius;
        for (int i = 0; i < Curve.Points.Count; i++)
        {
            (double px, double py) = Plot(Curve.Points[i], width, height);
            double distance = Math.Sqrt((px - x) * (px - x) + (py - y) * (py - y));
            if (distance > bestDistance) continue;
            best = i;
            bestDistance = distance;
        }
        return best;
    }

    /// <summary>Moves one point, clamped between its neighbours. False when the result is invalid.</summary>
    public bool Move(int index, int temperature, int duty)
    {
        IReadOnlyList<FanCurvePoint> points = Curve.Points;
        if (index < 0 || index >= points.Count) throw new ArgumentOutOfRangeException(nameof(index));
        int lowTemperature = index == 0 ? MinimumTemperature : points[index - 1].Temperature + 1;
        int highTemperature = index == points.Count - 1 ? MaximumTemperature : points[index + 1].Temperature - 1;
        if (lowTemperature > highTemperature) return false;
        int lowDuty = index == 0 ? FanCurve.MinimumDuty : points[index - 1].Duty;
        int highDuty = index == points.Count - 1 ? FanCurve.MaximumDuty : points[index + 1].Duty;
        FanCurvePoint moved = new(Math.Clamp(temperature, lowTemperature, highTemperature),
            Math.Clamp(duty, lowDuty, highDuty));
        return TryReplace(points.Select((point, i) => i == index ? moved : point).ToArray());
    }

    /// <summary>Inserts a point between two neighbours when it keeps the curve monotonic.</summary>
    public bool Add(int temperature, int duty)
    {
        IReadOnlyList<FanCurvePoint> points = Curve.Points;
        if (points.Count >= FanCurve.MaximumPoints) return false;
        int at = 0;
        while (at < points.Count && points[at].Temperature < temperature) at++;
        if (at > 0 && points[at - 1].Temperature >= temperature) return false;
        if (at < points.Count && points[at].Temperature <= temperature) return false;
        FanCurvePoint added = new(temperature, duty);
        return TryReplace(points.Take(at).Append(added).Concat(points.Skip(at)).ToArray());
    }

    public bool Remove(int index)
    {
        IReadOnlyList<FanCurvePoint> points = Curve.Points;
        if (index < 0 || index >= points.Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (points.Count <= FanCurve.MinimumPoints) return false;
        return TryReplace(points.Where((_, i) => i != index).ToArray());
    }

    private bool TryReplace(FanCurvePoint[] points)
    {
        try
        {
            Curve = FanCurve.Create(points, Curve.CriticalTemperature);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
