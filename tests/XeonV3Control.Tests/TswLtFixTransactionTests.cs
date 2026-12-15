using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TswLtFixTransactionTests
{
    [TestMethod]
    [DataRow(TswLtFixTransaction.Bit)]
    [DataRow(TswLtFixTransaction.AbortHintBit)]
    [DataRow(TswLtFixTransaction.ErrorLogBit)]
    public void TwoNodeCaptureRestoresBothInReverseOrder(uint bit)
    {
        uint requested = 0x200 ^ bit;
        uint[] registers = [0x200, 0x200];
        var writes = new List<(int, uint)>();
        var windows = new List<TswLtFixWindow>();
        bool applied = TswLtFixTransaction.Run([0x200, 0x200], i => registers[i], (i, value) =>
        {
            writes.Add((i, value)); registers[i] = value;
        }, () => CollectionAssert.AreEqual(new uint[] { requested, requested }, registers), windows, bit);
        Assert.IsTrue(applied);
        CollectionAssert.AreEqual(new (int, uint)[] { (0, requested), (1, requested), (1, 0x200), (0, 0x200) }, writes);
        Assert.IsTrue(windows.All(window => window.RestoreVerified));
        Assert.IsTrue(windows.All(window => window.BitMask == bit));
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(0x800u)]
    [DataRow(0x1020u)]
    [DataRow(0xFFFFFFFFu)]
    public void UnsupportedMaskIsRejectedBeforeAnyRegisterAccess(uint bit)
    {
        int accesses = 0;
        Assert.Throws<ArgumentOutOfRangeException>(() => TswLtFixTransaction.Run([0x200],
            _ => { accesses++; return 0x200; }, (_, _) => accesses++, () => accesses++, [], bit));
        Assert.AreEqual(0, accesses);
    }

    [TestMethod]
    [DataRow(0xFFFFFFFFu, 0x400u, 0x1569u)]
    [DataRow(0x2F2A8086u, 0xFFFFFFFFu, 0x1569u)]
    [DataRow(0x2F2A8086u, 0x410u, 0x1569u)]
    [DataRow(0x2F2A8086u, 0x420u, 0x1569u)]
    [DataRow(0x2F2A8086u, 0x400u, 0x1669u)]
    [DataRow(0x2F2A8086u, 0x400u, 0x1969u)]
    [DataRow(0x2F2A8086u, 0x400u, 0xFFFFFFFFu)]
    public void ErrorLoggingRejectsUnverifiedIdentityReportingOrSeverity(uint identity, uint control, uint severity)
    {
        Assert.Throws<InvalidOperationException>(() => TswLtFixTransaction.ValidateErrorLogState(identity, control, severity));
    }

    [TestMethod]
    public void ErrorLoggingWithMaskedRecoverableAbortsRestoresAfterCaptureFailure()
    {
        TswLtFixTransaction.ValidateErrorLogState(0x2F2A8086u, 0x400u, 0x1569u);
        uint[] registers = [0x200, 0x200];
        var windows = new List<TswLtFixWindow>();
        Assert.Throws<IOException>(() => TswLtFixTransaction.Run([0x200, 0x200], i => registers[i],
            (i, value) => registers[i] = value, () =>
            {
                CollectionAssert.AreEqual(new uint[] { 0x2200, 0x2200 }, registers);
                throw new IOException("capture");
            }, windows, TswLtFixTransaction.ErrorLogBit));
        CollectionAssert.AreEqual(new uint[] { 0x200, 0x200 }, registers);
        Assert.IsTrue(windows.All(window => window.RestoreVerified));
    }

    [TestMethod]
    public void AbortHintCaptureFailureRestoresSetBitAndPreservesOtherLtControl()
    {
        uint register = 0x1220;
        var windows = new List<TswLtFixWindow>();
        Assert.Throws<IOException>(() => TswLtFixTransaction.Run([0x1220], _ => register,
            (_, value) => register = value, () =>
            {
                Assert.AreEqual(0x220u, register);
                throw new IOException("capture");
            }, windows, TswLtFixTransaction.AbortHintBit));
        Assert.AreEqual(0x1220u, register);
        Assert.IsTrue(windows[0].RestoreVerified);
    }

    [TestMethod]
    public void CaptureFailureRestoresEveryNode()
    {
        uint[] registers = [0x200, 0x201];
        var windows = new List<TswLtFixWindow>();
        Assert.Throws<IOException>(() => TswLtFixTransaction.Run([0x200, 0x201], i => registers[i],
            (i, value) => registers[i] = value, () => throw new IOException("capture"), windows));
        CollectionAssert.AreEqual(new uint[] { 0x200, 0x201 }, registers);
        Assert.IsTrue(windows.All(window => window.RestoreVerified));
    }

    [TestMethod]
    public void PartialSecondWriteFailureRestoresBothNodes()
    {
        uint[] registers = [0x200, 0x200];
        var windows = new List<TswLtFixWindow>();
        Assert.Throws<IOException>(() => TswLtFixTransaction.Run([0x200, 0x200], i => registers[i], (i, value) =>
        {
            registers[i] = value;
            if (i == 1 && value == 0x220) throw new IOException("partially completed write");
        }, () => Assert.Fail("No capture after failure"), windows));
        CollectionAssert.AreEqual(new uint[] { 0x200, 0x200 }, registers);
        Assert.IsTrue(windows.All(window => window.RestoreVerified));
    }

    [TestMethod]
    public void IgnoredSecondWriteDoesNotCaptureAndRestoresFirst()
    {
        uint[] registers = [0x200, 0x200];
        var windows = new List<TswLtFixWindow>();
        bool applied = TswLtFixTransaction.Run([0x200, 0x200], i => registers[i], (i, value) =>
        {
            if (i == 0) registers[i] = value;
        }, () => Assert.Fail("No capture for a configuration that was not applied"), windows);
        Assert.IsFalse(applied);
        CollectionAssert.AreEqual(new uint[] { 0x200, 0x200 }, registers);
        Assert.IsTrue(windows.All(window => window.RestoreVerified));
    }

    [TestMethod]
    public void RestorationFailureOnOneNodeDoesNotSkipTheOther()
    {
        uint[] registers = [0x200, 0x200];
        var windows = new List<TswLtFixWindow>();
        AggregateException error = Assert.Throws<AggregateException>(() =>
            TswLtFixTransaction.Run([0x200, 0x200], i => registers[i], (i, value) =>
            {
                if (i == 1 && value == 0x200) throw new IOException("restore");
                registers[i] = value;
            }, () => throw new IOException("capture"), windows));
        Assert.AreEqual(2, error.InnerExceptions.Count);
        Assert.AreEqual(0x200u, registers[0]);
        Assert.AreEqual(0x220u, registers[1]);
        Assert.IsTrue(windows[0].RestoreVerified);
        Assert.IsFalse(windows[1].RestoreVerified);
    }

    [TestMethod]
    public void RestorationPreservesAndReportsAnUnrelatedConcurrentChange()
    {
        uint register = 0x200;
        var windows = new List<TswLtFixWindow>();
        Assert.Throws<AggregateException>(() => TswLtFixTransaction.Run([0x200], _ => register,
            (_, value) => register = value, () => register |= 0x100, windows));
        Assert.AreEqual(0x300u, register);
        Assert.IsTrue(windows[0].OwnedBitRestored);
        Assert.IsTrue(windows[0].UnrelatedBitsChanged);
        Assert.IsFalse(windows[0].RestoreVerified);
    }

    [TestMethod]
    [DataRow(0xFFFFFFFFu)]
    [DataRow(0x220u)]
    public void SecondNodePreconditionFailurePreventsAllWrites(uint second)
    {
        int writes = 0;
        Assert.Throws<InvalidOperationException>(() => TswLtFixTransaction.Run([0x200, 0x200],
            i => i == 0 ? 0x200 : second, (_, _) => writes++, () => Assert.Fail("No capture"), []));
        Assert.AreEqual(0, writes);
    }

    [TestMethod]
    public void ReadbackFailureAfterTheWriteStillRestores()
    {
        uint register = 0x200;
        bool failNextRead = false;
        var windows = new List<TswLtFixWindow>();
        Assert.Throws<IOException>(() => TswLtFixTransaction.Run([0x200], _ =>
        {
            if (failNextRead) { failNextRead = false; throw new IOException("readback"); }
            return register;
        }, (_, value) =>
        {
            register = value;
            if (value == 0x220) failNextRead = true;
        }, () => Assert.Fail("No capture"), windows));
        Assert.AreEqual(0x200u, register);
        Assert.IsTrue(windows[0].RestoreVerified);
    }

    [TestMethod]
    public void PreviouslySetBitIsRestoredToSet()
    {
        uint register = 0xA20;
        var windows = new List<TswLtFixWindow>();
        Assert.IsTrue(TswLtFixTransaction.Run([0xA20], _ => register, (_, value) => register = value,
            () => Assert.AreEqual(0xA00u, register), windows));
        Assert.AreEqual(0xA20u, register);
        Assert.IsTrue(windows[0].RestoreVerified);
    }
}
