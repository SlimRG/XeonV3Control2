using System.Numerics;
using System.Runtime.Intrinsics.X86;
using XeonV3Control.Core;

namespace XeonV3Control.App.Hardware;

/// <summary>
/// Reads Intel digital thermal sensors from every package and physical core.
/// Each core is sampled on its lowest logical processor and deduplicated by
/// the x2APIC core id so SMT siblings do not produce duplicate rows.
/// </summary>
internal sealed class CpuTemperatureProvider
{
    private readonly ThrottleStopDriver driver;

    internal CpuTemperatureProvider(ThrottleStopDriver driver) =>
        this.driver = driver ?? throw new ArgumentNullException(nameof(driver));

    internal IReadOnlyList<SensorSample> Read(DateTimeOffset now)
    {
        ulong target = driver.ReadVoltageMsr(CpuThermal.TemperatureTarget);
        int smtShift = BitOperations.TrailingZeroCount((uint)(X86Base.CpuId(0xB, 0).Ebx & 0xFFFF));
        var samples = new List<SensorSample>();
        foreach (XeonPackageAffinity.Package package in XeonPackageAffinity.Topology())
        {
            XeonPackageAffinity.OnPackage(package, () =>
            {
                ulong packageStatus = driver.ReadVoltageMsr(CpuThermal.PackageThermStatus);
                samples.Add(new SensorSample(SensorKind.PackageTemperature, (int)package.Id, 0,
                    CpuThermal.Temperature(packageStatus, target), now));
                foreach (XeonPackageAffinity.Cpu cpu in package.Processors)
                {
                    XeonPackageAffinity.OnCpu(cpu, () =>
                    {
                        int core = (int)((uint)X86Base.CpuId(0xB, 0).Edx >> smtShift);
                        if (samples.Any(sample => sample.Kind == SensorKind.CoreTemperature &&
                                sample.Package == (int)package.Id && sample.Index == core))
                            return 0;
                        ulong coreStatus = driver.ReadVoltageMsr(CpuThermal.ThermStatus);
                        samples.Add(new SensorSample(SensorKind.CoreTemperature, (int)package.Id, core,
                            CpuThermal.Temperature(coreStatus, target), now));
                        return 0;
                    });
                }
                return 0;
            });
        }
        return samples;
    }
}
