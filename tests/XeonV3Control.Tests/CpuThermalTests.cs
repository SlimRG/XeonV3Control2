using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class CpuThermalTests
{
    private const ulong Valid = 1UL << 31;

    [TestMethod]
    public void DecodesTemperatureFromTargetMinusReadout()
    {
        ulong target = 100UL << 16;            // TjMax 100 C
        ulong status = Valid | (30UL << 16);   // 30 C below TjMax
        Assert.AreEqual(100, CpuThermal.TjMax(target));
        Assert.AreEqual(30, CpuThermal.Readout(status));
        Assert.AreEqual(70, CpuThermal.Temperature(status, target));
    }

    [TestMethod]
    public void RejectsInvalidReadingAndMissingTarget()
    {
        ulong target = 100UL << 16;
        Assert.IsNull(CpuThermal.Temperature(30UL << 16, target));       // bit 31 clear
        Assert.IsNull(CpuThermal.Temperature(Valid | (30UL << 16), 0));  // no TjMax
    }

    [TestMethod]
    public void MasksReservedAndOtherBits()
    {
        ulong target = 0xFFFF_0000_0064_0000UL | (100UL << 16);
        ulong status = Valid | 0xFFFF_0000_0000_0000UL | (0x80UL << 16) | 0xFFFF;
        Assert.AreEqual(100, CpuThermal.TjMax(target));
        Assert.AreEqual(0, CpuThermal.Readout(status)); // 7-bit readout field
        Assert.AreEqual(100, CpuThermal.Temperature(status, target));
    }
}
