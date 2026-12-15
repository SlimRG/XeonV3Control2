using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.App.Hardware;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class UefiTxtGetsecProbeReaderTests
{
    [TestMethod]
    public void ParseVersion1ReportsTxtCapableChipsetAndSupportedLeaves()
    {
        byte[] report = BuildVersion1(flags: 0x1Du, getsecEax: 0x1F5u);

        UefiTxtGetsecProbeReport parsed = UefiTxtGetsecProbeReader.Parse(report);

        Assert.AreEqual((ushort)1, parsed.ReportVersion);
        Assert.IsTrue(parsed.SmxSupported);
        Assert.IsTrue(parsed.Cr4SmxeTemporarilySet);
        Assert.IsTrue(parsed.GetsecCapabilitiesExecuted);
        Assert.IsTrue(parsed.TxtCapableChipsetPresent);
        Assert.IsTrue(parsed.EnteraccsSupported);
        Assert.IsFalse(parsed.ExitacSupported);
        Assert.IsTrue(parsed.SenterSupported);
        Assert.IsTrue(parsed.SexitSupported);
        Assert.IsTrue(parsed.ParametersSupported);
        Assert.IsTrue(parsed.SmctrlSupported);
        Assert.IsTrue(parsed.WakeupSupported);
        Assert.IsFalse(parsed.MpServicesAvailable);
        Assert.AreEqual(0, parsed.Packages.Count);
    }

    [TestMethod]
    public void ParseVersion2ReportsAllCpuConsensusAcrossTwoPackages()
    {
        byte[] report = BuildVersion2(
            flags: 0x1FDu,
            globalGetsecAnd: 0x1F5u,
            globalGetsecOr: 0x1F5u,
            globalFeatureAnd: 0xFF03u,
            globalFeatureOr: 0xFF03u,
            package0Getsec: 0x1F5u,
            package1Getsec: 0x1F5u,
            chipsetPresentCount: 4u);

        UefiTxtGetsecProbeReport parsed = UefiTxtGetsecProbeReader.Parse(report);

        Assert.AreEqual((ushort)2, parsed.ReportVersion);
        Assert.IsTrue(parsed.MpServicesAvailable);
        Assert.IsTrue(parsed.AllEnabledProcessorsCompleted);
        Assert.IsTrue(parsed.AllEnabledProcessorsGetsecExecuted);
        Assert.IsTrue(parsed.AllEnabledProcessorsReportTxtCapableChipset);
        Assert.IsFalse(parsed.CapabilityAsymmetryObserved);
        Assert.IsFalse(parsed.FeatureControlAsymmetryObserved);
        Assert.IsFalse(parsed.PackageAsymmetryObserved);
        Assert.AreEqual((uint)4, parsed.CompletedProcessorCount);
        Assert.AreEqual((uint)4, parsed.GetsecExecutedCount);
        Assert.AreEqual((uint)4, parsed.ChipsetPresentCount);
        Assert.AreEqual(2, parsed.Packages.Count);
        Assert.IsTrue(parsed.Packages.All(package => package.AllEnabledProcessorsCompleted));
        Assert.IsTrue(parsed.Packages.All(package => package.AllGetsecQueriesReportTxtCapableChipset));
        Assert.IsTrue(parsed.FeatureControlLockedOnAllReadProcessors);
        Assert.IsTrue(parsed.SenterGlobalEnabledOnAllReadProcessors);
        Assert.AreEqual(0x7Fu, parsed.SenterLocalFunctionEnableMaskAnd);
        Assert.IsTrue(parsed.TxtPublicAllOnesBefore);
        Assert.IsTrue(parsed.TxtPublicAllOnesAfter);
    }

    [TestMethod]
    public void ParseVersion2ReportsPackageAndCapabilityAsymmetry()
    {
        byte[] report = BuildVersion2(
            flags: 0xAFDu,
            globalGetsecAnd: 0x1F4u,
            globalGetsecOr: 0x1F5u,
            globalFeatureAnd: 0xFF03u,
            globalFeatureOr: 0xFF03u,
            package0Getsec: 0x1F5u,
            package1Getsec: 0x1F4u,
            chipsetPresentCount: 2u);

        UefiTxtGetsecProbeReport parsed = UefiTxtGetsecProbeReader.Parse(report);

        Assert.IsTrue(parsed.AllEnabledProcessorsCompleted);
        Assert.IsTrue(parsed.AllEnabledProcessorsGetsecExecuted);
        Assert.IsFalse(parsed.AllEnabledProcessorsReportTxtCapableChipset);
        Assert.IsTrue(parsed.CapabilityAsymmetryObserved);
        Assert.IsTrue(parsed.PackageAsymmetryObserved);
        Assert.AreEqual(0x1F4u, parsed.GetsecCapabilitiesAnd);
        Assert.AreEqual(0x1F5u, parsed.GetsecCapabilitiesOr);
        Assert.IsTrue(parsed.Packages[0].AllGetsecQueriesReportTxtCapableChipset);
        Assert.IsFalse(parsed.Packages[1].AllGetsecQueriesReportTxtCapableChipset);
    }

    [TestMethod]
    public void ParseRejectsFlagAndGetsecBitDisagreement()
    {
        byte[] report = BuildVersion1(flags: 0x1Du, getsecEax: 0x1F4u);
        Assert.ThrowsExactly<InvalidDataException>(() => UefiTxtGetsecProbeReader.Parse(report));
    }

    [TestMethod]
    public void ParseVersion2RejectsInconsistentCompletionFlag()
    {
        byte[] report = BuildVersion2(
            flags: 0x1FDu,
            globalGetsecAnd: 0x1F5u,
            globalGetsecOr: 0x1F5u,
            globalFeatureAnd: 0xFF03u,
            globalFeatureOr: 0xFF03u,
            package0Getsec: 0x1F5u,
            package1Getsec: 0x1F5u,
            chipsetPresentCount: 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(88), 3u);
        BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(892), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(892), Crc32(report));

        Assert.ThrowsExactly<InvalidDataException>(() => UefiTxtGetsecProbeReader.Parse(report));
    }

    [TestMethod]
    public void ParseRejectsCrcMismatch()
    {
        byte[] report = BuildVersion2(
            flags: 0x1FDu,
            globalGetsecAnd: 0x1F5u,
            globalGetsecOr: 0x1F5u,
            globalFeatureAnd: 0xFF03u,
            globalFeatureOr: 0xFF03u,
            package0Getsec: 0x1F5u,
            package1Getsec: 0x1F5u,
            chipsetPresentCount: 4u);
        report[20] ^= 0x80;
        Assert.ThrowsExactly<InvalidDataException>(() => UefiTxtGetsecProbeReader.Parse(report));
    }

    private static byte[] BuildVersion1(uint flags, uint getsecEax)
    {
        byte[] data = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), 0x31534754u);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), 56);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 0x00010001u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 0x000306F2u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), 1u << 6);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(24), 0x12345678u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(32), getsecEax);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(52), Crc32(data));
        return data;
    }

    private static byte[] BuildVersion2(
        uint flags,
        uint globalGetsecAnd,
        uint globalGetsecOr,
        ulong globalFeatureAnd,
        ulong globalFeatureOr,
        uint package0Getsec,
        uint package1Getsec,
        uint chipsetPresentCount)
    {
        byte[] data = new byte[896];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), 0x31534754u);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), 896);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 0x00010002u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 0x000306F2u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), 1u << 6);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(24), 0x12345678u);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(32), 0xFF03u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(40), package0Getsec);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(48), 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(56), 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(64), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(72), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(76), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(80), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(84), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(88), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(92), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(96), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(100), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(104), chipsetPresentCount);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(108), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(112), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(116), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(120), uint.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(124), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(132), globalGetsecAnd);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(136), globalGetsecOr);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(140), globalFeatureAnd);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(148), globalFeatureOr);
        for (int offset = 156; offset <= 184; offset += 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), uint.MaxValue);
        }

        WritePackage(data, 188, packageId: 0u, firstProcessor: 0u, getsec: package0Getsec,
            chipsetCount: (package0Getsec & 1u) != 0 ? 2u : 0u, featureControl: globalFeatureAnd);
        WritePackage(data, 276, packageId: 1u, firstProcessor: 2u, getsec: package1Getsec,
            chipsetCount: (package1Getsec & 1u) != 0 ? 2u : 0u, featureControl: globalFeatureAnd);

        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(892), Crc32(data));
        return data;
    }

    private static void WritePackage(byte[] data, int offset, uint packageId, uint firstProcessor,
        uint getsec, uint chipsetCount, ulong featureControl)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), packageId);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 8), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 12), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 16), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 20), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 24), chipsetCount);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 28), getsec);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 32), getsec);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 36), firstProcessor);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 40), 0x000306F2u);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 44), 1u << 6);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset + 48), featureControl);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset + 56), featureControl);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset + 64), 0x12345678u);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset + 72), featureControl);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 80), getsec);
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in data)
        {
            uint current = (crc ^ value) & 0xFFu;
            for (int bit = 0; bit < 8; bit++)
            {
                current = (current >> 1) ^ ((current & 1u) != 0 ? 0xEDB88320u : 0u);
            }
            crc = (crc >> 8) ^ current;
        }
        return ~crc;
    }
}
