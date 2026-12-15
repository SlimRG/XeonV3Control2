using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class Nct5532FanCurveTests
{
    private static byte[] Bank(int[] temperatures, int[] duties, int critical)
    {
        byte[] bank = new byte[Nct5532FanCurve.BankSize];
        for (int i = 0; i < 4; i++)
        {
            bank[Nct5532FanCurve.TemperatureIndices[i]] = (byte)temperatures[i];
            bank[Nct5532FanCurve.DutyIndices[i]] = (byte)duties[i];
        }
        bank[Nct5532FanCurve.CriticalIndex] = (byte)critical;
        return bank;
    }

    [TestMethod]
    public void DecodesHardwarePointsAndCritical()
    {
        FanCurve curve = Nct5532FanCurve.Decode(Bank([35, 50, 65, 80], [25, 40, 60, 85], 90));
        CollectionAssert.AreEqual(
            new[] { new FanCurvePoint(35, 25), new FanCurvePoint(50, 40), new FanCurvePoint(65, 60), new FanCurvePoint(80, 85) },
            curve.Points.ToArray());
        Assert.AreEqual(90, curve.CriticalTemperature);
    }

    [TestMethod]
    public void RejectsInvalidBank()
    {
        Assert.ThrowsExactly<ArgumentException>(() => Nct5532FanCurve.Decode(Bank([50, 40, 65, 80], [25, 40, 60, 85], 90)));
        Assert.ThrowsExactly<ArgumentException>(() => Nct5532FanCurve.Decode(Bank([35, 50, 65, 80], [25, 40, 60, 85], 80)));
    }

    [TestMethod]
    public void EncodesCurveOntoExistingThresholds()
    {
        byte[] bank = Bank([35, 50, 65, 80], [25, 40, 60, 85], 90);
        FanCurve curve = FanCurve.Create(
            [new(30, 20), new(45, 40), new(60, 60), new(75, 80), new(85, 90)], 95);
        byte[] encoded = Nct5532FanCurve.Encode(curve, bank);
        CollectionAssert.AreEqual(new[] { 35, 50, 65, 80 },
            Nct5532FanCurve.TemperatureIndices.Select(i => (int)encoded[i]).ToArray());
        CollectionAssert.AreEqual(curve.SampleToHardware([35, 50, 65, 80]),
            Nct5532FanCurve.DutyIndices.Select(i => (int)encoded[i]).ToArray());
        Assert.AreEqual(95, encoded[Nct5532FanCurve.CriticalIndex]);
        Assert.AreEqual(25, bank[Nct5532FanCurve.DutyIndices[0]]); // source untouched
    }
}
