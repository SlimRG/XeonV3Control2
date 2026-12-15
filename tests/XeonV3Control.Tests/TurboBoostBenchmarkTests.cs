using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TurboBoostBenchmarkTests
{
    [TestMethod]
    public void MedianResistsAnOutlierAndSpreadExposesIt()
    {
        double[] samples = [100, 99, 20, 101, 102];

        TurboBoostBenchmarkScore result = TurboBoostBenchmark.Summarize(samples);

        Assert.AreEqual(100.0, result.IterationsPerSecond);
        Assert.AreEqual(82.0, result.SpreadPercent, 0.000001);
        CollectionAssert.AreEqual(new double[] { 100, 99, 20, 101, 102 }, samples);
    }

    [TestMethod]
    public void BaselineRequiresCurrentWorkloadAndCompleteUsableModes()
    {
        var score = new TurboBoostBenchmarkScore(100, 0);
        var baseline = new TurboBoostBenchmarkResult(
            TurboBoostBenchmark.WorkloadVersion, DateTimeOffset.UnixEpoch, 24, score, score, null, null);

        Assert.IsTrue(baseline.IsValid);
        Assert.IsTrue((baseline with { Avx2Single = score, Avx2Multi = score }).IsValid);
        Assert.IsFalse((baseline with { WorkloadVersion = 1 }).IsValid);
        Assert.IsFalse((baseline with { Avx2Single = score }).IsValid);
        Assert.IsFalse((baseline with { ScalarSingle = score with { IterationsPerSecond = 0 } }).IsValid);
        Assert.IsFalse((baseline with { ScalarMulti = score with { SpreadPercent = double.NaN } }).IsValid);
    }

    [TestMethod]
    public void ComparisonPreservesSignedGainsAndRejectsInvalidScores()
    {
        var before = new TurboBoostBenchmarkScore(100, 2);
        Assert.AreEqual(25.0, TurboBoostComparison.GainPercent(before, new(125, 3))!.Value, 0.000001);
        Assert.AreEqual(-20.0, TurboBoostComparison.GainPercent(before, new(80, 3))!.Value, 0.000001);
        Assert.AreEqual(0.0, TurboBoostComparison.GainPercent(before, before)!.Value, 0.000001);
        Assert.IsNull(TurboBoostComparison.GainPercent(null, before));
        Assert.IsNull(TurboBoostComparison.GainPercent(new(0, 0), before));
        Assert.IsNull(TurboBoostComparison.GainPercent(before, new(double.NaN, 0)));
    }

    [TestMethod]
    public void ComparisonRequiresMatchingHardwareRuntimeThreadsAndAvxModes()
    {
        var score = new TurboBoostBenchmarkScore(100, 0);
        var result = new TurboBoostBenchmarkResult(TurboBoostBenchmark.WorkloadVersion,
            DateTimeOffset.UnixEpoch, 72, score, score, score, score);
        var measurement = new TurboBoostMeasurement("CPU A", ".NET 10", result);
        Assert.IsTrue(new TurboBoostComparison(measurement, measurement).CanCompare);
        Assert.IsFalse(new TurboBoostComparison(null, measurement).CanCompare);
        Assert.IsFalse(measurement.CanCompare(measurement with { HardwareKey = "CPU B" }));
        Assert.IsFalse(measurement.CanCompare(measurement with { RuntimeKey = ".NET 11" }));
        Assert.IsFalse(measurement.CanCompare(measurement with { Result = result with { LogicalProcessors = 64 } }));
        Assert.IsFalse(measurement.CanCompare(measurement with { Result = result with { Avx2Single = null, Avx2Multi = null } }));
        Assert.IsFalse(measurement.CanCompare(measurement with { Result = result with { WorkloadVersion = 1 } }));
    }

    [TestMethod]
    public void ComparisonRoundTripsThroughJson()
    {
        var score = new TurboBoostBenchmarkScore(100, 2);
        var result = new TurboBoostBenchmarkResult(TurboBoostBenchmark.WorkloadVersion,
            DateTimeOffset.UnixEpoch, 72, score, score, null, null);
        var measurement = new TurboBoostMeasurement("CPU A", ".NET 10", result);
        var original = new TurboBoostComparison(measurement, measurement);
        string json = System.Text.Json.JsonSerializer.Serialize(original);
        var restored = System.Text.Json.JsonSerializer.Deserialize<TurboBoostComparison>(json);
        Assert.AreEqual(original, restored);
        Assert.IsTrue(restored?.CanCompare == true);
    }

    [TestMethod]
    public async Task CancelledBenchmarkDoesNotProduceABaseline()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => TurboBoostBenchmark.RunAsync(cancellation.Token));
    }
}
