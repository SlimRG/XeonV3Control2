using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class RegisterBitTransactionTests
{
    [TestMethod]
    public void HiddenFunctionsAreRestoredAfterMeasurementFailure()
    {
        uint[] registers = [0x40FF0, 0x40FF0];
        var windows = new List<RegisterBitWindow>();
        Assert.Throws<IOException>(() => RegisterBitTransaction.Run([0x40FF0, 0x40FF0],
            index => registers[index], (index, value) => registers[index] = value, () =>
            {
                CollectionAssert.AreEqual(new uint[] { 0x40FD0, 0x40FD0 }, registers);
                throw new IOException("measurement");
            }, windows, 1u << 5));
        CollectionAssert.AreEqual(new uint[] { 0x40FF0, 0x40FF0 }, registers);
        Assert.IsTrue(windows.All(window => window.RestoreVerified));
    }

    [TestMethod]
    public void IgnoredUnhideDoesNotAccessTheHiddenFunction()
    {
        var windows = new List<RegisterBitWindow>();
        Assert.IsFalse(RegisterBitTransaction.Run([0x40FF0], _ => 0x40FF0,
            (_, _) => { }, () => Assert.Fail("A hidden function must not be accessed"), windows, 1u << 5));
        Assert.IsTrue(windows.Single().RestoreVerified);
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(0x30u)]
    public void NonSingleBitMasksAreRejectedBeforeAnyAccess(uint mask)
    {
        int accesses = 0;
        Assert.Throws<ArgumentOutOfRangeException>(() => RegisterBitTransaction.Run([0x40FF0],
            _ => { accesses++; return 0x40FF0; }, (_, _) => accesses++, () => accesses++,
            new List<RegisterBitWindow>(), mask));
        Assert.AreEqual(0, accesses);
    }
}
