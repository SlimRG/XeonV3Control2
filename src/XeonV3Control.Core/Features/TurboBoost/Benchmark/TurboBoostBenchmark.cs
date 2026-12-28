using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json.Serialization;

namespace XeonV3Control.Core;

public sealed record TurboBoostBenchmarkScore(double IterationsPerSecond, double SpreadPercent)
{
    internal bool IsValid =>
        double.IsFinite(IterationsPerSecond) && IterationsPerSecond > 0 &&
        double.IsFinite(SpreadPercent) && SpreadPercent >= 0;
}

public sealed record TurboBoostBenchmarkMetric(double Value, double SpreadPercent)
{
    internal bool IsValid => double.IsFinite(Value) && Value > 0 &&
        double.IsFinite(SpreadPercent) && SpreadPercent >= 0;
}

public sealed record TurboBoostBenchmarkMemoryTarget(
    ushort Group, int Cpu, int L2Bytes, int L3Bytes, int LineBytes, bool HasHigherCache,
    int L3WorkingSetBytes, int RamWorkingSetBytes)
{
    internal const int MiB = 1024 * 1024;
    internal const int CacheLineBytes = 64;

    public static TurboBoostBenchmarkMemoryTarget? Create(
        ushort group, int cpu, int l2Bytes, int l3Bytes, int lineBytes, bool hasHigherCache)
    {
        if (cpu is < 0 or >= 64 || l3Bytes <= 0 || l2Bytes < 0 ||
            lineBytes != CacheLineBytes || l3Bytes % CacheLineBytes != 0)
            return null;
        int l3Set = Math.Min(32 * MiB, l3Bytes / 2) / CacheLineBytes * CacheLineBytes;
        if (l2Bytes == 0 || l3Set < 4L * l2Bytes) l3Set = 0;
        long ramSet = Math.Max(64 * MiB, 4L * Math.Max(l2Bytes, l3Bytes));
        ramSet = (ramSet + CacheLineBytes - 1) / CacheLineBytes * CacheLineBytes;
        if (hasHigherCache || ramSet > 192 * MiB) ramSet = 0;
        return l3Set == 0 && ramSet == 0 ? null
            : new(group, cpu, l2Bytes, l3Bytes, lineBytes, hasHigherCache, l3Set, (int)ramSet);
    }

    internal bool IsValid =>
        this == Create(Group, Cpu, L2Bytes, L3Bytes, LineBytes, HasHigherCache);
}

public sealed record TurboBoostBenchmarkTopology(
    string LayoutKey, string? ProcessAffinityKey, int Packages, int NumaNodes,
    TurboBoostBenchmarkMemoryTarget? MemoryTarget)
{
    internal bool IsValid => !string.IsNullOrWhiteSpace(LayoutKey) && Packages > 0 && NumaNodes > 0 &&
        (ProcessAffinityKey is null || !string.IsNullOrWhiteSpace(ProcessAffinityKey)) &&
        (MemoryTarget is null or { IsValid: true });
}

public sealed record TurboBoostBenchmarkProtocol(
    int CpuSamples, int CpuWarmupMilliseconds, int CpuSampleMilliseconds, int CpuIterationsPerBatch,
    int ExtendedSamples, int ExtendedWarmupMilliseconds, int ExtendedSampleMilliseconds,
    uint InputSeed, int GameEntities);

public sealed record TurboBoostBenchmarkMemoryResult(
    TurboBoostBenchmarkMetric? L3LatencyNs, TurboBoostBenchmarkMetric? RamReadGbps,
    TurboBoostBenchmarkMetric? RamLatencyNs)
{
    internal bool IsValidFor(TurboBoostBenchmarkMemoryTarget target) =>
        (target.L3WorkingSetBytes != 0 ? L3LatencyNs is { IsValid: true } : L3LatencyNs is null) &&
        (target.RamWorkingSetBytes != 0
            ? (RamReadGbps, RamLatencyNs) is ({ IsValid: true }, { IsValid: true })
            : (RamReadGbps, RamLatencyNs) is (null, null));
}

public sealed record TurboBoostBenchmarkResult(
    int WorkloadVersion,
    DateTimeOffset MeasuredAt,
    int LogicalProcessors,
    TurboBoostBenchmarkScore ScalarSingle,
    TurboBoostBenchmarkScore ScalarMulti,
    TurboBoostBenchmarkScore? Avx2Single,
    TurboBoostBenchmarkScore? Avx2Multi,
    TurboBoostBenchmarkTopology? Topology = null,
    TurboBoostBenchmarkProtocol? Protocol = null,
    int? ElapsedMilliseconds = null,
    TurboBoostBenchmarkMetric? GameStepsPerSecond = null,
    TurboBoostBenchmarkMemoryResult? Memory = null)
{
    [JsonIgnore]
    public bool IsValid =>
        MeasuredAt != default && LogicalProcessors > 0 &&
        ScalarSingle is { IsValid: true } && ScalarMulti is { IsValid: true } &&
        (Avx2Single, Avx2Multi) is (null, null) or ({ IsValid: true }, { IsValid: true }) &&
        (WorkloadVersion switch
        {
            TurboBoostBenchmark.LegacyWorkloadVersion =>
                Topology is null && Protocol is null && ElapsedMilliseconds is null &&
                GameStepsPerSecond is null && Memory is null,
            TurboBoostBenchmark.WorkloadVersion =>
                (Topology is null or { IsValid: true }) && Protocol == TurboBoostBenchmark.CurrentProtocol &&
                ElapsedMilliseconds > 0 && GameStepsPerSecond is { IsValid: true } &&
                (Memory is null || (Topology?.MemoryTarget is { } target && Memory.IsValidFor(target))),
            _ => false
        });
}

// The user labels the actual booted configuration, independently of any open BIOS image.
public sealed record TurboBoostMeasurement(string HardwareKey, string RuntimeKey, TurboBoostBenchmarkResult Result)
{
    [JsonIgnore]
    public bool IsValid => !string.IsNullOrWhiteSpace(HardwareKey) &&
        !string.IsNullOrWhiteSpace(RuntimeKey) && Result is { IsValid: true };

    public bool CanCompare(TurboBoostMeasurement? other) => other is { IsValid: true } && IsValid &&
        HardwareKey == other.HardwareKey && RuntimeKey == other.RuntimeKey &&
        Result.WorkloadVersion == other.Result.WorkloadVersion &&
        Result.LogicalProcessors == other.Result.LogicalProcessors &&
        (Result.Avx2Single is null) == (other.Result.Avx2Single is null) &&
        (Result.WorkloadVersion == TurboBoostBenchmark.LegacyWorkloadVersion ||
            (Result.Topology is { ProcessAffinityKey: { } affinity, Packages: int packages } &&
                other.Result.Topology is { } otherTopology && packages == otherTopology.Packages &&
                affinity == otherTopology.ProcessAffinityKey && Result.Protocol == other.Result.Protocol));

    public bool CanCompareMemory(TurboBoostMeasurement? other) => other is not null && CanCompare(other) &&
        Result.Memory is not null && other.Result.Memory is not null &&
        Result.Topology?.MemoryTarget is { } target && target == other.Result.Topology?.MemoryTarget;
}

public sealed record TurboBoostComparison(TurboBoostMeasurement? Before, TurboBoostMeasurement? After)
{
    [JsonIgnore]
    public bool CanCompare => Before?.CanCompare(After) == true;

    [JsonIgnore]
    public bool CanCompareMemory => Before?.CanCompareMemory(After) == true;

    // Signed percent change: 100 -> 125 is +25%, 100 -> 80 is -20%.
    public static double? GainPercent(TurboBoostBenchmarkScore? before, TurboBoostBenchmarkScore? after)
    {
        if (before is not { IsValid: true } || after is not { IsValid: true }) return null;
        double gain = (after.IterationsPerSecond / before.IterationsPerSecond - 1) * 100;
        return double.IsFinite(gain) ? gain : null;
    }

    public static double? GainPercent(
        TurboBoostBenchmarkMetric? before, TurboBoostBenchmarkMetric? after, bool lowerIsBetter)
    {
        if (before is not { IsValid: true } || after is not { IsValid: true }) return null;
        double gain = (after.Value / before.Value - 1) * (lowerIsBetter ? -100 : 100);
        return double.IsFinite(gain) ? gain : null;
    }
}

public static partial class TurboBoostBenchmark
{
    public const int LegacyWorkloadVersion = 2;
    public const int WorkloadVersion = 3;
    internal const int SamplesPerMode = 5;
    private const int IterationsPerBatch = 16_384;
    private const int CpuWarmupMs = 400;
    private const int CpuSampleMs = 1_250;
    internal static readonly TurboBoostBenchmarkProtocol CurrentProtocol = new(
        SamplesPerMode, CpuWarmupMs, CpuSampleMs, IterationsPerBatch,
        ExtendedSamples, ExtendedWarmupMs, ExtendedSampleMs, InputSeed, GameEntities);
    private static readonly long WarmupTicks = Stopwatch.Frequency * CpuWarmupMs / 1_000;
    private static readonly long SampleTicks = Stopwatch.Frequency * CpuSampleMs / 1_000;

    public static Task<TurboBoostBenchmarkResult> RunAsync(CancellationToken token = default) =>
        RunAsync(null, token);

    public static Task<TurboBoostBenchmarkResult> RunAsync(IProgress<double>? progress, CancellationToken token) =>
        RunAsync(progress, token, null, null);

    public static async Task<TurboBoostBenchmarkResult> RunAsync(
        IProgress<double>? progress, CancellationToken token, TurboBoostBenchmarkTopology? topology,
        Func<Func<TurboBoostBenchmarkMemoryResult>, TurboBoostBenchmarkMemoryResult?>? runPinned)
    {
        token.ThrowIfCancellationRequested();
        long started = Stopwatch.GetTimestamp();
        int logicalProcessors = Environment.ProcessorCount;
        (int Workers, bool Avx2)[] modes = Avx2.IsSupported
            ? [(1, false), (logicalProcessors, false), (1, true), (logicalProcessors, true)]
            : [(1, false), (logicalProcessors, false)];
        double[][] samples = modes.Select(_ => new double[SamplesPerMode]).ToArray();
        var target = runPinned is not null ? topology?.MemoryTarget : null;
        int memoryModes = (target?.L3WorkingSetBytes > 0 ? 1 : 0) + (target?.RamWorkingSetBytes > 0 ? 2 : 0);
        int total = SamplesPerMode * modes.Length + ExtendedSamples * (1 + memoryModes);
        int completed = 0;
        void SampleCompleted()
        {
            completed++;
            progress?.Report(completed / (double)total);
        }

        // Rotate the order so that each mode samples different points in the thermal cycle.
        for (int round = 0; round < SamplesPerMode; round++)
        {
            for (int position = 0; position < modes.Length; position++)
            {
                int index = (round + position) % modes.Length;
                (int workers, bool avx2) = modes[index];
                token.ThrowIfCancellationRequested();
                samples[index][round] = await MeasureAsync(workers, avx2, token).ConfigureAwait(false);
                SampleCompleted();
            }
        }

        TurboBoostBenchmarkMetric game = await Task.Factory.StartNew(
            () => MeasureGame(SampleCompleted, token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .ConfigureAwait(false);
        TurboBoostBenchmarkMemoryResult? memory = null;
        if (target is not null && runPinned is not null)
        {
            // OnCpu is synchronous. Run allocation, first writes and measurement on the same
            // dedicated worker, so failure to restore affinity cannot affect a pool thread.
            memory = await Task.Factory.StartNew(
                () => runPinned(() => MeasureMemory(target, SampleCompleted, token)),
                token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            if (memory is not null && !memory.IsValidFor(target)) memory = null;
        }
        token.ThrowIfCancellationRequested();
        if (completed != total) progress?.Report(1);
        return new(WorkloadVersion, DateTimeOffset.UtcNow, logicalProcessors,
            Summarize(samples[0]), Summarize(samples[1]),
            Avx2.IsSupported ? Summarize(samples[2]) : null,
            Avx2.IsSupported ? Summarize(samples[3]) : null,
            topology, CurrentProtocol, Math.Max(1, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds), game, memory);
    }

    internal static TurboBoostBenchmarkScore Summarize(double[] samples)
    {
        double[] ordered = (double[])samples.Clone();
        Array.Sort(ordered);
        double median = ordered[ordered.Length / 2];
        return new(median, (ordered[^1] - ordered[0]) / median * 100);
    }

    private static async Task<double> MeasureAsync(int workers, bool avx2, CancellationToken token)
    {
        using var ready = new CountdownEvent(workers);
        using var start = new ManualResetEventSlim();
        var tasks = new List<Task<long>>(workers);
        long warmupEnd = 0;
        long deadline = 0;
        long[] batches;
        try
        {
            for (int worker = 0; worker < workers; worker++)
            {
                token.ThrowIfCancellationRequested();
                int seed = worker * Vector256<int>.Count + 1;
                tasks.Add(Task.Factory.StartNew(() =>
                {
                    ready.Signal();
                    start.Wait();
                    token.ThrowIfCancellationRequested();
                    return avx2
                        ? CountAvx2Batches(seed, warmupEnd, deadline, token)
                        : CountScalarBatches(seed, warmupEnd, deadline, token);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            }

            ready.Wait(token);
            warmupEnd = Stopwatch.GetTimestamp() + WarmupTicks;
            deadline = warmupEnd + SampleTicks;
        }
        finally
        {
            start.Set();
            batches = await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        int lanes = avx2 ? Vector256<int>.Count : 1;
        return batches.Sum() * IterationsPerBatch * lanes / Stopwatch.GetElapsedTime(warmupEnd, deadline).TotalSeconds;
    }

    private static long CountScalarBatches(int value, long warmupEnd, long deadline, CancellationToken token)
    {
        long batches = 0;
        long before = Stopwatch.GetTimestamp();
        while (before < deadline)
        {
            token.ThrowIfCancellationRequested();
            value = ScalarBatch(value);
            long after = Stopwatch.GetTimestamp();
            if (before >= warmupEnd && after <= deadline)
            {
                batches++;
            }
            before = after;
        }
        GC.KeepAlive(value);
        return batches;
    }

    private static long CountAvx2Batches(int seed, long warmupEnd, long deadline, CancellationToken token)
    {
        Vector256<int> value = Vector256.Create(seed, seed + 1, seed + 2, seed + 3, seed + 4, seed + 5, seed + 6, seed + 7);
        long batches = 0;
        long before = Stopwatch.GetTimestamp();
        while (before < deadline)
        {
            token.ThrowIfCancellationRequested();
            value = Avx2Batch(value);
            long after = Stopwatch.GetTimestamp();
            if (before >= warmupEnd && after <= deadline)
            {
                batches++;
            }
            before = after;
        }
        GC.KeepAlive(value.GetElement(0));
        return batches;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int ScalarBatch(int value)
    {
        unchecked
        {
            for (int i = 0; i < IterationsPerBatch; i++)
            {
                value = ((value << 7) ^ (int)((uint)value >> 9)) + 0x61C88647;
            }
        }
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector256<int> Avx2Batch(Vector256<int> value)
    {
        var increment = Vector256.Create(0x61C88647);
        for (int i = 0; i < IterationsPerBatch; i++)
        {
            value = Avx2.Add(Avx2.Xor(Avx2.ShiftLeftLogical(value, 7), Avx2.ShiftRightLogical(value, 9)), increment);
        }
        return value;
    }
}
