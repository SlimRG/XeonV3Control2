using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

internal static class TurboBoostBenchmarkWindows
{
    private const int RelationAll = 0xFFFF;
    private const int ErrorInsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential)]
    private struct GroupAffinity { public ulong Mask; public ushort Group; public ushort Reserved0, Reserved1, Reserved2; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, nint buffer, ref uint length);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadGroupAffinity(nint thread, out GroupAffinity affinity);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessGroupAffinity(nint process, ref ushort count, [Out] ushort[] groups);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(nint process, out ulong processMask, out ulong systemMask);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessDefaultCpuSets(nint process, [Out] uint[]? ids, uint capacity, out uint count);

    internal static async Task<TurboBoostBenchmarkResult> RunAsync(IProgress<double> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        TurboBoostBenchmarkTopology? topology = ReadTopology();
        var target = topology?.MemoryTarget;
        // The WinUI caller samples affinity on its own thread both times. A pool
        // worker may have a different primary processor group on a multi-group PC.
        TurboBoostBenchmarkResult result = await Task.Run(() => TurboBoostBenchmark.RunAsync(progress, token, topology,
            target is null ? null : measure => RunPinned(target, measure)), token);
        token.ThrowIfCancellationRequested();
        // If the visible configuration changed during the run, keep the raw scores
        // but do not offer a percentage comparison.
        if (topology is { ProcessAffinityKey: not null } && ReadTopology() != topology)
            return result with { Topology = topology with { ProcessAffinityKey = null } };
        return result;
    }

    private static TurboBoostBenchmarkTopology? ReadTopology()
    {
        if (!Environment.Is64BitProcess) return null;
        try
        {
            uint length = 0;
            if (GetLogicalProcessorInformationEx(RelationAll, 0, ref length) ||
                Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || length is 0 or > 1024 * 1024)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            uint capacity = length;
            nint buffer = Marshal.AllocHGlobal((int)capacity);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationAll, buffer, ref length))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (length == 0 || length > capacity) throw new InvalidDataException("Invalid topology buffer length.");
                var bytes = new byte[(int)length];
                Marshal.Copy(buffer, bytes, 0, bytes.Length);
                string? key = ReadAffinity(out ushort? group, out ulong mask);
                return TurboBoostBenchmarkTopologyReader.Parse(bytes, key, group, mask);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch (Exception error) when (error is Win32Exception or InvalidDataException or EntryPointNotFoundException)
        {
            AppLog.Error(error);
            return null;
        }
    }

    private static string? ReadAffinity(out ushort? group, out ulong mask)
    {
        group = null;
        mask = 0;
        nint process = GetCurrentProcess();
        if (!GetThreadGroupAffinity(GetCurrentThread(), out GroupAffinity primary) ||
            !GetProcessAffinityMask(process, out ulong processMask, out _) || processMask == 0)
            return null;
        group = primary.Group;
        mask = processMask & primary.Mask;
        if (mask == 0) return null;

        var groups = new ushort[64];
        ushort groupCount = (ushort)groups.Length;
        if (!GetProcessGroupAffinity(process, ref groupCount, groups) || groupCount == 0 || groupCount > groups.Length)
            return null;

        uint[] cpuSets = [];
        if (!GetProcessDefaultCpuSets(process, null, 0, out uint count))
        {
            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || count is 0 or > 4_096) return null;
            cpuSets = new uint[count];
            if (!GetProcessDefaultCpuSets(process, cpuSets, (uint)cpuSets.Length, out count) || count != cpuSets.Length)
                return null;
        }
        else if (count != 0) return null;
        return FormattableString.Invariant(
            $"G{primary.Group}:thread={primary.Mask:X}:process={processMask:X}:groups={Join(groups.Take(groupCount).Order())}:sets={Join(cpuSets.Order())}");

        static string Join<T>(IEnumerable<T> numbers) where T : IFormattable =>
            string.Join(',', numbers.Select(n => n.ToString(null, CultureInfo.InvariantCulture)));
    }

    private static TurboBoostBenchmarkMemoryResult? RunPinned(
        TurboBoostBenchmarkMemoryTarget target, Func<TurboBoostBenchmarkMemoryResult> measure)
    {
        try
        {
            return XeonPackageAffinity.OnCpu(new(target.Group, target.Cpu), measure);
        }
        catch (Exception error) when (error is Win32Exception or OutOfMemoryException)
        {
            AppLog.Error(error);
            return null;
        }
    }
}
