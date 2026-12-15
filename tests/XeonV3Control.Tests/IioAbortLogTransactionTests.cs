using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class IioAbortLogTransactionTests
{
    private static Dictionary<(int Node, uint Offset), uint> Baseline() => new()
    {
        [(0, 0x1C8)] = 0, [(1, 0x1C8)] = 0,
        [(0, 0x304)] = 0x400, [(1, 0x304)] = 0x400,
        [(0, 0x670)] = 0x200, [(1, 0x670)] = 0x200
    };

    [TestMethod]
    public void GlobalMasksPrecedeLocalEnablesAndOutlastLocalRestoration()
    {
        var registers = Baseline();
        var windows = new List<IioAbortLogWindow>();
        bool captured = false;
        IioAbortLogTransaction.Run((n, o) => registers[(n, o)], (n, o, v) =>
        {
            if (o != 0x1C8) Assert.AreNotEqual(0u, registers[(n, 0x1C8)] & IioAbortLogTransaction.GlobalMask);
            if (o == 0x1C8 && v == 0)
            {
                Assert.AreEqual(0x400u, registers[(n, 0x304)]);
                Assert.AreEqual(0x200u, registers[(n, 0x670)]);
            }
            registers[(n, o)] = v;
        }, () =>
        {
            captured = true;
            foreach (int node in new[] { 0, 1 })
            {
                Assert.AreEqual(0x430u, registers[(node, 0x304)]);
                Assert.AreEqual(0x2200u, registers[(node, 0x670)]);
            }
        }, windows);
        Assert.IsTrue(captured);
        Assert.IsTrue(windows.All(w => w.RestoreVerified));
        foreach (var item in Baseline()) Assert.AreEqual(item.Value, registers[item.Key]);
    }

    [TestMethod]
    public void CaptureFailureRestoresControls()
    {
        var registers = Baseline();
        var windows = new List<IioAbortLogWindow>();
        Assert.Throws<IOException>(() => IioAbortLogTransaction.Run((n, o) => registers[(n, o)],
            (n, o, v) => registers[(n, o)] = v, () => throw new IOException("capture"), windows));
        Assert.IsTrue(windows.All(w => w.RestoreVerified));
    }

    [TestMethod]
    public void FailedLocalRestoreRetainsOnlyAffectedNodeGlobalMask()
    {
        var registers = Baseline();
        var windows = new List<IioAbortLogWindow>();
        Assert.Throws<AggregateException>(() => IioAbortLogTransaction.Run((n, o) => registers[(n, o)], (n, o, v) =>
        {
            if (n == 1 && o == 0x304 && v == 0x400) throw new IOException("restore failed");
            registers[(n, o)] = v;
        }, () => { }, windows));
        Assert.AreEqual(0u, registers[(0, 0x1C8)]);
        Assert.AreEqual(IioAbortLogTransaction.GlobalMask, registers[(1, 0x1C8)]);
        Assert.IsTrue(windows.Single(w => w.NodeIndex == 1 && w.Offset == 0x1C8).GlobalMaskRetained);
    }

    [TestMethod]
    public void RejectedGlobalMaskNeverEnablesLocalLogging()
    {
        var registers = Baseline();
        var windows = new List<IioAbortLogWindow>();
        Assert.Throws<InvalidOperationException>(() => IioAbortLogTransaction.Run((n, o) => registers[(n, o)], (n, o, v) =>
        {
            Assert.AreEqual(0x1C8u, o);
            if (n == 0) registers[(n, o)] = v;
        }, () => Assert.Fail("Capture must not occur"), windows));
        foreach (var item in Baseline()) Assert.AreEqual(item.Value, registers[item.Key]);
    }

    [TestMethod]
    public void PartialControlWriteFailureRestoresBothNodes()
    {
        var registers = Baseline();
        var windows = new List<IioAbortLogWindow>();
        Assert.Throws<IOException>(() => IioAbortLogTransaction.Run((n, o) => registers[(n, o)], (n, o, v) =>
        {
            registers[(n, o)] = v;
            if (n == 1 && o == 0x304 && v == 0x430) throw new IOException("partially completed write");
        }, () => Assert.Fail("Capture must not occur"), windows));
        Assert.IsTrue(windows.All(w => w.RestoreVerified));
    }

    [TestMethod]
    public void ConcurrentUnrelatedBitsArePreservedAndReported()
    {
        var registers = Baseline();
        var windows = new List<IioAbortLogWindow>();
        Assert.Throws<AggregateException>(() => IioAbortLogTransaction.Run((n, o) => registers[(n, o)],
            (n, o, v) => registers[(n, o)] = v, () => registers[(0, 0x670)] |= 1, windows));
        Assert.AreEqual(0x201u, registers[(0, 0x670)]);
        Assert.AreEqual(0x400u, registers[(0, 0x304)]);
        Assert.AreEqual(IioAbortLogTransaction.GlobalMask, registers[(0, 0x1C8)]);
    }

    [TestMethod]
    [DataRow(0xFFFFFFFFu)]
    [DataRow(0x430u)]
    public void InvalidBaselineMakesNoWrites(uint value)
    {
        var registers = Baseline();
        registers[(1, 0x304)] = value;
        Assert.Throws<InvalidOperationException>(() => IioAbortLogTransaction.Run((n, o) => registers[(n, o)],
            (_, _, _) => Assert.Fail("No write permitted"), () => Assert.Fail("No capture permitted"), []));
    }
}
