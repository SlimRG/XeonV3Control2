using System.Buffers.Binary;
using System.Text.Json;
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
        var baseline = CurrentResult();

        Assert.IsTrue(baseline.IsValid);
        Assert.IsTrue((baseline with { Avx2Single = score, Avx2Multi = score }).IsValid);
        Assert.IsFalse((baseline with { WorkloadVersion = 1 }).IsValid);
        Assert.IsFalse((baseline with { Protocol = null }).IsValid);
        Assert.IsFalse((baseline with { Protocol = baseline.Protocol! with { InputSeed = 1 } }).IsValid);
        Assert.IsFalse((baseline with { GameStepsPerSecond = null }).IsValid);
        Assert.IsFalse((baseline with { ElapsedMilliseconds = null }).IsValid);
        Assert.IsFalse((baseline with { Avx2Single = score }).IsValid);
        Assert.IsFalse((baseline with { ScalarSingle = score with { IterationsPerSecond = 0 } }).IsValid);
        Assert.IsFalse((baseline with { ScalarMulti = score with { SpreadPercent = double.NaN } }).IsValid);
        Assert.IsFalse((baseline with { Memory = baseline.Memory! with { RamLatencyNs = null } }).IsValid);
        Assert.IsFalse((baseline with { Topology = null }).IsValid);
        Assert.IsTrue((baseline with { Topology = null, Memory = null }).IsValid);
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
        var metric = new TurboBoostBenchmarkMetric(100, 2);
        Assert.AreEqual(20.0, TurboBoostComparison.GainPercent(metric, new(80, 3), lowerIsBetter: true)!.Value, 0.000001);
        Assert.AreEqual(-25.0, TurboBoostComparison.GainPercent(metric, new(125, 3), lowerIsBetter: true)!.Value, 0.000001);
        Assert.AreEqual(25.0, TurboBoostComparison.GainPercent(metric, new(125, 3), lowerIsBetter: false)!.Value, 0.000001);
    }

    [TestMethod]
    public void ComparisonRequiresMatchingHardwareRuntimeThreadsAndAvxModes()
    {
        var score = new TurboBoostBenchmarkScore(100, 0);
        var result = CurrentResult() with { Avx2Single = score, Avx2Multi = score };
        var measurement = new TurboBoostMeasurement("CPU A", ".NET 10", result);
        Assert.IsTrue(new TurboBoostComparison(measurement, measurement).CanCompare);
        Assert.IsFalse(new TurboBoostComparison(null, measurement).CanCompare);
        Assert.IsFalse(measurement.CanCompare(measurement with { HardwareKey = "CPU B" }));
        Assert.IsFalse(measurement.CanCompare(measurement with { RuntimeKey = ".NET 11" }));
        Assert.IsFalse(measurement.CanCompare(measurement with { Result = result with { LogicalProcessors = 64 } }));
        Assert.IsFalse(measurement.CanCompare(measurement with { Result = result with { Avx2Single = null, Avx2Multi = null } }));
        Assert.IsFalse(measurement.CanCompare(measurement with { Result = result with { WorkloadVersion = 1 } }));
        Assert.IsTrue(measurement.CanCompare(measurement with { Result = result with { ElapsedMilliseconds = 50_000 } }));
    }

    [TestMethod]
    public void ComparisonSeparatesNumaContextFromCpuAffinityAndMemoryEligibility()
    {
        var result = CurrentResult();
        var topology = result.Topology!;
        var measurement = new TurboBoostMeasurement("CPU A", ".NET 10", result);

        var noMemory = measurement with { Result = result with { Memory = null } };
        Assert.IsTrue(measurement.CanCompare(noMemory));
        Assert.IsFalse(measurement.CanCompareMemory(noMemory));
        var numaChanged = measurement with
            { Result = result with { Topology = topology with { LayoutKey = "different NUMA layout", NumaNodes = 2 } } };
        Assert.IsTrue(measurement.CanCompare(numaChanged));
        Assert.IsTrue(measurement.CanCompareMemory(numaChanged));
        Assert.IsFalse(measurement.CanCompare(measurement with
            { Result = result with { Topology = topology with { ProcessAffinityKey = "different affinity" } } }));
        Assert.IsFalse(measurement.CanCompare(measurement with
            { Result = result with { Topology = topology with { Packages = 1 } } }));
        var moved = measurement with
            { Result = result with { Topology = topology with { MemoryTarget = topology.MemoryTarget! with { Cpu = 3 } } } };
        Assert.IsTrue(measurement.CanCompare(moved));
        Assert.IsFalse(measurement.CanCompareMemory(moved));
        var resized = measurement with { Result = result with
            { Topology = topology with { MemoryTarget = TurboBoostBenchmarkMemoryTarget.Create(0, 2, 256 * 1024, 20 * 1024 * 1024, 64, false) } } };
        Assert.IsTrue(measurement.CanCompare(resized));
        Assert.IsFalse(measurement.CanCompareMemory(resized));

        var unknown = measurement with { Result = result with { Topology = topology with { ProcessAffinityKey = null } } };
        Assert.IsTrue(unknown.IsValid);
        Assert.IsFalse(unknown.CanCompare(unknown));
        var cpuOnly = measurement with { Result = result with { Topology = topology with { MemoryTarget = null }, Memory = null } };
        Assert.IsTrue(cpuOnly.CanCompare(cpuOnly));
    }

    [TestMethod]
    public void ComparisonRoundTripsThroughJson()
    {
        var result = CurrentResult();
        var measurement = new TurboBoostMeasurement("CPU A", ".NET 10", result);
        var original = new TurboBoostComparison(measurement, measurement);
        string json = JsonSerializer.Serialize(original);
        var restored = JsonSerializer.Deserialize<TurboBoostComparison>(json);
        Assert.AreEqual(original, restored);
        Assert.IsTrue(restored?.CanCompare == true);
        Assert.IsTrue(restored?.CanCompareMemory == true);
    }

    [TestMethod]
    public void LegacyRegistryShapeStaysValidButNeverComparesWithV3()
    {
        const string json = """
            {"Before":{"HardwareKey":"CPU A","RuntimeKey":".NET 10","Result":{
              "WorkloadVersion":2,"MeasuredAt":"2025-01-01T00:00:00Z","LogicalProcessors":72,
              "ScalarSingle":{"IterationsPerSecond":100,"SpreadPercent":2},
              "ScalarMulti":{"IterationsPerSecond":100,"SpreadPercent":2},"Avx2Single":null,"Avx2Multi":null
            }},"After":null}
            """;
        var comparison = JsonSerializer.Deserialize<TurboBoostComparison>(json)!;
        var legacy = comparison.Before!;
        Assert.IsTrue(legacy.IsValid);
        Assert.IsTrue(legacy.CanCompare(legacy));
        Assert.IsFalse(legacy.CanCompare(legacy with { Result = CurrentResult() }));
        var mixed = comparison with { After = legacy with { Result = CurrentResult() } };
        var restored = JsonSerializer.Deserialize<TurboBoostComparison>(JsonSerializer.Serialize(mixed))!;
        Assert.AreEqual(mixed, restored);
        Assert.IsFalse(restored.CanCompare);
    }

    [TestMethod]
    public void TopologyUsesPrivateL2AndSharedL3OfSelectedCpuWithinMemoryBudget()
    {
        const int mib = 1024 * 1024;
        byte[] package = Entry(3, 3);
        byte[] firstCore = Entry(0, 1);
        byte[] secondCore = Entry(0, 2);
        byte[] node = Entry(6, 3);
        byte[] l3 = Cache(3, 45 * mib, 3);
        byte[] l2 = Cache(2, mib, 2);
        var topology = TurboBoostBenchmarkTopologyReader.Parse(
            [.. firstCore, .. secondCore, .. node, .. package, .. l3, .. l2], "process", 0, 2);
        Assert.AreEqual(new TurboBoostBenchmarkMemoryTarget(0, 1, mib, 45 * mib, 64, false,
            45 * mib / 2, 180 * mib), topology.MemoryTarget);
        Assert.AreEqual(topology, TurboBoostBenchmarkTopologyReader.Parse(
            [.. l3, .. node, .. package, .. l2, .. secondCore, .. firstCore], "process", 0, 2));
        // The other logical CPU has no reported L2. Do not label its small working set as L3.
        var first = TurboBoostBenchmarkTopologyReader.Parse(
            [.. firstCore, .. secondCore, .. node, .. package, .. l3, .. l2], "process", 0, 1);
        Assert.AreEqual(0, first.MemoryTarget!.L3WorkingSetBytes);
        Assert.IsNull(TurboBoostBenchmarkTopologyReader.Parse(
            [.. firstCore, .. secondCore, .. node, .. package, .. l2], "process", 0, 2).MemoryTarget);
        var oversized = TurboBoostBenchmarkMemoryTarget.Create(0, 1, mib, 64 * mib, 64, false)!;
        Assert.AreEqual(32 * mib, oversized.L3WorkingSetBytes);
        Assert.AreEqual(0, oversized.RamWorkingSetBytes);
        var higher = TurboBoostBenchmarkMemoryTarget.Create(0, 1, mib, 45 * mib, 64, true)!;
        Assert.AreEqual(0, higher.RamWorkingSetBytes);
        Assert.ThrowsExactly<InvalidDataException>(() => TurboBoostBenchmarkTopologyReader.Parse(
            [.. firstCore, .. node, .. package, .. l3[..^1]], "process", 0, 1));
    }

    [TestMethod]
    public void DependentLoadsVisitEachCacheLineExactlyOnceBeforeClosingTheRing()
    {
        const int lines = 257;
        var data = new int[lines * TurboBoostBenchmark.LineInts];
        TurboBoostBenchmark.BuildMemoryChain(data, lines, CancellationToken.None);
        var sameInput = new int[data.Length];
        TurboBoostBenchmark.BuildMemoryChain(sameInput, lines, CancellationToken.None);
        CollectionAssert.AreEqual(data, sameInput);
        var visited = new HashSet<int>();
        int index = 0;
        while (visited.Add(index))
        {
            Assert.AreEqual(0, index % TurboBoostBenchmark.LineInts);
            index = data[index];
        }
        Assert.AreEqual(0, index);
        Assert.AreEqual(lines, visited.Count);
    }

    [TestMethod]
    public void GameSimulationUsesFixedInputAndReportsPositiveStepRate()
    {
        Assert.AreEqual(0xFA633998u, TurboBoostBenchmark.GameChecksum(4));
        int samples = 0;
        TurboBoostBenchmarkMetric result = TurboBoostBenchmark.MeasureGame(() => samples++, CancellationToken.None);
        Assert.IsTrue(result.IsValid);
        Assert.AreEqual(TurboBoostBenchmark.CurrentProtocol.ExtendedSamples, samples);
    }

    [TestMethod]
    public async Task CancelledBenchmarkDoesNotProduceABaseline()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => TurboBoostBenchmark.RunAsync(cancellation.Token));
    }

    private static TurboBoostBenchmarkResult CurrentResult()
    {
        var score = new TurboBoostBenchmarkScore(100, 2);
        var target = TurboBoostBenchmarkMemoryTarget.Create(0, 2, 256 * 1024, 25 * 1024 * 1024, 64, false);
        return new(TurboBoostBenchmark.WorkloadVersion, DateTimeOffset.UnixEpoch, 72, score, score, null, null,
            new("layout", "affinity", 2, 4, target), TurboBoostBenchmark.CurrentProtocol,
            43_000, new(1_000, 2), new(new(20, 2), new(18, 2), new(90, 2)));
    }

    private static byte[] Cache(byte level, int size, ulong mask)
    {
        byte[] result = Entry(2, mask, 40);
        result[8] = level;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(10), 64);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12), size);
        return result;
    }

    private static byte[] Entry(int relation, ulong mask, int firstMask = 32)
    {
        var result = new byte[firstMask + 16];
        BinaryPrimitives.WriteInt32LittleEndian(result, relation);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(firstMask - 2), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(firstMask), mask);
        return result;
    }
}
