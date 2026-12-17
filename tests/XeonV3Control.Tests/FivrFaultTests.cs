using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class FivrFaultTests
{
    [TestMethod]
    public void RejectsFailedWriteEvenWhenAnEarlierReadHadBitZeroSet()
    {
        Assert.IsNotNull(FivrFaultStatus.WriteError(0x1_00000000));
        Assert.IsNotNull(FivrFaultStatus.WriteError(1UL << 63));
        Assert.IsNull(FivrFaultStatus.WriteError(0));
        Assert.AreEqual("Enabled", FivrFaultStatus.Decode(1).Status);
        Assert.AreEqual("Disabled", FivrFaultStatus.Decode(2).Status);
        Assert.AreEqual(true, FivrFaultStatus.Decode(3).EfficiencyEnabled);
    }

    [TestMethod]
    public void ZeroReservedBusyAndRejectedResponsesAreInconclusive()
    {
        foreach (ulong value in new ulong[] { 0, 5, 0x1_00000001, 0x80000000_00000001 })
        {
            FivrFaultStatus status = FivrFaultStatus.Decode(value);
            Assert.IsNull(status.FaultsEnabled);
            Assert.IsNull(status.EfficiencyEnabled);
            Assert.IsNotNull(status.Detail);
        }
    }
}
