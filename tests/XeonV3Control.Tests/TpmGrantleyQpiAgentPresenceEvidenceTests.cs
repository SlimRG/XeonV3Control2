using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.App.Hardware;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TpmGrantleyQpiAgentPresenceEvidenceTests
{
    [TestMethod]
    public void DecodesSocketZeroFromHighByteAndLtAgentBitFour()
    {
        Assert.IsTrue(TpmGrantleyQpiAgentPresenceEvidence.TryDecodePeerParameter2(
            0xD3000000u,
            out byte socketId,
            out byte agentPresence,
            out string? error));

        Assert.IsNull(error);
        Assert.AreEqual((byte)0, socketId);
        Assert.AreEqual((byte)0xD3, agentPresence);
        Assert.IsTrue((agentPresence & TpmGrantleyQpiAgentPresenceEvidence.LtAgentBit) != 0);
    }

    [TestMethod]
    public void DecodesSocketOneFromByteTwoWithoutLtAgent()
    {
        Assert.IsTrue(TpmGrantleyQpiAgentPresenceEvidence.TryDecodePeerParameter2(
            0x00C30000u,
            out byte socketId,
            out byte agentPresence,
            out string? error));

        Assert.IsNull(error);
        Assert.AreEqual((byte)1, socketId);
        Assert.AreEqual((byte)0xC3, agentPresence);
        Assert.IsFalse((agentPresence & TpmGrantleyQpiAgentPresenceEvidence.LtAgentBit) != 0);
    }

    [TestMethod]
    public void RejectsZeroOrMultipleActiveParameter2Bytes()
    {
        Assert.IsFalse(TpmGrantleyQpiAgentPresenceEvidence.TryDecodePeerParameter2(
            0u, out _, out _, out string? zeroError));
        Assert.IsNotNull(zeroError);

        Assert.IsFalse(TpmGrantleyQpiAgentPresenceEvidence.TryDecodePeerParameter2(
            0x00110022u, out _, out _, out string? multipleError));
        Assert.IsNotNull(multipleError);
    }

    [TestMethod]
    public void CorrectTwoSocketLtAgentAdvertisementContradictsNodeOneTxtTarget()
    {
        TpmGrantleyQpiAgentPresenceSnapshot seesSocket1 =
            TpmGrantleyQpiAgentPresenceEvidence.BuildSnapshot(
                0, 127, 0, 8, 0x12348086u, 0x06000000u, 6, true, 0x00C30000u);
        TpmGrantleyQpiAgentPresenceSnapshot seesSocket0 =
            TpmGrantleyQpiAgentPresenceEvidence.BuildSnapshot(
                128, 255, 0, 8, 0x12348086u, 0x06000000u, 6, true, 0xD3000000u);

        TpmGrantleyQpiAgentPresenceCorrelation correlation =
            TpmGrantleyQpiAgentPresenceEvidence.BuildCorrelation(
                new[] { seesSocket1, seesSocket0 },
                legacyMasterNodeId: 0,
                socket0NodeId: 0,
                socket1NodeId: 1,
                txtTargetNodeIds: new byte[] { 1 },
                securityRouteMismatchObserved: true);

        Assert.IsTrue(correlation.EvidenceAvailable);
        Assert.IsTrue(correlation.AgentPresenceConsistentPerPeerSocket);
        CollectionAssert.AreEqual(new byte[] { 0 }, correlation.PeerSocketIdsAdvertisingLtAgent.ToArray());
        Assert.AreEqual((byte)0, correlation.LtAgentSocketId);
        Assert.AreEqual((byte)0, correlation.LtAgentNodeId);
        Assert.AreEqual(true, correlation.LtAgentMatchesLegacyMaster);
        Assert.AreEqual(true, correlation.LtAgentDiffersFromTxtTarget);
        Assert.IsTrue(correlation.EvidenceCompleteForTwoSocketConclusion);
        Assert.IsTrue(correlation.SecurityTargetContradictsAdvertisedLtAgent);
    }

    [TestMethod]
    public void NodeOneLtAgentAdvertisementDoesNotClaimContradiction()
    {
        TpmGrantleyQpiAgentPresenceSnapshot seesSocket1 =
            TpmGrantleyQpiAgentPresenceEvidence.BuildSnapshot(
                0, 127, 0, 8, 0x12348086u, 0x06000000u, 6, true, 0x00D30000u);
        TpmGrantleyQpiAgentPresenceSnapshot seesSocket0 =
            TpmGrantleyQpiAgentPresenceEvidence.BuildSnapshot(
                128, 255, 0, 8, 0x12348086u, 0x06000000u, 6, true, 0xC3000000u);

        TpmGrantleyQpiAgentPresenceCorrelation correlation =
            TpmGrantleyQpiAgentPresenceEvidence.BuildCorrelation(
                new[] { seesSocket1, seesSocket0 },
                legacyMasterNodeId: 0,
                socket0NodeId: 0,
                socket1NodeId: 1,
                txtTargetNodeIds: new byte[] { 1 },
                securityRouteMismatchObserved: true);

        Assert.AreEqual((byte)1, correlation.LtAgentSocketId);
        Assert.AreEqual((byte)1, correlation.LtAgentNodeId);
        Assert.AreEqual(false, correlation.LtAgentMatchesLegacyMaster);
        Assert.AreEqual(false, correlation.LtAgentDiffersFromTxtTarget);
        Assert.IsFalse(correlation.SecurityTargetContradictsAdvertisedLtAgent);
    }
}
