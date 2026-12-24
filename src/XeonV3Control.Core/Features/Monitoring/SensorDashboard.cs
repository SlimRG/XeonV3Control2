namespace XeonV3Control.Core;

public enum SensorKind { CoreTemperature, PackageTemperature, BoardTemperature, FanRpm }

public enum SensorHealth { Valid, Stale, Unavailable }

public readonly record struct SensorSample(
    SensorKind Kind, int Package, int Index, double? Value, DateTimeOffset Timestamp);

public readonly record struct SensorRow(
    SensorKind Kind, int Package, int Index, double? Value, SensorHealth Health);

/// <summary>
/// Keeps the newest sample per sensor and classifies it when the UI asks.
/// Nothing here touches hardware: providers push samples, the dashboard decides
/// what is current, stale or unavailable so the view layer stays dumb.
/// </summary>
public sealed class SensorDashboard
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(3);

    private readonly Dictionary<(SensorKind Kind, int Package, int Index), SensorSample> samples = [];

    public void Update(IEnumerable<SensorSample> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (SensorSample sample in values)
        {
            var key = (sample.Kind, sample.Package, sample.Index);
            if (!samples.TryGetValue(key, out SensorSample previous) || sample.Timestamp >= previous.Timestamp)
                samples[key] = sample;
        }
    }

    /// <summary>Rows ordered by kind, package and index, each with its health at <paramref name="now"/>.</summary>
    public IReadOnlyList<SensorRow> Snapshot(DateTimeOffset now)
    {
        return samples
            .OrderBy(entry => entry.Key.Kind)
            .ThenBy(entry => entry.Key.Package)
            .ThenBy(entry => entry.Key.Index)
            .Select(entry =>
            {
                SensorSample sample = entry.Value;
                SensorHealth health = sample.Value is null
                    ? SensorHealth.Unavailable
                    : now - sample.Timestamp > StaleAfter ? SensorHealth.Stale : SensorHealth.Valid;
                return new SensorRow(sample.Kind, sample.Package, sample.Index, sample.Value, health);
            })
            .ToArray();
    }
}
