using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class IrpPmonRegistersTests
{
    [TestMethod]
    [DataRow(0xA0u, 0xD8u)]
    [DataRow(0xA4u, 0xD8u)]
    [DataRow(0xA8u, 0xDCu)]
    [DataRow(0xACu, 0xDCu)]
    [DataRow(0xB0u, 0xE0u)]
    [DataRow(0xB4u, 0xE0u)]
    [DataRow(0xB8u, 0xE4u)]
    [DataRow(0xBCu, 0xE4u)]
    public void HaswellCounterHalvesUseTheirOwnEnableControl(uint offset, uint expectedControl)
    {
        Assert.IsTrue(IrpPmonRegisters.TryGetCounterControl(offset, out uint control));
        Assert.AreEqual(expectedControl, control);
        Assert.IsTrue(IrpPmonRegisters.IsReadable(offset));
        Assert.AreEqual((offset & 4) != 0, IrpPmonRegisters.IsHighCounter(offset));
    }

    [TestMethod]
    [DataRow(0x9Cu)]
    [DataRow(0xA1u)]
    [DataRow(0xC0u)]
    [DataRow(0xC4u)]
    [DataRow(0xFCu)]
    public void PreviousGenerationAndUnalignedOffsetsAreDenied(uint offset)
    {
        Assert.IsFalse(IrpPmonRegisters.IsReadable(offset));
        Assert.IsFalse(IrpPmonRegisters.IsControl(offset));
        Assert.IsFalse(IrpPmonRegisters.TryGetCounterControl(offset, out _));
    }

    [TestMethod]
    public void CounterLayoutMatchesTheHaswellEnableControlPairs()
    {
        uint[] counters = IrpPmonRegisters.Counters.ToArray();
        uint[] controls = IrpPmonRegisters.Controls.ToArray();
        Assert.AreEqual(4, counters.Length);
        Assert.AreEqual(counters.Length, counters.Distinct().Count());
        for (int index = 0; index < counters.Length; index++)
        {
            Assert.IsTrue(IrpPmonRegisters.TryGetCounterControl(counters[index], out uint control));
            Assert.AreEqual(controls[index], control);
        }
    }
}
