using System.Globalization;

namespace XeonV3Control.Core;

public readonly record struct FivrBootSetpoint(string Socket, uint Code)
{
    public double Volts => UndervoltVccin.ToVolts(Code);
}

/// <summary>Reads accepted setpoints from legacy Unlock boot messages without interpreting error codes.</summary>
public static class FivrBootSetpoints
{
    public static IEnumerable<FivrBootSetpoint> ReadLegacy(string report)
    {
        foreach (string line in report.Split('\n'))
        {
            const string heading = "Bug FIVR: ";
            if (!line.StartsWith(heading, StringComparison.Ordinal)) continue;
            foreach (string item in line[heading.Length..].TrimEnd().Split(" / "))
            {
                ReadOnlySpan<char> status = item;
                if (status.Length == 13 && status.StartsWith("CPU", StringComparison.Ordinal) &&
                    status[3] is >= '0' and <= '3' && status[4..10].SequenceEqual(" ok 0x") &&
                    uint.TryParse(status[10..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint code) &&
                    code is >= UndervoltVccin.Minimum and <= UndervoltVccin.Maximum)
                {
                    yield return new FivrBootSetpoint(item[..4], code);
                }
            }
        }
    }
}
