using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class FanProfileCodecTests
{
    private static byte[] Block(int[] thresholds, int[] duties, int critical, byte flags)
    {
        byte[] buffer = new byte[64];
        "SLIMRG_FAN_CFG1"u8.CopyTo(buffer);
        for (int i = 0; i < 4; i++)
        {
            buffer[16 + i] = (byte)thresholds[i];
            buffer[20 + i] = (byte)duties[i];
        }
        buffer[24] = (byte)critical;
        buffer[25] = flags;
        return buffer;
    }

    [TestMethod]
    public void DecodesConfiguredBlock()
    {
        byte[] buffer = Block([35, 50, 65, 80], [25, 40, 60, 85], 90, FanProfileCodec.Configured);
        Assert.IsTrue(FanProfileCodec.TryDecode(buffer, out FanCurve curve));
        Assert.AreEqual(4, curve.Points.Count);
        Assert.AreEqual(new FanCurvePoint(50, 40), curve.Points[1]);
        Assert.AreEqual(90, curve.CriticalTemperature);
    }

    [TestMethod]
    public void UnconfiguredOrInvalidBlockIsRejected()
    {
        byte[] unconfigured = Block([35, 50, 65, 80], [25, 40, 60, 85], 90, 0);
        Assert.IsFalse(FanProfileCodec.TryDecode(unconfigured, out _));
        byte[] invalid = Block([35, 50, 65, 80], [25, 40, 60, 85], 70, FanProfileCodec.Configured);
        Assert.IsFalse(FanProfileCodec.TryDecode(invalid, out _));
        Assert.IsFalse(FanProfileCodec.TryDecode(new byte[64], out _));
    }

    [TestMethod]
    public void EncodesCurveOntoStoredThresholds()
    {
        byte[] buffer = Block([35, 50, 65, 80], [0, 0, 0, 0], 90, 0);
        FanCurve curve = FanCurve.Create(
            [new(30, 20), new(45, 40), new(60, 60), new(75, 80), new(85, 90)], 95);
        Assert.IsTrue(FanProfileCodec.TryEncode(curve, buffer));
        Assert.IsTrue(FanProfileCodec.TryDecode(buffer, out FanCurve decoded));
        CollectionAssert.AreEqual(
            new[] { 35, 50, 65, 80 }, decoded.Points.Select(p => p.Temperature).ToArray());
        CollectionAssert.AreEqual(
            curve.SampleToHardware([35, 50, 65, 80]), decoded.Points.Select(p => p.Duty).ToArray());
        Assert.AreEqual(95, decoded.CriticalTemperature);
    }
}
