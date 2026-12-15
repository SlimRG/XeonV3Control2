using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class SensorDashboardTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void ReportsValidFreshSamplesAndOrdersRows()
    {
        var dashboard = new SensorDashboard();
        dashboard.Update([
            new(SensorKind.FanRpm, 0, 1, 1240, Start),
            new(SensorKind.CoreTemperature, 1, 3, 61, Start),
            new(SensorKind.CoreTemperature, 0, 2, 55, Start)
        ]);
        IReadOnlyList<SensorRow> rows = dashboard.Snapshot(Start.AddSeconds(1));
        CollectionAssert.AreEqual(
            new[] { SensorKind.CoreTemperature, SensorKind.CoreTemperature, SensorKind.FanRpm },
            rows.Select(row => row.Kind).ToArray());
        Assert.AreEqual((0, 2, 55.0), (rows[0].Package, rows[0].Index, rows[0].Value ?? double.NaN));
        Assert.AreEqual((1, 3, 61.0), (rows[1].Package, rows[1].Index, rows[1].Value ?? double.NaN));
        Assert.AreEqual((0, 1, 1240.0), (rows[2].Package, rows[2].Index, rows[2].Value ?? double.NaN));
        Assert.IsTrue(rows.All(row => row.Health == SensorHealth.Valid));
    }

    [TestMethod]
    public void MarksOldSamplesStaleAndNullValuesUnavailable()
    {
        var dashboard = new SensorDashboard();
        dashboard.Update([
            new(SensorKind.PackageTemperature, 0, 0, 70, Start),
            new(SensorKind.BoardTemperature, 0, 0, null, Start)
        ]);
        IReadOnlyList<SensorRow> fresh = dashboard.Snapshot(Start.AddSeconds(1));
        Assert.AreEqual(SensorHealth.Valid, fresh[0].Health);
        Assert.AreEqual(SensorHealth.Unavailable, fresh[1].Health);
        IReadOnlyList<SensorRow> old = dashboard.Snapshot(Start + SensorDashboard.StaleAfter + TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(SensorHealth.Stale, old[0].Health);
    }

    [TestMethod]
    public void KeepsNewestSamplePerSensor()
    {
        var dashboard = new SensorDashboard();
        dashboard.Update([new(SensorKind.FanRpm, 0, 0, 900, Start)]);
        dashboard.Update([new(SensorKind.FanRpm, 0, 0, 950, Start.AddSeconds(1))]);
        dashboard.Update([new(SensorKind.FanRpm, 0, 0, 100, Start)]); // older sample ignored
        SensorRow row = dashboard.Snapshot(Start.AddSeconds(2)).Single();
        Assert.AreEqual(950.0, row.Value);
    }
}
