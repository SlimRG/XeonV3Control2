using System.Buffers.Binary;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class PlatformSleepSupportTests
{
    // Name(_S3_, Package(2) { 3, 4 }) in AML.
    private static readonly byte[] S3Aml =
        [0x08, 0x5F, 0x53, 0x33, 0x5F, 0x12, 0x05, 0x02, 0x0A, 0x03, 0x0A, 0x04];

    private static byte[] Facp(uint flags, bool pm1Control = true)
    {
        var table = new byte[244];
        "FACP"u8.CopyTo(table);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(4), table.Length);
        table[8] = 6;
        "OEMID "u8.CopyTo(table.AsSpan(10));
        if (pm1Control)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(0x44), 0x600);
            table[0x5D] = 4;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(0x70), flags);
        FixChecksum(table);
        return table;
    }

    private static byte[] Dsdt(params byte[] aml)
    {
        var table = new byte[36 + aml.Length];
        "DSDT"u8.CopyTo(table);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(4), table.Length);
        table[8] = 2;
        aml.CopyTo(table.AsSpan(36));
        FixChecksum(table);
        return table;
    }

    private static void FixChecksum(byte[] table)
    {
        table[9] = 0;
        byte sum = 0;
        foreach (byte value in table) sum += value;
        table[9] = (byte)(0x100 - sum);
    }

    [TestMethod]
    public void SupportsSleepWhenDsdtDeclaresS3AndPm1ControlExists()
    {
        PlatformSleepReport report =
            PlatformSleepSupportInspector.Inspect([.. Facp(0), .. Dsdt(S3Aml)], hasAmiCpuS3Modules: false);
        Assert.AreEqual(PlatformSleepSupport.Supported, report.State);
        Assert.IsTrue(report.HasAcpiFadt && report.HasS3Method && report.HasPm1Control);
    }

    [TestMethod]
    public void HardwareReducedAcpiIsTheOnlyStrongNegative()
    {
        PlatformSleepReport report =
            PlatformSleepSupportInspector.Inspect(Facp(1u << 20), hasAmiCpuS3Modules: false);
        Assert.AreEqual(PlatformSleepSupport.NotSupported, report.State);
        Assert.IsTrue(report.HasAcpiFadt);
    }

    [TestMethod]
    public void FacpWithoutS3MethodStaysUnknown()
    {
        PlatformSleepReport report =
            PlatformSleepSupportInspector.Inspect(Facp(0), hasAmiCpuS3Modules: false);
        Assert.AreEqual(PlatformSleepSupport.Unknown, report.State);
        Assert.IsTrue(report.HasAcpiFadt);
    }

    [TestMethod]
    public void AmiCpuS3ModulesArePositiveEvidence()
    {
        PlatformSleepReport report =
            PlatformSleepSupportInspector.Inspect([], hasAmiCpuS3Modules: true);
        Assert.AreEqual(PlatformSleepSupport.Supported, report.State);
        Assert.IsTrue(report.HasAmiCpuS3Modules);
    }

    [TestMethod]
    public void CorruptFacpChecksumIsIgnored()
    {
        byte[] table = Facp(1u << 20);
        table[0x30] ^= 0xFF;
        PlatformSleepReport report =
            PlatformSleepSupportInspector.Inspect(table, hasAmiCpuS3Modules: false);
        Assert.AreEqual(PlatformSleepSupport.Unknown, report.State);
        Assert.IsFalse(report.HasAcpiFadt);
    }

    [TestMethod]
    public void BareS3NameIsNotAccepted()
    {
        PlatformSleepReport report =
            PlatformSleepSupportInspector.Inspect([.. Facp(0), .. Dsdt(0x5F, 0x53, 0x33, 0x5F)], hasAmiCpuS3Modules: false);
        Assert.AreEqual(PlatformSleepSupport.Unknown, report.State);
        Assert.IsFalse(report.HasS3Method);
    }

    [TestMethod]
    public void TruncatedS3PackageIsNotAccepted()
    {
        // PackageOp promises two elements but carries only one.
        PlatformSleepReport report =
            PlatformSleepSupportInspector.Inspect(
                [.. Facp(0), .. Dsdt(0x08, 0x5F, 0x53, 0x33, 0x5F, 0x12, 0x03, 0x02, 0x0A, 0x03)],
                hasAmiCpuS3Modules: false);
        Assert.AreEqual(PlatformSleepSupport.Unknown, report.State);
        Assert.IsFalse(report.HasS3Method);
    }
}
