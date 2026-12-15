using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class FanCurveEditorTests
{
    private static FanCurveEditor Editor() =>
        new(FanCurve.Create([new(30, 20), new(60, 50), new(80, 80)], 90));

    [TestMethod]
    public void PlotsTemperatureRightAndDutyUp()
    {
        var editor = Editor();
        Assert.AreEqual((30.0, 80.0), editor.Plot(new(30, 20), 100, 100));
        Assert.AreEqual((60.0, 50.0), editor.Plot(new(60, 50), 100, 100));
        Assert.AreEqual((100.0, 0.0), editor.Plot(new(100, 100), 100, 100));
    }

    [TestMethod]
    public void HitTestFindsHandleWithinRadiusOnly()
    {
        var editor = Editor();
        Assert.AreEqual(1, editor.HitTest(60, 50, 100, 100, 5));
        Assert.AreEqual(2, editor.HitTest(81, 21, 100, 100, 5));
        Assert.IsNull(editor.HitTest(30, 30, 100, 100, 5));
    }

    [TestMethod]
    public void MoveClampsBetweenNeighbours()
    {
        var editor = Editor();
        Assert.IsTrue(editor.Move(1, 25, 95)); // clamped to 31 C and 80 % duty
        Assert.AreEqual(new FanCurvePoint(31, 80), editor.Curve.Points[1]);
        Assert.IsTrue(editor.Move(0, 60, 20)); // clamped back between neighbours
        Assert.AreEqual(new FanCurvePoint(30, 20), editor.Curve.Points[0]);
    }

    [TestMethod]
    public void AddAndRemoveRespectLimitsAndOrder()
    {
        var editor = Editor();
        Assert.IsTrue(editor.Add(45, 35));
        CollectionAssert.AreEqual(new[] { 30, 45, 60, 80 }, editor.Curve.Points.Select(p => p.Temperature).ToArray());
        Assert.IsFalse(editor.Add(45, 35)); // duplicate temperature
        Assert.IsFalse(editor.Add(50, 10)); // duty below the previous point
        Assert.IsTrue(editor.Remove(1));
        Assert.AreEqual(3, editor.Curve.Points.Count);
        Assert.IsTrue(editor.Remove(0));
        Assert.IsFalse(editor.Remove(0)); // would leave a single point
    }
}
