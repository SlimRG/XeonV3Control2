using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class DfxVisibilityTransactionTests
{
    [TestMethod]
    public void RestoresOriginalAfterSuccessfulCapture()
    {
        uint register = 0x5F0;
        uint captured = uint.MaxValue;
        var writes = new List<uint>();
        var report = new DfxVisibilityWindow();
        DfxVisibilityTransaction.Run(0x5F0, () => register,
            value => { writes.Add(value); register = value; }, () => captured = register, report);
        Assert.AreEqual(0x5B0u, captured);
        Assert.AreEqual(0x5F0u, register);
        CollectionAssert.AreEqual(new uint[] { 0x5B0, 0x5F0 }, writes);
        Assert.IsTrue(report.RestoreVerified);
    }

    [TestMethod]
    public void LockedVisibilityDoesNotCapture()
    {
        int captures = 0;
        var report = new DfxVisibilityWindow();
        DfxVisibilityTransaction.Run(0x5F0, () => 0x5F0, _ => { }, () => captures++, report);
        Assert.AreEqual(0, captures);
        Assert.IsFalse(report.VisibilityBitCleared);
        Assert.IsTrue(report.RestoreVerified);
    }

    [TestMethod]
    public void CaptureFailureStillRestores()
    {
        uint register = 0x5F0;
        var report = new DfxVisibilityWindow();
        Assert.Throws<IOException>(() => DfxVisibilityTransaction.Run(0x5F0, () => register,
            value => register = value, () => throw new IOException("capture failed"), report));
        Assert.AreEqual(0x5F0u, register);
        Assert.IsTrue(report.RestoreVerified);
    }

    [TestMethod]
    public void WriteFailureAfterHardwareChangeStillRestores()
    {
        uint register = 0x5F0;
        var report = new DfxVisibilityWindow();
        Assert.Throws<IOException>(() => DfxVisibilityTransaction.Run(0x5F0, () => register, value =>
        {
            register = value;
            if (value == 0x5B0) throw new IOException("partial write failed");
        }, () => Assert.Fail("capture must not run"), report));
        Assert.AreEqual(0x5F0u, register);
        Assert.IsTrue(report.RestoreVerified);
    }

    [TestMethod]
    public void RestorationFailureIsReportedAlongsideCaptureFailure()
    {
        uint register = 0x5F0;
        var report = new DfxVisibilityWindow();
        AggregateException error = Assert.Throws<AggregateException>(() => DfxVisibilityTransaction.Run(0x5F0,
            () => register, value =>
            {
                if (value == 0x5F0) throw new IOException("restore failed");
                register = value;
            }, () => throw new IOException("capture failed"), report));
        Assert.AreEqual(2, error.InnerExceptions.Count);
        Assert.IsFalse(report.RestoreVerified);
    }

    [TestMethod]
    [DataRow(0xFFFFFFFFu)]
    [DataRow(0x5B0u)]
    public void UnavailableOrChangedRegisterPreventsWrites(uint register)
    {
        int writes = 0;
        Assert.Throws<InvalidOperationException>(() => DfxVisibilityTransaction.Run(0x5F0, () => register,
            _ => writes++, () => Assert.Fail("capture must not run"), new DfxVisibilityWindow()));
        Assert.AreEqual(0, writes);
    }

    [TestMethod]
    public void AlreadyVisibleCaptureNeedsNoWrite()
    {
        int writes = 0;
        int captures = 0;
        var report = new DfxVisibilityWindow();
        DfxVisibilityTransaction.Run(0x5B0, () => 0x5B0, _ => writes++, () => captures++, report);
        Assert.AreEqual(0, writes);
        Assert.AreEqual(1, captures);
        Assert.IsTrue(report.RestoreVerified);
    }
}
