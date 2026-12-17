using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class RaplLimitsTests
{
    // Power unit 1/8 W, energy unit 1/32 J, time unit 1/1024 s.
    private const ulong Units = 0x000A_0503;

    private static ulong Limit(uint watts, bool enabled, bool clamped, bool locked, int tau) =>
        watts | (enabled ? 1UL << 15 : 0UL) | (clamped ? 1UL << 16 : 0UL) | ((ulong)tau << 17) |
        (locked ? 1UL << 63 : 0UL);

    [TestMethod]
    public void DecodesUnitExponents()
    {
        RaplUnits units = RaplUnits.Decode(Units);
        Assert.AreEqual(3, units.PowerExponent);
        Assert.AreEqual(5, units.EnergyExponent);
        Assert.AreEqual(10, units.TimeExponent);
        Assert.AreEqual(0.125, units.PowerWatts);
        Assert.AreEqual(1.0 / 32, units.EnergyJoules);
        Assert.AreEqual(1.0 / 1024, units.TimeSeconds);
    }

    [TestMethod]
    public void DecodesLongTermPackageLimit()
    {
        ulong package = Limit(1600, enabled: true, clamped: false, locked: true, tau: 56);
        RaplPowerLimit pl1 = new RaplReading(Units, package, 0).PackageLong;
        Assert.IsTrue(pl1.Enabled);
        Assert.IsFalse(pl1.Clamped);
        Assert.IsTrue(pl1.Locked);
        Assert.AreEqual(200.0, pl1.Watts);          // 1600 * 1/8 W
        Assert.AreEqual(20480.0, pl1.TauSeconds, 1e-9);
    }

    [TestMethod]
    public void DecodesShortTermPackageLimitFromUpperHalf()
    {
        ulong package = (ulong)2000 << 32 | (1UL << 47) | (1UL << 48) | ((ulong)28 << 49);
        RaplPowerLimit pl2 = new RaplReading(Units, package, 0).PackageShort;
        Assert.IsTrue(pl2.Enabled);
        Assert.IsTrue(pl2.Clamped);
        Assert.IsFalse(pl2.Locked);
        Assert.AreEqual(250.0, pl2.Watts);          // 2000 * 1/8 W
        Assert.AreEqual(262144.0, pl2.TauSeconds, 1e-9);
    }

    [TestMethod]
    public void DecodesPackageInfoAndFractionalTimeWindow()
    {
        var reading = new RaplReading(Units, 0x6EUL << 17, 0xFFFF_FFFF_FFFF_8488);
        Assert.AreEqual(145.0, reading.ThermalSpecWatts);
        Assert.AreEqual(28.0, reading.PackageLong.TauSeconds);
        Assert.AreEqual(1.0 / 2147483648, RaplUnits.Decode(0x1F00).EnergyJoules);
        Assert.AreEqual(1.75 * 2147483648, RaplPowerLimit.Decode(0x7FUL << 49, default, false).TauSeconds);
    }

    [TestMethod]
    public void ZeroRawValuesDecodeToZeroWithoutThrowing()
    {
        var reading = new RaplReading(0, 0, 0);
        Assert.AreEqual(1.0, reading.Unit.PowerWatts);   // exponent 0 -> 1 W
        Assert.AreEqual(0.0, reading.PackageLong.Watts);
        Assert.IsFalse(reading.PackageLong.Enabled);
        Assert.IsFalse(reading.PackageLong.Locked);
        Assert.AreEqual(0.0, reading.ThermalSpecWatts);
    }
}
