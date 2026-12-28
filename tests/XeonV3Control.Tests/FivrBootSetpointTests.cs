using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class FivrBootSetpointTests
{
    [TestMethod]
    public void DecodesAnAcceptedSetpointButNotRejectionsOrMalformedValues()
    {
        const string report = "Bug FIVR: CPU0 ok 0x74D / CPU1 0x13 -> 0x02 / CPU2 ok 0x001 / CPU3 timeout\r\n";
        FivrBootSetpoint setpoint = FivrBootSetpoints.ReadLegacy(report).Single();
        Assert.AreEqual("CPU0", setpoint.Socket);
        Assert.AreEqual(0x74Du, setpoint.Code);
        Assert.AreEqual(1.8251953125, setpoint.Volts);
    }
}
