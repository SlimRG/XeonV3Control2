using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.App.Hardware;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TpmPcuMcaTxtAgentEvidenceTests
{
    private const uint HaswellEpLeaf1Eax = 0x000306F2u;
    private const ulong Mc4Valid = 1UL << 63;

    [TestMethod]
    public void ValidHaswellEpTxt7dIsPositiveEvidence()
    {
        ulong status = Mc4Valid | (0x7DUL << 24) | 0x0406UL;
        TpmPcuMcaTxtAgentSnapshot snapshot = TpmPcuMcaTxtAgentEvidence.BuildSnapshot(
            0, 0, 0, 0, HaswellEpLeaf1Eax, true, 10, status);

        Assert.IsTrue(snapshot.HaswellEpModel3F);
        Assert.IsTrue(snapshot.Bank4Available);
        Assert.IsTrue(snapshot.ReadsSucceeded);
        Assert.IsTrue(snapshot.Mc4Valid);
        Assert.AreEqual((ushort)0x0406, snapshot.McaCode);
        Assert.AreEqual((byte)0x7D, snapshot.PcuModelSpecificErrorCode);
        Assert.IsTrue(snapshot.IntelTxtErrorClass);
        Assert.IsTrue(snapshot.MoreThanOneTxtAgentErrorObserved);
    }

    [TestMethod]
    public void Txt7dWithoutValidBitIsNotEvidence()
    {
        ulong status = (0x7DUL << 24) | 0x0406UL;
        TpmPcuMcaTxtAgentSnapshot snapshot = TpmPcuMcaTxtAgentEvidence.BuildSnapshot(
            0, 0, 0, 0, HaswellEpLeaf1Eax, true, 10, status);

        Assert.IsFalse(snapshot.Mc4Valid);
        Assert.IsFalse(snapshot.IntelTxtErrorClass);
        Assert.IsFalse(snapshot.MoreThanOneTxtAgentErrorObserved);
    }

    [TestMethod]
    public void Txt7dOnDifferentCpuModelIsNotHaswellEpEvidence()
    {
        ulong status = Mc4Valid | (0x7DUL << 24) | 0x0406UL;
        TpmPcuMcaTxtAgentSnapshot snapshot = TpmPcuMcaTxtAgentEvidence.BuildSnapshot(
            0, 0, 0, 0, 0x000306C3u, true, 10, status);

        Assert.IsFalse(snapshot.HaswellEpModel3F);
        Assert.IsTrue(snapshot.IntelTxtErrorClass);
        Assert.IsFalse(snapshot.MoreThanOneTxtAgentErrorObserved);
    }

    [TestMethod]
    public void MissingBank4CannotProducePositiveEvidence()
    {
        ulong status = Mc4Valid | (0x7DUL << 24) | 0x0406UL;
        TpmPcuMcaTxtAgentSnapshot snapshot = TpmPcuMcaTxtAgentEvidence.BuildSnapshot(
            0, 0, 0, 0, HaswellEpLeaf1Eax, true, 4, status);

        Assert.IsFalse(snapshot.Bank4Available);
        Assert.IsFalse(snapshot.ReadsSucceeded);
        Assert.IsFalse(snapshot.Mc4Valid);
        Assert.IsFalse(snapshot.MoreThanOneTxtAgentErrorObserved);
    }

    [TestMethod]
    public void NegativeCorrelationIsExplicitlyNonConclusive()
    {
        TpmPcuMcaTxtAgentSnapshot snapshot = TpmPcuMcaTxtAgentEvidence.BuildSnapshot(
            0, 0, 0, 0, HaswellEpLeaf1Eax, true, 10, 0UL);
        TpmPcuMcaTxtAgentCorrelation correlation = TpmPcuMcaTxtAgentEvidence.BuildCorrelation(new[] { snapshot });

        Assert.IsTrue(correlation.EvidenceAvailable);
        Assert.IsTrue(correlation.AllPackagesReadSucceeded);
        Assert.IsFalse(correlation.MoreThanOneTxtAgentErrorObserved);
        Assert.IsFalse(correlation.NegativeResultConclusive);
    }
}
