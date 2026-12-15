using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class FanCurveTests
{
    private static FanCurve Curve(params (int Temperature, int Duty)[] points) =>
        FanCurve.Create(points.Select(p => new FanCurvePoint(p.Temperature, p.Duty)), 90);

    [TestMethod]
    public void InterpolatesBetweenPointsAndClampsOutside()
    {
        FanCurve curve = Curve((30, 20), (60, 50), (80, 80));
        Assert.AreEqual(20, curve.DutyAt(10));
        Assert.AreEqual(20, curve.DutyAt(30));
        Assert.AreEqual(35, curve.DutyAt(45));
        Assert.AreEqual(50, curve.DutyAt(60));
        Assert.AreEqual(65, curve.DutyAt(70));
        Assert.AreEqual(80, curve.DutyAt(80));
        Assert.AreEqual(100, curve.DutyAt(90)); // critical runs full
    }

    [TestMethod]
    public void RejectsNonIncreasingTemperatures()
    {
        Assert.ThrowsExactly<ArgumentException>(() => Curve((30, 20), (30, 30)));
        Assert.ThrowsExactly<ArgumentException>(() => Curve((40, 20), (30, 30)));
    }

    [TestMethod]
    public void RejectsFallingDutyAndOutOfRangeValues()
    {
        Assert.ThrowsExactly<ArgumentException>(() => Curve((30, 50), (40, 40)));
        Assert.ThrowsExactly<ArgumentException>(() => Curve((30, 20), (40, 101)));
        Assert.ThrowsExactly<ArgumentException>(() => Curve((30, -1), (40, 20)));
        Assert.ThrowsExactly<ArgumentException>(() => Curve((101, 20), (120, 40)));
    }

    [TestMethod]
    public void RequiresCriticalAboveLastPoint()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            FanCurve.Create([new(30, 20), new(90, 40)], 90));
        Assert.ThrowsExactly<ArgumentException>(() =>
            FanCurve.Create([new(30, 20), new(60, 40)], 101));
    }

    [TestMethod]
    public void EnforcesPointCountLimits()
    {
        Assert.ThrowsExactly<ArgumentException>(() => FanCurve.Create([new(30, 20)], 90));
        FanCurvePoint[] many = Enumerable.Range(0, FanCurve.MaximumPoints + 1)
            .Select(i => new FanCurvePoint(i * 5, i)).ToArray();
        Assert.ThrowsExactly<ArgumentException>(() => FanCurve.Create(many, 90));
    }

    [TestMethod]
    public void SamplesExtraPointsOntoHardwareThresholds()
    {
        FanCurve curve = Curve((30, 20), (45, 40), (60, 60), (75, 80), (85, 90));
        int[] hardware = curve.SampleToHardware([35, 50, 65, 80]);
        CollectionAssert.AreEqual(new[] { 26, 46, 66, 85 }, hardware);
    }

    [TestMethod]
    public void RejectsWrongOrUnsortedHardwareThresholds()
    {
        FanCurve curve = Curve((30, 20), (60, 50));
        Assert.ThrowsExactly<ArgumentException>(() => curve.SampleToHardware([35, 50, 65]));
        Assert.ThrowsExactly<ArgumentException>(() => curve.SampleToHardware([35, 50, 50, 80]));
    }
}
