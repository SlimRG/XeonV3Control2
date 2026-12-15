using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.App.Hardware;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TpmGrantleyEarlyErrorEvidenceTests
{
    private const uint IntelIdentity = 0x12348086u;

    [TestMethod]
    public void ValidFirstIerrPcuSourceIsPositivePcuEvidence()
    {
        uint ierr = (1u << 8) | 0x44u;
        TpmGrantleyEarlyErrorSnapshot snapshot = TpmGrantleyEarlyErrorEvidence.BuildSnapshot(
            0, 127, IntelIdentity, IntelIdentity, ierr, 0, 0);

        Assert.IsTrue(snapshot.ReadsSucceeded);
        Assert.IsTrue(snapshot.FirstIerrSourceValid);
        Assert.AreEqual((byte)0x44, snapshot.FirstIerrSourceId);
        Assert.IsTrue(snapshot.PcuIerrSourceLogged);
        Assert.IsTrue(snapshot.PcuErrorSourceObserved);
    }

    [TestMethod]
    public void ValidSecondMcerrPcuSourceIsPositivePcuEvidence()
    {
        uint mcerr = (1u << 24) | (0x44u << 16);
        TpmGrantleyEarlyErrorSnapshot snapshot = TpmGrantleyEarlyErrorEvidence.BuildSnapshot(
            0, 127, IntelIdentity, IntelIdentity, 0, mcerr, 0);

        Assert.IsTrue(snapshot.SecondMcerrSourceValid);
        Assert.AreEqual((byte)0x44, snapshot.SecondMcerrSourceId);
        Assert.IsTrue(snapshot.PcuMcerrSourceLogged);
        Assert.IsTrue(snapshot.PcuErrorSourceObserved);
    }

    [TestMethod]
    public void PcuInternalIerrBitIsPositivePcuEvidence()
    {
        TpmGrantleyEarlyErrorSnapshot snapshot = TpmGrantleyEarlyErrorEvidence.BuildSnapshot(
            0, 127, IntelIdentity, IntelIdentity, 0, 0, 1u << 27);

        Assert.IsTrue(snapshot.PcuInternalIerrObserved);
        Assert.IsTrue(snapshot.PcuErrorSourceObserved);
    }

    [TestMethod]
    public void PcuSourceIdWithoutValidBitIsNotEvidence()
    {
        TpmGrantleyEarlyErrorSnapshot snapshot = TpmGrantleyEarlyErrorEvidence.BuildSnapshot(
            0, 127, IntelIdentity, IntelIdentity, 0x44u, 0, 0);

        Assert.IsFalse(snapshot.FirstIerrSourceValid);
        Assert.IsFalse(snapshot.PcuIerrSourceLogged);
        Assert.IsFalse(snapshot.PcuErrorSourceObserved);
    }

    [TestMethod]
    public void EmptyLogsRemainExplicitlyNonConclusive()
    {
        TpmGrantleyEarlyErrorSnapshot snapshot = TpmGrantleyEarlyErrorEvidence.BuildSnapshot(
            0, 127, IntelIdentity, IntelIdentity, 0, 0, 0);
        TpmGrantleyEarlyErrorCorrelation correlation =
            TpmGrantleyEarlyErrorEvidence.BuildCorrelation(new[] { snapshot });

        Assert.IsTrue(correlation.EvidenceAvailable);
        Assert.IsTrue(correlation.AllSnapshotsReadSucceeded);
        Assert.IsFalse(correlation.PcuErrorSourceObserved);
        Assert.IsFalse(correlation.SpecificTxtAgentFaultProven);
        Assert.IsFalse(correlation.NegativeResultConclusive);
    }
}
