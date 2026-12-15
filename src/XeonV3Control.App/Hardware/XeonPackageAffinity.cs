using System.Buffers.Binary;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace XeonV3Control.App.Hardware;

internal static class XeonPackageAffinity
{
    private const int RelationProcessorPackage = 3;
    private const int ErrorInsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential)]
    private struct GroupAffinity { public ulong Mask; public ushort Group; public ushort Reserved0, Reserved1, Reserved2; }
    internal readonly record struct Cpu(ushort Group, int Index);
    internal sealed record Package(uint Id, Cpu[] Processors);
    internal readonly record struct RatioLimits(int ReportedCoreCount, ulong Msr1Ad, ulong? Msr1Ae, ulong Msr1Af)
    {
        internal bool OverrideEnabled => (Msr1Af & (1UL << 63)) != 0;

        internal int RatioForActiveCores(int activeCores)
        {
            if (activeCores < 1 || activeCores > ReportedCoreCount)
                throw new ArgumentOutOfRangeException(nameof(activeCores));

            ulong register = activeCores switch
            {
                <= 8 => Msr1Ad,
                <= 16 => Msr1Ae ?? throw new InvalidDataException("Missing MSR 0x1AE."),
                _ => Msr1Af
            };
            return (int)((register >> (8 * ((activeCores - 1) % 8))) & 0xFF);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, nint buffer, ref uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadGroupAffinity(nint thread, ref GroupAffinity affinity, out GroupAffinity previous);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    internal static Package[] Topology()
    {
        uint size = 0;
        if (GetLogicalProcessorInformationEx(RelationProcessorPackage, 0, ref size) ||
            Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || size is 0 or > 1024 * 1024)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        nint buffer = Marshal.AllocHGlobal(checked((int)size));
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationProcessorPackage, buffer, ref size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            byte[] data = new byte[checked((int)size)]; Marshal.Copy(buffer, data, 0, data.Length);
            var packages = new List<Package>(); var seen = new HashSet<Cpu>();
            for (int offset = 0; offset < data.Length;)
            {
                if (data.Length - offset < 32) throw new InvalidDataException("CPU topology truncated.");
                int type = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
                int length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 4));
                int groups = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 30));
                if (type != RelationProcessorPackage || length < 32 || length > data.Length - offset ||
                    groups is < 1 or > 64 || 32 + groups * 16 > length)
                    throw new InvalidDataException("Invalid processor package topology.");
                var cpus = new List<Cpu>();
                for (int g = 0; g < groups; ++g)
                {
                    int pos = offset + 32 + 16 * g;
                    ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(pos));
                    ushort group = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 8));
                    while (mask != 0)
                    {
                        int bit = BitOperations.TrailingZeroCount(mask); mask &= mask - 1;
                        var cpu = new Cpu(group, bit);
                        if (!seen.Add(cpu)) throw new InvalidDataException("Duplicate logical processor.");
                        cpus.Add(cpu);
                    }
                }
                if (cpus.Count == 0) throw new InvalidDataException("Empty CPU package.");
                uint id = OnCpu(cpus[0], ReadPackageId);
                if (cpus.Any(cpu => OnCpu(cpu, ReadPackageId) != id)) throw new InvalidDataException("Windows/CPUID package topology mismatch.");
                packages.Add(new(id, cpus.ToArray())); offset += length;
            }
            if (packages.Count is < 1 or > 4 || packages.Select(p => p.Id).Distinct().Count() != packages.Count)
                throw new NotSupportedException("Unsupported or ambiguous CPU topology.");
            return packages.OrderBy(p => p.Id).ToArray();
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static T OnCpu<T>(Cpu cpu, Func<T> action)
    {
        var mask = new GroupAffinity { Group = cpu.Group, Mask = 1UL << cpu.Index };
        nint thread = GetCurrentThread();
        if (!SetThreadGroupAffinity(thread, ref mask, out GroupAffinity original))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Exception? failure = null;
        try { return action(); }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            // Restore the original affinity. A failure here must not hide the screening
            // error (for example UnstableException), so it is raised only on its own.
            if (!SetThreadGroupAffinity(thread, ref original, out _) && failure is null)
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }
    private static uint ReadPackageId()
    {
        ThrottleStopDriver.ValidateVoltageCpu();
        if ((uint)X86Base.CpuId(0, 0).Eax < 0xB) throw new NotSupportedException("CPUID topology unavailable.");
        var r = X86Base.CpuId(0xB, 1);
        int shift = r.Eax & 31;
        if (((r.Ecx >> 8) & 255) != 2 || r.Ebx == 0 || shift == 0)
            throw new NotSupportedException("CPUID package ID unavailable.");
        return (uint)r.Edx >> shift;
    }
    internal static T OnPackage<T>(Package package, Func<T> action) => OnCpu(package.Processors[0], () =>
    {
        if (ReadPackageId() != package.Id) throw new IOException("CPU package affinity changed.");
        return action();
    });

    internal static RatioLimits ReadRatios(ThrottleStopDriver driver)
    {
        int smt = Math.Max(1, X86Base.CpuId(0xB, 0).Ebx & 65535);
        int logical = X86Base.CpuId(0xB, 1).Ebx & 65535;
        int coreCount = logical / smt;
        if (coreCount is < 1 or > 18)
            throw new InvalidDataException($"Unsupported core count: {coreCount}.");
        return new RatioLimits(
            coreCount,
            driver.ReadVoltageMsr(0x1AD),
            coreCount > 8 ? driver.ReadVoltageMsr(0x1AE) : null,
            driver.ReadVoltageMsr(0x1AF));
    }
}
