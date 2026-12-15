using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.App.Hardware;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TpmPeiTraceTests
{
    [TestMethod]
    [DataRow(1, 152)]
    [DataRow(2, 240)]
    [DataRow(3, 736)]
    [DataRow(4, 744)]
    [DataRow(5, 912)]
    [DataRow(6, 772)]
    public void ReadsEveryExistingVersionWithoutInventingRouting(int version, int recordSize)
    {
        byte[] data = CreateTrace(version, recordSize);
        if (version >= 4)
        {
            U32(data, 16 + 736, 8);
            U32(data, 16 + 740, 1);
        }
        Seal(data);
        TpmPeiTraceReport report = UefiTpmPeiTraceReader.Parse(data);
        TpmPeiTraceRecord record = report.Records.Single();
        Assert.AreEqual((ushort)version, report.TraceVersion);
        Assert.AreEqual((ushort)recordSize, report.RecordBytes);
        Assert.AreEqual(0, record.Routing.Count);
        Assert.AreEqual(0u, record.RoutingScanFlags);
        Assert.AreEqual(version >= 4, record.XtpmDecodeBit3Set);
        if (version < 4)
            Assert.AreEqual(TpmPeiObserverProvenanceKind.LegacyTrace, report.Provenance.Kind);
        else if (version == 5)
            Assert.AreEqual(TpmPeiObserverProvenanceKind.Stage18QuarantinedV5, report.Provenance.Kind);
        else if (version == 6)
            Assert.AreEqual(TpmPeiObserverProvenanceKind.Stage60LgmrRouteFix, report.Provenance.Kind);
        else
            Assert.AreEqual(TpmPeiObserverProvenanceKind.Unknown, report.Provenance.Kind);
    }

    [TestMethod]
    public void ReadsStage25PreLatchFlagsFromVersion4Record()
    {
        byte[] data = CreateTrace(4, 744);
        uint flags = (1u << 0) | (1u << 8) | (1u << 9) | (1u << 10) |
            (1u << 11) | (1u << 12) | (1u << 13) | (1u << 14) | (1u << 15) |
            (0x7Fu << 16) | (0x09u << 24);
        U32(data, 16 + 736, 8);
        U32(data, 16 + 740, flags);
        Seal(data);

        TpmPeiTraceRecord record = UefiTpmPeiTraceReader.Parse(data).Records.Single();
        Assert.IsTrue(record.PreLatchProbeAttempted);
        Assert.IsTrue(record.PreLatchRootIdReadable);
        Assert.IsTrue(record.PreLatchRootIdValid);
        Assert.IsTrue(record.PreLatchCpuBusNoReadable);
        Assert.IsTrue(record.PreLatchCpuBusNoValid);
        Assert.IsTrue(record.PreLatchIoSadIdReadable);
        Assert.IsTrue(record.PreLatchIoSadIdValid);
        Assert.IsTrue(record.PreLatchLtControlReadable);
        Assert.AreEqual((byte)0x7F, record.PreLatchUncoreBus);
        Assert.AreEqual((byte)0x09, record.PreLatchLtControlLowByte);
        Assert.AreEqual((byte)1, record.PreLatchTxtTargetNodeId);
        Assert.AreEqual(true, record.PreLatchTxtTargetLocked);
        Assert.IsTrue(record.XtpmDecodeBit3Set);
    }


    [TestMethod]
    public void ReadsStage27ObserverEntryCf8PreLatchFlagsFromVersion4Record()
    {
        byte[] data = CreateTrace(4, 744);
        U32(data, 16 + 8, 0);
        U32(data, 16 + 20, 0x8000000Eu);
        uint flags = (1u << 8) | (1u << 9) | (1u << 10) |
            (1u << 13) | (1u << 14) | (1u << 15) |
            (0x7Fu << 16) | (0x09u << 24);
        U32(data, 16 + 740, flags);
        Seal(data);

        TpmPeiTraceReport report = UefiTpmPeiTraceReader.Parse(data);
        TpmPeiTraceRecord record = report.Records.Single();
        Assert.AreEqual(TpmPeiTraceStage.ObserverEntry, record.Stage);
        Assert.AreEqual(0x8000000Eu, record.PciCfg2LocateStatus);
        Assert.IsFalse(record.PreLatchCpuBusNoReadable);
        Assert.IsTrue(record.PreLatchIoSadIdValid);
        Assert.AreEqual((byte)0x7F, record.PreLatchUncoreBus);
        Assert.AreEqual((byte)0x09, record.PreLatchLtControlLowByte);
        Assert.IsTrue(record.PreLatchViaLegacyCf8Cfc);
        Assert.AreEqual(true, record.PreLatchTxtTargetLocked);
        Assert.AreEqual(TpmPeiObserverProvenanceKind.Stage27RetiredCf8Cfc, report.Provenance.Kind);
        Assert.IsTrue(report.Provenance.RetiredEarlyCf8Observed);
        Assert.IsTrue(report.Provenance.RequiresFirmwareRollback);
        Assert.IsFalse(report.Provenance.StableBaselineConfirmed);
    }

    [TestMethod]
    public void ReadsStage26PciCfg2ReadyStageFromVersion4Record()
    {
        byte[] data = CreateTrace(4, 744);
        U32(data, 16 + 8, 6);
        uint flags = (1u << 8) | (1u << 9) | (1u << 10) |
            (1u << 11) | (1u << 12) | (1u << 13) | (1u << 14) | (1u << 15) |
            (0x7Fu << 16) | (0x09u << 24);
        U32(data, 16 + 740, flags);
        Seal(data);

        TpmPeiTraceReport report = UefiTpmPeiTraceReader.Parse(data);
        TpmPeiTraceRecord record = report.Records.Single();
        Assert.AreEqual(TpmPeiTraceStage.PciCfg2Ready, record.Stage);
        Assert.AreEqual((byte)0x09, record.PreLatchLtControlLowByte);
        Assert.AreEqual(true, record.PreLatchTxtTargetLocked);
        Assert.AreEqual(TpmPeiObserverProvenanceKind.Stage26StablePciCfg2First, report.Provenance.Kind);
        Assert.IsTrue(report.Provenance.StableBaselineConfirmed);
        Assert.IsFalse(report.Provenance.RequiresFirmwareRollback);
    }

    [TestMethod]
    public void ReadsStage60LgmrRouteFixFieldsFromVersion6Record()
    {
        byte[] data = CreateTrace(6, 772);
        uint flags = (1u << 0) | (1u << 1) | (1u << 2) | (1u << 4) |
            (1u << 5) | (1u << 6) | (1u << 7);
        U32(data, 16 + 744, flags);
        U32(data, 16 + 748, 0);
        U32(data, 16 + 752, 0xFED40001u);
        U32(data, 16 + 756, 0xFED40001u);
        U32(data, 16 + 760, 0x12348086u);
        U32(data, 16 + 764, 0x00000001u);
        U32(data, 16 + 768, 0);
        Seal(data);

        TpmPeiTraceReport report = UefiTpmPeiTraceReader.Parse(data);
        TpmPeiTraceRecord record = report.Records.Single();
        Assert.AreEqual(TpmPeiObserverProvenanceKind.Stage60LgmrRouteFix, report.Provenance.Kind);
        Assert.IsFalse(report.Provenance.StableBaselineConfirmed);
        Assert.IsFalse(report.Provenance.RequiresFirmwareRollback);
        Assert.IsTrue(record.RouteFixAttempted);
        Assert.IsTrue(record.RouteFixWriteIssued);
        Assert.IsTrue(record.RouteFixReadbackOk);
        Assert.IsTrue(record.RouteFixTpmResponded);
        Assert.IsFalse(record.RouteFixConflict);
        Assert.AreEqual(0xFED40001u, record.RouteFixLgmrRequested);
        Assert.AreEqual(0xFED40001u, record.RouteFixLgmrAfter);
        Assert.AreEqual(0x12348086u, record.RouteFixTpmDidVidAfter);
    }

    [TestMethod]
    public void ReadsStage60RollbackWhenFallbackDoesNotProduceTpmResponse()
    {
        byte[] data = CreateTrace(6, 772);
        uint flags = (1u << 0) | (1u << 1) | (1u << 2) | (1u << 4) |
            (1u << 5) | (1u << 6) | (1u << 10) | (1u << 11) | (1u << 13);
        U32(data, 16 + 744, flags);
        U32(data, 16 + 748, 0);
        U32(data, 16 + 752, 0xFED40001u);
        U32(data, 16 + 756, 0);
        U32(data, 16 + 760, 0xFFFFFFFFu);
        U32(data, 16 + 764, 0xFFFFFFFFu);
        U32(data, 16 + 768, 0);
        Seal(data);

        TpmPeiTraceRecord record = UefiTpmPeiTraceReader.Parse(data).Records.Single();
        Assert.IsTrue(record.RouteFixWriteIssued);
        Assert.IsTrue(record.RouteFixRollbackTried);
        Assert.IsTrue(record.RouteFixRollbackOk);
        Assert.IsTrue(record.RouteFixRevertedNoResponse);
        Assert.IsFalse(record.RouteFixTpmResponded);
        Assert.AreEqual(0u, record.RouteFixLgmrAfter);
    }

    [TestMethod]
    public void ReadsEarlyAndLateRoutesInCaptureOrder()
    {
        byte[] data = CreateTrace(5, 912);
        U32(data, 8, 2);
        data.AsSpan(16, 912).CopyTo(data.AsSpan(16 + 912));
        for (int index = 0; index < 2; index++)
        {
            int start = 16 + index * 912;
            U32(data, start + 8, index == 0 ? 0u : 5u);
            U32(data, start + 12, (uint)index + 1);
            U32(data, start + 744, 1);
            U32(data, start + 748, 1);
            int route = start + 752;
            data[route] = index == 0 ? (byte)255 : (byte)127;
            U16(data, route + 2, 7);
            U32(data, route + 4, 0x2FFD8086);
            U32(data, route + 8, index == 0 ? 0u : 9u);
            U32(data, route + 12, 0x1040);
            U32(data, route + 16, (uint)index);
        }
        Seal(data);
        TpmPeiTraceReport report = UefiTpmPeiTraceReader.Parse(data);
        Assert.AreEqual(TpmPeiTraceStage.ObserverEntry, report.Records[0].Stage);
        Assert.AreEqual(TpmPeiTraceStage.EndOfPei, report.Records[1].Stage);
        Assert.AreEqual(false, report.Records[0].Routing[0].TxtTargetLocked);
        Assert.AreEqual(true, report.Records[1].Routing[0].TxtTargetLocked);
        Assert.AreEqual(false, report.Records[1].Routing[0].TxtTargetMatchesLegacyPch);
        Assert.AreEqual((byte)1, report.Records[1].Routing[0].TxtTargetNodeId);
        Assert.AreEqual((byte)0, report.Records[1].Routing[0].LegacyPchNodeId);
    }

    [TestMethod]
    [DataRow(0x2FFD8086u, 6, 9u)]
    [DataRow(0x2FFD8086u, 7, uint.MaxValue)]
    [DataRow(0x12348086u, 7, 9u)]
    public void InvalidOrFailedRouteIsUnknown(uint identity, int mask, uint value)
    {
        var route = new TpmPeiIoSadRoute(127, (ushort)mask, identity, value, 0x1040, 0);
        Assert.IsNull(route.TxtTargetNodeId);
        Assert.IsNull(route.TxtTargetLocked);
        Assert.IsNull(route.TxtTargetMatchesLegacyPch);
    }

    [TestMethod]
    public void RejectsExcessRouteCountEvenWithValidCrc()
    {
        byte[] data = CreateTrace(5, 912);
        U32(data, 16 + 744, 9);
        Seal(data);
        Assert.ThrowsExactly<InvalidDataException>(() => UefiTpmPeiTraceReader.Parse(data));
    }

    [TestMethod]
    public void RejectsTruncationCorruptionAndMixedRecordVersion()
    {
        byte[] data = CreateTrace(5, 912);
        Seal(data);
        Assert.ThrowsExactly<InvalidDataException>(() => UefiTpmPeiTraceReader.Parse(data.AsSpan(0, data.Length - 1)));
        data[16 + 752] ^= 1;
        Assert.ThrowsExactly<InvalidDataException>(() => UefiTpmPeiTraceReader.Parse(data));
        U16(data, 16 + 4, 4);
        Seal(data);
        Assert.ThrowsExactly<InvalidDataException>(() => UefiTpmPeiTraceReader.Parse(data));
    }

    private static byte[] CreateTrace(int version, int recordSize)
    {
        var data = new byte[20 + 8 * recordSize];
        U32(data, 0, 0x31525054);
        U16(data, 4, (ushort)version);
        U16(data, 6, (ushort)data.Length);
        U32(data, 8, 1);
        U32(data, 16, 0x31545050);
        U16(data, 20, (ushort)version);
        U16(data, 22, (ushort)recordSize);
        return data;
    }

    private static void U16(byte[] data, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), value);

    private static void U32(byte[] data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);

    private static void Seal(byte[] data)
    {
        data.AsSpan(data.Length - 4).Clear();
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEDB88320u);
        }
        U32(data, data.Length - 4, ~crc);
    }
}
