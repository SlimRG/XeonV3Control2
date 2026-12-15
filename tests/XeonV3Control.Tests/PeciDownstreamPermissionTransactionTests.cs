using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class PeciDownstreamPermissionTransactionTests
{
    [TestMethod]
    public void PermissionsPreserveOtherBitsAndRestoreAfterProbeFailure()
    {
        ulong[] registers = [0x24, 0x80];
        var report = new PeciDownstreamPermissionReport();
        Assert.ThrowsExactly<IOException>(() => PeciDownstreamPermissionTransaction.Run(
            client => registers[client - 0x30], (client, value) => registers[client - 0x30] = value,
            () =>
            {
                CollectionAssert.AreEqual(new ulong[] { 0x25, 0x81 }, registers);
                throw new IOException("Probe failure");
            }, report));
        CollectionAssert.AreEqual(new ulong[] { 0x24, 0x80 }, registers);
        Assert.IsTrue(report.RestorationVerified);
    }

    [TestMethod]
    public void PartialWriteFailureRestoresBothAttemptedPermissions()
    {
        ulong[] registers = [0, 0];
        var report = new PeciDownstreamPermissionReport();
        bool injected = false;
        bool probed = false;
        Assert.ThrowsExactly<IOException>(() => PeciDownstreamPermissionTransaction.Run(
            client => registers[client - 0x30], (client, value) =>
            {
                registers[client - 0x30] = value;
                if (!injected && client == 0x31 && value == 1) { injected = true; throw new IOException("Partial write"); }
            }, () => probed = true, report));
        Assert.IsFalse(probed);
        CollectionAssert.AreEqual(new ulong[] { 0, 0 }, registers);
        Assert.IsTrue(report.RestorationVerified);
    }

    [TestMethod]
    public void AlreadyEnabledPermissionsRequireNoWrites()
    {
        int writes = 0;
        bool probed = false;
        var report = new PeciDownstreamPermissionReport();
        PeciDownstreamPermissionTransaction.Run(_ => 0x25, (_, _) => writes++, () => probed = true, report);
        Assert.IsTrue(probed);
        Assert.AreEqual(0, writes);
        Assert.IsTrue(report.RestorationVerified);
    }

    [TestMethod]
    public void RestorationFailureIsReportedAndDoesNotSkipOtherCpu()
    {
        ulong[] registers = [0, 0];
        var report = new PeciDownstreamPermissionReport();
        Assert.ThrowsExactly<AggregateException>(() => PeciDownstreamPermissionTransaction.Run(
            client => registers[client - 0x30], (client, value) =>
            {
                if (client == 0x31 && value == 0) throw new IOException("Restore failure");
                registers[client - 0x30] = value;
            }, () => { }, report));
        Assert.AreEqual(0UL, registers[0]);
        Assert.IsFalse(report.RestorationVerified);
    }
}
