using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.App.Hardware;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TpmPchCpuSoftResetStrapEvidenceTests
{
    [TestMethod]
    public void SrdsClearSelectsDefaultProcessorConfiguration()
    {
        TpmPchCpuSoftResetStrapProbe result = TpmPchCpuSoftResetStrapEvidence.Build(
            softResetDataLock: 0x00000001u,
            softResetDataControl: 0x00000000u,
            softResetData: 0x00001234u);

        Assert.IsTrue(result.ReadComplete);
        Assert.IsTrue(result.SetStrapLocked);
        Assert.IsFalse(result.SoftResetDataSelected);
        Assert.AreEqual((ushort)0x1234, result.SetStrapData);
        Assert.IsTrue(result.DefaultProcessorConfigurationSelected);
        Assert.IsFalse(result.SoftwareOverrideActive);
    }

    [TestMethod]
    public void SrdsSetIdentifiesSoftwareSetStrapOverride()
    {
        TpmPchCpuSoftResetStrapProbe result = TpmPchCpuSoftResetStrapEvidence.Build(
            softResetDataLock: 0x00000001u,
            softResetDataControl: 0x00000001u,
            softResetData: 0xFFFF5234u);

        Assert.IsTrue(result.ReadComplete);
        Assert.IsTrue(result.SoftResetDataSelected);
        Assert.AreEqual((ushort)0x1234, result.SetStrapData);
        Assert.IsFalse(result.DefaultProcessorConfigurationSelected);
        Assert.IsTrue(result.SoftwareOverrideActive);
    }

    [TestMethod]
    public void AllOnesReadCannotClaimSoftwareOverride()
    {
        TpmPchCpuSoftResetStrapProbe result = TpmPchCpuSoftResetStrapEvidence.Build(
            softResetDataLock: uint.MaxValue,
            softResetDataControl: uint.MaxValue,
            softResetData: uint.MaxValue);

        Assert.IsFalse(result.ReadComplete);
        Assert.IsFalse(result.SetStrapLocked);
        Assert.IsFalse(result.SoftResetDataSelected);
        Assert.IsFalse(result.DefaultProcessorConfigurationSelected);
        Assert.IsFalse(result.SoftwareOverrideActive);
    }

    [TestMethod]
    public void ReadErrorCannotClaimSoftwareOverride()
    {
        TpmPchCpuSoftResetStrapProbe result = TpmPchCpuSoftResetStrapEvidence.Build(
            softResetDataLock: 1u,
            softResetDataControl: 1u,
            softResetData: 0x1234u,
            errors: new[] { "read failed" });

        Assert.IsFalse(result.ReadComplete);
        Assert.IsFalse(result.SoftwareOverrideActive);
        Assert.AreEqual(1, result.Errors.Count);
    }
}
