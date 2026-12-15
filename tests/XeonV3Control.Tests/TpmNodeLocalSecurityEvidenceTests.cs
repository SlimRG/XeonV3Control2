using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.App.Hardware;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TpmNodeLocalSecurityEvidenceTests
{
    [TestMethod]
    public void RespondingControlsAndAllOnesSecurityOnBothPackagesRejectSimplePackageLocalBypass()
    {
        TpmNodeLocalSecurityCorrelation result = TpmNodeLocalSecurityEvidence.Build(new[]
        {
            Probe(0, true, false, false, true, true, true),
            Probe(1, true, false, false, true, true, true)
        });

        Assert.IsTrue(result.EvidenceAvailable);
        Assert.IsTrue(result.AllPackagesComplete);
        Assert.IsTrue(result.AllPackagesControlPathResponding);
        Assert.IsTrue(result.AllPackagesSecurityRangesAllOnes);
        Assert.IsFalse(result.PackageAffinityChangesSecurityVisibility);
        Assert.IsTrue(result.ControlPathRespondsWhileSecurityRangesDoNot);
        Assert.IsTrue(result.SimplePackageLocalSecurityBypassRejected);
    }

    [TestMethod]
    public void SecurityVisibilityDifferenceKeepsPackageLocalBypassOpen()
    {
        TpmNodeLocalSecurityCorrelation result = TpmNodeLocalSecurityEvidence.Build(new[]
        {
            Probe(0, true, true, false, false, true, false),
            Probe(1, true, false, false, true, true, true)
        });

        Assert.IsTrue(result.AnyTxtPublicResponse);
        Assert.IsTrue(result.PackageAffinityChangesSecurityVisibility);
        Assert.IsFalse(result.SimplePackageLocalSecurityBypassRejected);
    }

    [TestMethod]
    public void IncompletePackageDoesNotProduceConclusiveNegative()
    {
        TpmNodeLocalSecurityCorrelation result = TpmNodeLocalSecurityEvidence.Build(new[]
        {
            Probe(0, true, false, false, true, true, true),
            Probe(1, false, false, false, true, true, true)
        });

        Assert.IsFalse(result.AllPackagesComplete);
        Assert.IsFalse(result.AllPackagesControlPathResponding);
        Assert.IsFalse(result.ControlPathRespondsWhileSecurityRangesDoNot);
        Assert.IsFalse(result.SimplePackageLocalSecurityBypassRejected);
    }

    private static TpmNodeLocalSecurityApertureProbe Probe(
        uint packageId,
        bool complete,
        bool txtResponding,
        bool tpmResponding,
        bool txtAllOnes,
        bool tpmAllOnes,
        bool securityAllOnes) =>
        new(
            packageId,
            (ushort)packageId,
            0,
            packageId * 64,
            complete ? 0x7Fu : 0x3Fu,
            0x8086A701u,
            0x00000009u,
            0x0FFF0800u,
            txtResponding ? 0u : uint.MaxValue,
            uint.MaxValue,
            tpmResponding ? 0u : uint.MaxValue,
            uint.MaxValue,
            complete,
            complete,
            txtResponding,
            tpmResponding,
            txtAllOnes,
            tpmAllOnes,
            securityAllOnes,
            complete ? null : "incomplete");
}
