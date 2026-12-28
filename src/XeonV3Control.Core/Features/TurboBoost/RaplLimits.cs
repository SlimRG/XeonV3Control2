namespace XeonV3Control.Core;

/// <summary>
/// RAPL unit encoding from MSR 0x606 (power/energy/time exponents), as read by HardwareProbe.
/// </summary>
public readonly record struct RaplUnits(int PowerExponent, int EnergyExponent, int TimeExponent)
{
    public double PowerWatts => 1.0 / (1UL << PowerExponent);
    public double EnergyJoules => 1.0 / (1UL << EnergyExponent);
    public double TimeSeconds => 1.0 / (1UL << TimeExponent);

    public static RaplUnits Decode(ulong msr) =>
        new((int)(msr & 0xF), (int)((msr >> 8) & 0x1F), (int)((msr >> 16) & 0xF));
}

/// <summary>
/// Package power limit in MSR 0x610. Both limits share bit 63 (lock).
/// </summary>
public readonly record struct RaplPowerLimit(
    bool Enabled, bool Clamped, bool Locked, double Watts, double TauSeconds)
{
    public static RaplPowerLimit Decode(ulong msr, RaplUnits units, bool longTerm)
    {
        int wattsShift = longTerm ? 0 : 32;
        int enableBit = longTerm ? 15 : 47;
        int clampBit = longTerm ? 16 : 48;
        int tauShift = longTerm ? 17 : 49;
        double watts = ((msr >> wattsShift) & 0x7FFF) * units.PowerWatts;
        int window = (int)((msr >> tauShift) & 0x7F);
        double tau = (1UL << (window & 31)) * (1 + (window >> 5) / 4.0) * units.TimeSeconds;
        return new(
            Enabled: ((msr >> enableBit) & 1) != 0,
            Clamped: ((msr >> clampBit) & 1) != 0,
            Locked: (msr & (1UL << 63)) != 0,
            Watts: watts,
            TauSeconds: tau);
    }
}

/// <summary>
/// Raw RAPL MSRs of one package: 0x606 units, 0x610 package power limit, 0x614 package power info.
/// </summary>
public sealed record RaplReading(ulong Units, ulong PackageLimit, ulong PackageInfo)
{
    public RaplUnits Unit => RaplUnits.Decode(Units);
    public RaplPowerLimit PackageLong => RaplPowerLimit.Decode(PackageLimit, Unit, longTerm: true);
    public RaplPowerLimit PackageShort => RaplPowerLimit.Decode(PackageLimit, Unit, longTerm: false);
    public double ThermalSpecWatts => (PackageInfo & 0x7FFF) * Unit.PowerWatts;
}
