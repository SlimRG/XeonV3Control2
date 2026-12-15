using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class IrpPmonTransactionTests
{
    [TestMethod]
    public void EightCountersRestoreTheirValuesOnlyAfterDisablingInReverseOrder()
    {
        var state = new CounterState(8);
        var disabled = new List<int>();
        bool applied = state.Run(() =>
        {
            Assert.IsTrue(state.Controls.All(value => (value & IrpPmonTransaction.Enable) != 0));
            for (int index = 0; index < state.Counters.Length; index++) state.Counters[index] += 1000;
        }, writeControl: (index, value) =>
        {
            state.Controls[index] = value;
            if (value == state.Windows[index].OriginalControl) disabled.Add(index);
        }, writeCounter: (index, value) =>
        {
            Assert.AreEqual(state.Windows[index].OriginalControl, state.Controls[index]);
            state.Counters[index] = value;
        });
        Assert.IsTrue(applied);
        CollectionAssert.AreEqual(Enumerable.Range(0, 8).Reverse().ToArray(), disabled);
        state.AssertRestored();
    }

    [TestMethod]
    public void CaptureFailureStillRestoresAllCounters()
    {
        var state = new CounterState(2);
        Assert.Throws<IOException>(() => state.Run(() =>
        {
            state.Counters[0] += 7;
            state.Counters[1] += 11;
            throw new IOException("capture");
        }));
        state.AssertRestored();
    }

    [TestMethod]
    public void PartialSetupWriteFailureRestoresBothAttemptedCounters()
    {
        var state = new CounterState(2);
        Assert.Throws<IOException>(() => state.Run(() => Assert.Fail("Capture after setup failure"),
            writeControl: (index, value) =>
            {
                state.Controls[index] = value;
                if (index == 1 && value == state.Windows[index].RequestedControl)
                    throw new IOException("partial write");
            }));
        state.AssertRestored();
    }

    [TestMethod]
    public void IgnoredSetupWriteSkipsCaptureAndRestoresTheFirstCounter()
    {
        var state = new CounterState(2);
        Assert.IsFalse(state.Run(() => Assert.Fail("Capture after an ignored write"),
            writeControl: (index, value) =>
            {
                if (index != 1) state.Controls[index] = value;
            }));
        state.AssertRestored();
    }

    [TestMethod]
    public void FailedCounterRestoreDoesNotSkipOtherCountersAndPreservesCaptureFailure()
    {
        var state = new CounterState(2);
        AggregateException error = Assert.Throws<AggregateException>(() => state.Run(() =>
        {
            state.Counters[0]++;
            state.Counters[1]++;
            throw new IOException("capture");
        }, writeCounter: (index, value) =>
        {
            if (index == 1) throw new IOException("restore");
            state.Counters[index] = value;
        }));
        Assert.AreEqual(2, error.InnerExceptions.Count);
        Assert.IsTrue(state.Windows[0].RestoreVerified);
        Assert.IsFalse(state.Windows[1].RestoreVerified);
        Assert.AreEqual(state.Windows[1].OriginalControl, state.Controls[1]);
    }

    [TestMethod]
    public void FailedDisableDoesNotWriteAnEnabledCounter()
    {
        var state = new CounterState(1);
        int counterWrites = 0;
        Assert.Throws<AggregateException>(() => state.Run(() => state.Counters[0]++,
            writeControl: (index, value) =>
            {
                if (value == state.Windows[index].RequestedControl) state.Controls[index] = value;
            }, writeCounter: (_, _) => counterWrites++));
        Assert.AreEqual(0, counterWrites);
        Assert.IsFalse(state.Windows[0].RestoreVerified);
    }

    [TestMethod]
    public void ForeignControlIsPreservedAndDoesNotPreventRestorationOfTheOtherCounter()
    {
        var state = new CounterState(2);
        uint foreign = IrpPmonTransaction.Enable | 0x12u;
        Assert.Throws<AggregateException>(() => state.Run(() => state.Controls[1] = foreign));
        Assert.AreEqual(foreign, state.Controls[1]);
        Assert.IsFalse(state.Windows[1].RestoreVerified);
        Assert.IsTrue(state.Windows[0].RestoreVerified);
    }

    [TestMethod]
    [DataRow(IrpPmonTransaction.Enable)]
    [DataRow(0x10000u)]
    [DataRow(0x20000u)]
    [DataRow(0x100000u)]
    [DataRow(0xFFFFFFFFu)]
    public void BusyOrUnsafeCounterPreventsAllAccess(uint originalControl)
    {
        var windows = new[] { new IrpPmonWindow
        {
            Index = 0, OriginalControl = originalControl, RequestedControl = IrpPmonTransaction.Enable
        } };
        int accesses = 0;
        Assert.IsFalse(IrpPmonTransaction.Run(windows, _ => { accesses++; return originalControl; },
            (_, _) => accesses++, _ => { accesses++; return 0; }, (_, _) => accesses++, () => accesses++));
        Assert.AreEqual(0, accesses);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ChangedInitialStatePreventsEveryWrite(bool changedControl)
    {
        var state = new CounterState(2);
        if (changedControl) state.Controls[1]++;
        else state.Counters[1]++;
        int writes = 0;
        Assert.Throws<InvalidOperationException>(() => state.Run(() => Assert.Fail("Capture after stale snapshot"),
            writeControl: (_, _) => writes++, writeCounter: (_, _) => writes++));
        Assert.AreEqual(0, writes);
        Assert.IsTrue(state.Windows.All(window => !window.WriteAttempted));
    }

    [TestMethod]
    public void ReadbackFailureAfterSetupStillRestores()
    {
        var state = new CounterState(1);
        bool failNextRead = false;
        Assert.Throws<IOException>(() => state.Run(() => Assert.Fail("Capture after readback failure"),
            readControl: index =>
            {
                if (failNextRead) { failNextRead = false; throw new IOException("readback"); }
                return state.Controls[index];
            }, writeControl: (index, value) =>
            {
                state.Controls[index] = value;
                if (value == state.Windows[index].RequestedControl) failNextRead = true;
            }));
        state.AssertRestored();
    }

    [TestMethod]
    public void CounterRolloverRetriesBeforeReturningAConsistentValue()
    {
        var reads = new Queue<(bool High, uint Value)>([
            (true, 7), (false, uint.MaxValue), (true, 8),
            (true, 8), (false, 3), (true, 8)]);
        ulong value = IrpPmonTransaction.ReadCounter(high =>
        {
            var next = reads.Dequeue();
            Assert.AreEqual(next.High, high);
            return next.Value;
        });
        Assert.AreEqual((8UL << 32) | 3, value);
        Assert.AreEqual(0, reads.Count);
    }

    [TestMethod]
    public void InaccessibleCounterDoesNotBecomeAnAllOnesMeasurement()
    {
        Assert.Throws<InvalidOperationException>(() => IrpPmonTransaction.ReadCounter(_ => uint.MaxValue));
    }

    [TestMethod]
    public void UnstableCounterReadHasABoundedRetryCount()
    {
        uint reads = 0;
        Assert.Throws<InvalidOperationException>(() => IrpPmonTransaction.ReadCounter(_ => reads++));
        Assert.AreEqual(9u, reads);
    }

    private sealed class CounterState
    {
        internal uint[] Controls { get; }
        internal ulong[] Counters { get; }
        internal IrpPmonWindow[] Windows { get; }

        internal CounterState(int count)
        {
            Controls = Enumerable.Range(0, count).Select(index => (uint)(index + 1)).ToArray();
            Counters = Enumerable.Range(0, count).Select(index => (ulong)(index + 5) << 32).ToArray();
            Windows = Enumerable.Range(0, count).Select(index => new IrpPmonWindow
            {
                Index = index, OriginalControl = Controls[index], OriginalCounter = Counters[index],
                RequestedControl = IrpPmonTransaction.Enable | (index % 2 == 0 ? 0xFu : 0u)
            }).ToArray();
        }

        internal bool Run(Action capture, Func<int, uint>? readControl = null,
            Action<int, uint>? writeControl = null, Action<int, ulong>? writeCounter = null) =>
            IrpPmonTransaction.Run(Windows, readControl ?? (index => Controls[index]),
                writeControl ?? ((index, value) => Controls[index] = value), index => Counters[index],
                writeCounter ?? ((index, value) => Counters[index] = value), capture);

        internal void AssertRestored()
        {
            CollectionAssert.AreEqual(Windows.Select(window => window.OriginalControl).ToArray(), Controls);
            CollectionAssert.AreEqual(Windows.Select(window => window.OriginalCounter).ToArray(), Counters);
            Assert.IsTrue(Windows.All(window => window.RestoreVerified));
        }
    }
}
