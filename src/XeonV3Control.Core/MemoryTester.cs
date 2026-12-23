using System.Diagnostics;

namespace XeonV3Control.Core;

/// <summary>Outcome of a memory stability run.</summary>
public sealed record MemoryTestResult(ulong BytesTested, long Errors, int Passes, double MegabytesPerSecond);

/// <summary>
/// Pattern-based memory test over a caller-owned buffer: solid, alternating and
/// pseudo-random patterns are written and read back. It never touches memory
/// outside the supplied span.
/// </summary>
public static class MemoryTester
{
    public static MemoryTestResult Run(Span<byte> buffer, int passes = 1, uint seed = 0x5A17,
        CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(passes);
        if (buffer.IsEmpty) throw new ArgumentException("The buffer is empty.", nameof(buffer));
        var stopwatch = Stopwatch.StartNew();
        long errors = 0;
        for (int pass = 0; pass < passes; ++pass)
        {
            token.ThrowIfCancellationRequested();
            errors += Check(buffer, 0x00, token);
            errors += Check(buffer, 0xFF, token);
            errors += Check(buffer, 0xAA, token);
            errors += Check(buffer, 0x55, token);
            errors += CheckRandom(buffer, ref seed, token);
        }
        stopwatch.Stop();
        double megabytes = buffer.Length * (double)passes * 5 / (1024 * 1024);
        double seconds = Math.Max(stopwatch.Elapsed.TotalSeconds, 1e-9);
        return new((ulong)buffer.Length * (ulong)passes * 5, errors, passes, megabytes / seconds);
    }

    private static long Check(Span<byte> buffer, byte pattern, CancellationToken token)
    {
        buffer.Fill(pattern);
        long errors = 0;
        foreach (byte value in buffer)
        {
            if (value != pattern) ++errors;
        }
        token.ThrowIfCancellationRequested();
        return errors;
    }

    private static long CheckRandom(Span<byte> buffer, ref uint seed, CancellationToken token)
    {
        uint start = seed;
        uint state = start;
        for (int index = 0; index < buffer.Length; ++index)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            buffer[index] = (byte)state;
        }
        long errors = 0;
        state = start;
        for (int index = 0; index < buffer.Length; ++index)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            if (buffer[index] != (byte)state) ++errors;
        }
        seed = state;
        token.ThrowIfCancellationRequested();
        return errors;
    }
}
