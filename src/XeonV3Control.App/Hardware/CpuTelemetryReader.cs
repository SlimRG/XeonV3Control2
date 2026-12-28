using System.Diagnostics;
using XeonV3Control.Core;

namespace XeonV3Control.App.Hardware;

internal sealed record CpuTelemetryPackage(
    uint PackageId, int? TemperatureC, double? PowerWatts, double? Pl1Watts, double? Pl2Watts);

/// <summary>Reads package temperature and energy-derived power from the already opened driver.</summary>
internal sealed class CpuTelemetryReader
{
    private readonly ThrottleStopDriver driver;
    private readonly CpuTemperatureProvider temperatures;
    private readonly Dictionary<uint, (ulong Energy, long Ticks)> previous = [];

    internal CpuTelemetryReader(ThrottleStopDriver driver)
    {
        this.driver = driver ?? throw new ArgumentNullException(nameof(driver));
        temperatures = new CpuTemperatureProvider(driver);
    }

    internal IReadOnlyList<CpuTelemetryPackage> Read()
    {
        var tempSamples = temperatures.Read(DateTimeOffset.UtcNow)
            .Where(sample => sample.Kind == SensorKind.PackageTemperature).ToArray();
        var result = new List<CpuTelemetryPackage>();
        foreach (XeonPackageAffinity.Package package in XeonPackageAffinity.Topology())
        {
            XeonPackageAffinity.OnPackage(package, () =>
            {
                RaplUnits units = RaplUnits.Decode(driver.ReadVoltageMsr(0x606));
                ulong energy = driver.ReadVoltageMsr(0x611) & 0xFFFFFFFFUL;
                ulong limits = driver.ReadVoltageMsr(0x610);
                double pl1 = RaplPowerLimit.Decode(limits, units, longTerm: true).Watts;
                double pl2 = RaplPowerLimit.Decode(limits, units, longTerm: false).Watts;
                long ticks = Stopwatch.GetTimestamp();
                double? watts = null;
                if (previous.TryGetValue(package.Id, out var last) && energy >= last.Energy && ticks > last.Ticks)
                {
                    double seconds = (ticks - last.Ticks) / (double)Stopwatch.Frequency;
                    if (seconds >= 0.05) watts = (energy - last.Energy) * units.EnergyJoules / seconds;
                }
                previous[package.Id] = (energy, ticks);
                int? temperature = tempSamples
                    .Where(sample => sample.Package == (int)package.Id && sample.Value is not null)
                    .Select(sample => (int?)Math.Round(sample.Value!.Value)).FirstOrDefault();
                result.Add(new(package.Id, temperature, watts, pl1 > 0 ? pl1 : null, pl2 > 0 ? pl2 : null));
                return 0;
            });
        }
        return result;
    }
}
