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

public sealed record TurboBoostBenchmarkResult(
    int WorkloadVersion,
    DateTimeOffset MeasuredAt,
    int LogicalProcessors,
    TurboBoostBenchmarkScore ScalarSingle,
    TurboBoostBenchmarkScore ScalarMulti,
    TurboBoostBenchmarkScore? Avx2Single,
    TurboBoostBenchmarkScore? Avx2Multi)
{
    [JsonIgnore]
    public bool IsValid =>
        WorkloadVersion == TurboBoostBenchmark.WorkloadVersion &&
        MeasuredAt != default && LogicalProcessors > 0 &&
        ScalarSingle is { IsValid: true } && ScalarMulti is { IsValid: true } &&
        (Avx2Single, Avx2Multi) is (null, null) or ({ IsValid: true }, { IsValid: true });
}

// The user labels the actual booted configuration, independently of any open BIOS image.
public sealed record TurboBoostMeasurement(string HardwareKey, string RuntimeKey, TurboBoostBenchmarkResult Result)
{
    [JsonIgnore]
    public bool IsValid => !string.IsNullOrWhiteSpace(HardwareKey) &&
        !string.IsNullOrWhiteSpace(RuntimeKey) && Result is { IsValid: true };

    public bool CanCompare(TurboBoostMeasurement? other) => other is { IsValid: true } && IsValid &&
        HardwareKey == other.HardwareKey && RuntimeKey == other.RuntimeKey &&
        Result.LogicalProcessors == other.Result.LogicalProcessors &&
        (Result.Avx2Single is null) == (other.Result.Avx2Single is null);
}

public sealed record TurboBoostComparison(TurboBoostMeasurement? Before, TurboBoostMeasurement? After)
{
    [JsonIgnore]
    public bool CanCompare => Before?.CanCompare(After) == true;

    // Signed percent change: 100 -> 125 is +25%, 100 -> 80 is -20%.
    public static double? GainPercent(TurboBoostBenchmarkScore? before, TurboBoostBenchmarkScore? after)
    {
        if (before is not { IsValid: true } || after is not { IsValid: true }) return null;
        double gain = (after.IterationsPerSecond / before.IterationsPerSecond - 1) * 100;
        return double.IsFinite(gain) ? gain : null;
    }
}

public static class TurboBoostBenchmark
{
    public const int WorkloadVersion = 2;
    internal const int SamplesPerMode = 5;
    private const int IterationsPerBatch = 16_384;
    private static readonly long WarmupTicks = Stopwatch.Frequency * 2 / 5;
    private static readonly long SampleTicks = Stopwatch.Frequency * 5 / 4;

    public static Task<TurboBoostBenchmarkResult> RunAsync(CancellationToken token = default) =>
        RunAsync(null, token);

    public static async Task<TurboBoostBenchmarkResult> RunAsync(
        IProgress<double>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int logicalProcessors = Environment.ProcessorCount;
        (int Workers, bool Avx2)[] modes = Avx2.IsSupported
            ? [(1, false), (logicalProcessors, false), (1, true), (logicalProcessors, true)]
            : [(1, false), (logicalProcessors, false)];
        double[][] samples = modes.Select(_ => new double[SamplesPerMode]).ToArray();
        int completed = 0;

        // Rotate the order so that each mode samples different points in the thermal cycle.
        for (int round = 0; round < SamplesPerMode; round++)
        {
            for (int position = 0; position < modes.Length; position++)
            {
                int index = (round + position) % modes.Length;
                (int workers, bool avx2) = modes[index];
                token.ThrowIfCancellationRequested();
                samples[index][round] = await MeasureAsync(workers, avx2, token).ConfigureAwait(false);
                completed++;
                progress?.Report(completed / (double)(SamplesPerMode * modes.Length));
            }
        }

        token.ThrowIfCancellationRequested();
        return new(WorkloadVersion, DateTimeOffset.UtcNow, logicalProcessors,
            Summarize(samples[0]), Summarize(samples[1]),
            Avx2.IsSupported ? Summarize(samples[2]) : null,
            Avx2.IsSupported ? Summarize(samples[3]) : null);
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
