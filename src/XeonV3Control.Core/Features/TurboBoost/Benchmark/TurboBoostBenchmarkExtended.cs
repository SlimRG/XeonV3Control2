using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace XeonV3Control.Core;

public static partial class TurboBoostBenchmark
{
    private const int ExtendedSamples = 3;
    private const int ExtendedWarmupMs = 150;
    private const int ExtendedSampleMs = 500;
    private const uint InputSeed = 0x23A9B17D;
    private const int GameEntities = 2_048;
    private const int ChaseBatch = 4_096;
    private const int ReadBatch = 32_768;
    internal const int LineInts = TurboBoostBenchmarkMemoryTarget.CacheLineBytes / sizeof(int);

    internal static TurboBoostBenchmarkMemoryResult MeasureMemory(
        TurboBoostBenchmarkMemoryTarget target, Action sampleCompleted, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var data = new int[Math.Max(target.L3WorkingSetBytes, target.RamWorkingSetBytes) / sizeof(int)];
        TurboBoostBenchmarkMetric? l3 = null;
        TurboBoostBenchmarkMetric? ramBandwidth = null;
        TurboBoostBenchmarkMetric? ramLatency = null;
        if (target.L3WorkingSetBytes > 0)
            l3 = MeasureLatency(data, target.L3WorkingSetBytes, sampleCompleted, token);
        if (target.RamWorkingSetBytes > 0)
        {
            // Write every page under the pinned worker before timing reads. The OS still
            // controls physical placement, so these results have no locality claim.
            for (int first = 0; first < data.Length; first += ReadBatch)
            {
                token.ThrowIfCancellationRequested();
                for (int i = first; i < Math.Min(first + ReadBatch, data.Length); i++)
                    data[i] = unchecked((int)(InputSeed + (uint)i * 0x61C88647u));
            }
            int offset = 0;
            uint checksum = 0;
            ramBandwidth = MeasureExtended(() =>
            {
                int count = Math.Min(ReadBatch, data.Length - offset);
                checksum ^= ReadSequential(data, offset, count);
                offset += count;
                if (offset == data.Length) offset = 0;
                return count * sizeof(int);
            }, bytesPerSecond => bytesPerSecond / 1e9, sampleCompleted, token);
            GC.KeepAlive(checksum);
            ramLatency = MeasureLatency(data, target.RamWorkingSetBytes, sampleCompleted, token);
        }
        return new(l3, ramBandwidth, ramLatency);
    }

    private static TurboBoostBenchmarkMetric MeasureLatency(
        int[] data, int workingSetBytes, Action sampleCompleted, CancellationToken token)
    {
        int lines = workingSetBytes / TurboBoostBenchmarkMemoryTarget.CacheLineBytes;
        BuildMemoryChain(data, lines, token);
        int current = 0;
        // Touch the full ring before the first timed sample, not just the warmup prefix.
        for (int i = 0; i < lines; i += ChaseBatch)
        {
            token.ThrowIfCancellationRequested();
            current = Chase(data, current, Math.Min(ChaseBatch, lines - i));
        }
        var metric = MeasureExtended(() =>
        {
            current = Chase(data, current, ChaseBatch);
            return ChaseBatch;
        }, loadsPerSecond => 1e9 / loadsPerSecond, sampleCompleted, token);
        GC.KeepAlive(current);
        return metric;
    }

    internal static void BuildMemoryChain(int[] data, int lines, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Shuffle a compact line-index array; each line in the result has exactly
        // one successor. There are no stride-based shortcuts or independent loads.
        var order = new int[lines];
        for (int i = 1; i < lines; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            order[i] = i;
        }
        uint random = InputSeed;
        for (int i = lines - 1; i > 0; i--)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int j = (int)(NextInput(ref random) % (uint)(i + 1));
            (order[i], order[j]) = (order[j], order[i]);
        }
        for (int i = 0; i < lines - 1; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            data[order[i] * LineInts] = order[i + 1] * LineInts;
        }
        data[order[^1] * LineInts] = order[0] * LineInts;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int Chase(int[] data, int current, int count)
    {
        for (int i = 0; i < count; i++) current = data[current];
        return current;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static uint ReadSequential(int[] data, int offset, int count)
    {
        unchecked
        {
            uint a = 0, b = 0, c = 0, d = 0;
            int end = offset + count;
            for (int i = offset; i < end; i += 4)
            {
                a += (uint)data[i];
                b += (uint)data[i + 1];
                c += (uint)data[i + 2];
                d += (uint)data[i + 3];
            }
            return a + b + c + d;
        }
    }

    internal static TurboBoostBenchmarkMetric MeasureGame(Action sampleCompleted, CancellationToken token)
    {
        var game = new GameState();
        uint checksum = 0;
        var metric = MeasureExtended(() =>
        {
            checksum = unchecked(checksum + game.Step());
            return 1;
        }, stepsPerSecond => stepsPerSecond, sampleCompleted, token, () => game = new());
        GC.KeepAlive(checksum);
        return metric;
    }

    internal static uint GameChecksum(int steps)
    {
        var game = new GameState();
        uint checksum = 0;
        for (int i = 0; i < steps; i++) checksum = unchecked(checksum + game.Step());
        return checksum;
    }

    private sealed class GameState
    {
        private const int CellsPerAxis = 32;
        private const int WorldMask = 0xFFFF;
        private readonly (int X, int Y, int Vx, int Vy)[] entities = new (int, int, int, int)[GameEntities];
        private readonly int[] occupancy = new int[CellsPerAxis * CellsPerAxis];
        private uint input = InputSeed;

        internal GameState()
        {
            for (int i = 0; i < entities.Length; i++)
                entities[i] = ((int)NextInput(ref input) & WorldMask, (int)NextInput(ref input) & WorldMask,
                    (int)(NextInput(ref input) % 129) - 64, (int)(NextInput(ref input) % 129) - 64);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal uint Step()
        {
            // Fixed-step movement, a broad-phase occupancy grid, branchy steering,
            // and camera culling: a synthetic CPU simulation, without GPU or rendering.
            Array.Clear(occupancy);
            foreach (var entity in entities) occupancy[Cell(entity.X, entity.Y)]++;
            int cameraX = (int)NextInput(ref input) & WorldMask;
            int cameraY = (int)NextInput(ref input) & WorldMask;
            uint visible = 0;
            for (int i = 0; i < entities.Length; i++)
            {
                ref var entity = ref entities[i];
                int x = entity.X;
                int y = entity.Y;
                int vx = entity.Vx;
                int vy = entity.Vy;
                if (occupancy[Cell(x, y)] > 3)
                {
                    vx = -vx;
                    vy = -vy;
                }
                else
                {
                    int choice = (int)NextInput(ref input) & 7;
                    vx = Math.Clamp(vx + choice - 3, -64, 64);
                    vy = Math.Clamp(vy + 3 - choice, -64, 64);
                }
                x = (x + vx) & WorldMask;
                y = (y + vy) & WorldMask;
                entity = (x, y, vx, vy);
                if (Math.Abs(x - cameraX) < 8_192 && Math.Abs(y - cameraY) < 8_192)
                    visible = unchecked(visible + (uint)((x << 16) | y));
            }
            return visible;
        }

        private static int Cell(int x, int y) => ((y >> 11) * CellsPerAxis) + (x >> 11);
    }

    private static uint NextInput(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    private static TurboBoostBenchmarkMetric MeasureExtended(
        Func<int> batch, Func<double, double> convert, Action sampleCompleted, CancellationToken token,
        Action? reset = null)
    {
        var samples = new double[ExtendedSamples];
        for (int i = 0; i < samples.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            long warmup = Stopwatch.GetTimestamp() + Stopwatch.Frequency * ExtendedWarmupMs / 1_000;
            while (Stopwatch.GetTimestamp() < warmup)
            {
                token.ThrowIfCancellationRequested();
                batch();
            }
            reset?.Invoke();
            long start = Stopwatch.GetTimestamp();
            long end = start + Stopwatch.Frequency * ExtendedSampleMs / 1_000;
            long units = 0;
            long now = start;
            while (now < end)
            {
                token.ThrowIfCancellationRequested();
                int measured = batch();
                now = Stopwatch.GetTimestamp();
                if (now <= end) units += measured;
            }
            samples[i] = convert(units / Stopwatch.GetElapsedTime(start, end).TotalSeconds);
            sampleCompleted();
        }
        var summary = Summarize(samples);
        return new(summary.IterationsPerSecond, summary.SpreadPercent);
    }
}
