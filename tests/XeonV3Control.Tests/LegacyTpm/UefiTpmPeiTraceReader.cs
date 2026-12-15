using System.Buffers.Binary;

namespace XeonV3Control.App.Hardware;

internal enum TpmPeiTraceStage : uint
{
    ObserverEntry = 0,
    PchPlatformPolicy = 1,
    PchInit = 2,
    PeiTpmPpi2 = 3,
    PeiTcgPpi = 4,
    EndOfPei = 5,
    PciCfg2Ready = 6
}

internal sealed record TpmPeiTraceLocality(
    byte Access,
    byte Rid,
    uint Status,
    uint DidVid,
    uint InterfaceId)
{
    internal bool Responding =>
        (DidVid != 0 && DidVid != uint.MaxValue) ||
        (InterfaceId != 0 && InterfaceId != uint.MaxValue) ||
        (Access != 0 && Access != byte.MaxValue);
}

internal sealed record TpmPeiPolicyChild(
    int Index,
    string Path,
    uint Address,
    int Size,
    uint Hash,
    byte[] Data,
    bool Captured);

internal sealed record TpmPeiIoSadRoute(
    byte Bus,
    ushort ReadMask,
    uint VendorDevice,
    uint LtControl,
    uint SadTarget,
    uint SadControl)
{
    public bool IdentityValid => VendorDevice is 0x2FFD8086u or 0x6FFD8086u;
    public byte? TxtTargetNodeId => IsValid(0, LtControl) ? (byte)(LtControl & 7u) : null;
    public bool? TxtTargetLocked => IsValid(0, LtControl) ? (LtControl & 8u) != 0 : null;
    public byte? LegacyPchNodeId => IsValid(1, SadTarget) ? (byte)((SadTarget >> 3) & 7u) : null;
    public byte? LocalNodeId => IsValid(2, SadControl) ? (byte)(SadControl & 15u) : null;
    public bool? TxtTargetMatchesLegacyPch => TxtTargetNodeId is byte target && LegacyPchNodeId is byte legacy
        ? target == legacy : null;

    private bool IsValid(int bit, uint value) => IdentityValid && (ReadMask & (1 << bit)) != 0 && value != uint.MaxValue;
}

internal sealed record TpmPeiTraceRecord(
    TpmPeiTraceStage Stage,
    uint Sequence,
    uint ObservedPpi,
    uint PciCfg2LocateStatus,
    ushort PciSegment,
    uint LpcReadStatusMask,
    uint LpcVidDid,
    ushort LpcIoDecode,
    ushort LpcEnable,
    uint Gen1Decode,
    uint Gen2Decode,
    uint Gen3Decode,
    uint Gen4Decode,
    uint Lgmr,
    uint Rcba,
    uint LocalityReadableMask,
    uint LocalityRespondingMask,
    IReadOnlyList<TpmPeiTraceLocality> Localities,
    uint PolicyLocateStatus,
    uint PolicyPpi,
    ushort PolicySnapshotBytes,
    ushort PolicySnapshotFlags,
    uint PolicySnapshotHash,
    byte[] PolicySnapshot,
    uint PolicyChildSnapshotMask,
    uint PolicyChildSnapshotHash,
    IReadOnlyList<TpmPeiPolicyChild> PolicyChildren,
    uint XtpmControl232C,
    uint XtpmSnapshotFlags,
    uint RoutingScanFlags,
    IReadOnlyList<TpmPeiIoSadRoute> Routing,
    uint RouteFixFlags,
    uint RouteFixLgmrBefore,
    uint RouteFixLgmrRequested,
    uint RouteFixLgmrAfter,
    uint RouteFixTpmDidVidAfter,
    uint RouteFixInterfaceIdAfter,
    uint RouteFixStatus)
{
    internal bool XtpmControlReadable => (XtpmSnapshotFlags & (1u << 0)) != 0;
    internal bool XtpmRcbaFromPci => (XtpmSnapshotFlags & (1u << 1)) != 0;
    internal bool XtpmRcbaFallback => (XtpmSnapshotFlags & (1u << 2)) != 0;
    internal bool XtpmPolicyKnown => (XtpmSnapshotFlags & (1u << 3)) != 0;
    internal bool XtpmPolicyEnabled => (XtpmSnapshotFlags & (1u << 4)) != 0;
    internal bool XtpmDecodeBit3Set => XtpmControlReadable && (XtpmControl232C & (1u << 3)) != 0;

    public bool PreLatchProbeAttempted => (XtpmSnapshotFlags & (1u << 8)) != 0;
    public bool PreLatchRootIdReadable => (XtpmSnapshotFlags & (1u << 9)) != 0;
    public bool PreLatchRootIdValid => (XtpmSnapshotFlags & (1u << 10)) != 0;
    public bool PreLatchCpuBusNoReadable => (XtpmSnapshotFlags & (1u << 11)) != 0;
    public bool PreLatchCpuBusNoValid => (XtpmSnapshotFlags & (1u << 12)) != 0;
    public bool PreLatchIoSadIdReadable => (XtpmSnapshotFlags & (1u << 13)) != 0;
    public bool PreLatchIoSadIdValid => (XtpmSnapshotFlags & (1u << 14)) != 0;
    public bool PreLatchLtControlReadable => (XtpmSnapshotFlags & (1u << 15)) != 0;
    public byte? PreLatchUncoreBus => (PreLatchCpuBusNoValid || PreLatchIoSadIdValid)
        ? (byte)((XtpmSnapshotFlags >> 16) & 0xFFu)
        : null;
    public bool PreLatchViaLegacyCf8Cfc => Stage == TpmPeiTraceStage.ObserverEntry &&
        PciCfg2LocateStatus != 0 &&
        !PreLatchCpuBusNoReadable &&
        PreLatchIoSadIdValid &&
        PreLatchLtControlReadable;
    public byte? PreLatchLtControlLowByte => PreLatchLtControlReadable
        ? (byte)((XtpmSnapshotFlags >> 24) & 0xFFu)
        : null;
    public byte? PreLatchTxtTargetNodeId => PreLatchLtControlLowByte is byte value
        ? (byte)(value & 0x07u)
        : null;
    public bool? PreLatchTxtTargetLocked => PreLatchLtControlLowByte is byte value
        ? (value & 0x08u) != 0
        : null;

    public bool RouteFixAttempted => (RouteFixFlags & (1u << 0)) != 0;
    public bool RouteFixWellsburg => (RouteFixFlags & (1u << 1)) != 0;
    public bool RouteFixLgmrRead => (RouteFixFlags & (1u << 2)) != 0;
    public bool RouteFixConflict => (RouteFixFlags & (1u << 3)) != 0;
    public bool RouteFixEligible => (RouteFixFlags & (1u << 4)) != 0;
    public bool RouteFixAlreadyActive => (RouteFixFlags & (1u << 8)) != 0;
    public bool RouteFixWriteIssued => (RouteFixFlags & (1u << 5)) != 0;
    public bool RouteFixReadbackOk => (RouteFixFlags & (1u << 6)) != 0;
    public bool RouteFixTpmResponded => (RouteFixFlags & (1u << 7)) != 0;
    public bool RouteFixWriteFailed => (RouteFixFlags & (1u << 9)) != 0;
    public bool RouteFixRollbackTried => (RouteFixFlags & (1u << 10)) != 0;
    public bool RouteFixRollbackOk => (RouteFixFlags & (1u << 11)) != 0;
    public bool RouteFixPriorWriteOwned => (RouteFixFlags & (1u << 12)) != 0;
    public bool RouteFixRevertedNoResponse => (RouteFixFlags & (1u << 13)) != 0;
    public bool RouteFixNotNeeded => (RouteFixFlags & (1u << 14)) != 0;
}

internal enum TpmPeiObserverProvenanceKind
{
    Unknown,
    LegacyTrace,
    Stage18QuarantinedV5,
    Stage26StablePciCfg2First,
    Stage27RetiredCf8Cfc,
    Stage60LgmrRouteFix
}

internal sealed record TpmPeiObserverProvenance(
    TpmPeiObserverProvenanceKind Kind,
    bool StableBaselineConfirmed,
    bool RetiredEarlyCf8Observed,
    bool QuarantinedBroadObserverObserved,
    bool RequiresFirmwareRollback);

internal sealed record TpmPeiTraceReport(
    ushort TraceVersion,
    ushort RecordBytes,
    IReadOnlyList<TpmPeiTraceRecord> Records,
    TpmPeiObserverProvenance Provenance,
    bool HobListFound,
    bool HobEndFound,
    bool MalformedHob,
    bool MatchingHobFormatInvalid,
    byte TotalHobCount,
    byte GuidHobCount,
    byte MatchingTraceHobCount);

internal static partial class UefiTpmPeiTraceReader
{
    private const uint Signature = 0x31525054;
    private const uint RecordSignature = 0x31545050;
    private const ushort LegacyVersion = 1;
    private const ushort PolicyVersion = 2;
    private const ushort ChildPolicyVersion = 3;
    private const ushort XtpmVersion = 4;
    private const ushort CurrentVersion = 5;
    private const ushort RouteFixVersion = 6;
    private const ushort LegacyTraceBytes = 1236;
    private const ushort PolicyTraceBytes = 1940;
    private const ushort ChildPolicyTraceBytes = 5908;
    private const ushort XtpmTraceBytes = 5972;
    private const ushort CurrentTraceBytes = 7316;
    private const ushort RouteFixTraceBytes = 6196;
    private const ushort LegacyRecordBytes = 152;
    private const ushort PolicyRecordBytes = 240;
    private const ushort ChildPolicyRecordBytes = 736;
    private const ushort XtpmRecordBytes = 744;
    private const ushort CurrentRecordBytes = 912;
    private const ushort RouteFixRecordBytes = 772;
    private const int RoutingCapacity = 8;
    private const int RecordArrayOffset = 16;
    private const int MaximumRecords = 8;
    private const int PolicySnapshotCapacity = 72;
    private const int PolicyChildCount = 13;
    private static readonly int[] PolicyChildSizes = [1, 8, 3, 2, 8, 8, 37, 8, 37, 32, 3, 8, 228];
    private static readonly int[] PolicyChildOffsets = [0, 1, 9, 12, 14, 22, 30, 67, 75, 112, 144, 147, 155];
    private static readonly string[] PolicyChildPaths =
    [
        "+0C", "+10", "+10->+00", "+10->+04", "+14", "+1C", "+1C->+04",
        "+20", "+20->+04", "+34", "+38", "+3C", "+40"
    ];

    internal static TpmPeiTraceReport Parse(ReadOnlySpan<byte> source)
    {
        if (source.Length < 8 || U32(source, 0) != Signature)
        {
            throw new InvalidDataException("TpmDebugReportInvalid");
        }

        ushort version = U16(source, 4);
        int traceBytes = version switch
        {
            LegacyVersion => LegacyTraceBytes,
            PolicyVersion => PolicyTraceBytes,
            ChildPolicyVersion => ChildPolicyTraceBytes,
            XtpmVersion => XtpmTraceBytes,
            CurrentVersion => CurrentTraceBytes,
            RouteFixVersion => RouteFixTraceBytes,
            _ => 0
        };
        int recordBytes = version switch
        {
            LegacyVersion => LegacyRecordBytes,
            PolicyVersion => PolicyRecordBytes,
            ChildPolicyVersion => ChildPolicyRecordBytes,
            XtpmVersion => XtpmRecordBytes,
            CurrentVersion => CurrentRecordBytes,
            RouteFixVersion => RouteFixRecordBytes,
            _ => 0
        };
        if (traceBytes == 0 || source.Length != traceBytes || U16(source, 6) != traceBytes)
        {
            throw new InvalidDataException("TpmDebugReportInvalid");
        }

        uint count = U32(source, 8);
        uint diagnostics = U32(source, 12);
        if (count > MaximumRecords)
        {
            throw new InvalidDataException("TpmDebugReportInvalid");
        }

        int crcOffset = traceBytes - sizeof(uint);
        uint storedCrc = U32(source, crcOffset);
        byte[] crcBuffer = source.ToArray();
        crcBuffer.AsSpan(crcOffset, sizeof(uint)).Clear();
        if (Crc32(crcBuffer) != storedCrc)
        {
            throw new InvalidDataException("TpmDebugReportInvalid");
        }

        var records = new List<TpmPeiTraceRecord>(checked((int)count));
        for (int index = 0; index < count; index++)
        {
            int offset = RecordArrayOffset + index * recordBytes;
            if (U32(source, offset) != RecordSignature || U16(source, offset + 4) != version || U16(source, offset + 6) != recordBytes)
            {
                throw new InvalidDataException("TpmDebugReportInvalid");
            }

            var localities = new TpmPeiTraceLocality[5];
            int localityOffset = offset + 72;
            for (int locality = 0; locality < localities.Length; locality++)
            {
                int current = localityOffset + locality * 16;
                localities[locality] = new(
                    source[current],
                    source[current + 1],
                    U32(source, current + 4),
                    U32(source, current + 8),
                    U32(source, current + 12));
            }

            uint policyLocateStatus = 0x80000006u;
            uint policyPpi = 0;
            ushort policyBytes = 0;
            ushort policyFlags = 0;
            uint policyHash = 0;
            byte[] policySnapshot = Array.Empty<byte>();
            if (version >= PolicyVersion)
            {
                policyLocateStatus = U32(source, offset + 152);
                policyPpi = U32(source, offset + 156);
                policyBytes = U16(source, offset + 160);
                policyFlags = U16(source, offset + 162);
                policyHash = U32(source, offset + 164);
                if (policyBytes > PolicySnapshotCapacity)
                {
                    throw new InvalidDataException("TpmDebugReportInvalid");
                }
                policySnapshot = source.Slice(offset + 168, policyBytes).ToArray();
            }

            uint childMask = 0;
            uint childHash = 0;
            IReadOnlyList<TpmPeiPolicyChild> children = Array.Empty<TpmPeiPolicyChild>();
            if (version >= ChildPolicyVersion)
            {
                childMask = U32(source, offset + 240);
                childHash = U32(source, offset + 244);
                int addressesOffset = offset + 248;
                int hashesOffset = addressesOffset + PolicyChildCount * 4;
                int dataOffset = hashesOffset + PolicyChildCount * 4;
                var parsedChildren = new TpmPeiPolicyChild[PolicyChildCount];
                for (int child = 0; child < PolicyChildCount; child++)
                {
                    int size = PolicyChildSizes[child];
                    int childDataOffset = PolicyChildOffsets[child];
                    bool captured = (childMask & (1u << child)) != 0;
                    byte[] data = captured
                        ? source.Slice(dataOffset + childDataOffset, size).ToArray()
                        : Array.Empty<byte>();
                    parsedChildren[child] = new(
                        child,
                        PolicyChildPaths[child],
                        U32(source, addressesOffset + child * 4),
                        size,
                        U32(source, hashesOffset + child * 4),
                        data,
                        captured);
                }
                children = parsedChildren;
            }

            uint xtpmControl232C = uint.MaxValue;
            uint xtpmSnapshotFlags = 0;
            if (version >= XtpmVersion)
            {
                xtpmControl232C = U32(source, offset + 736);
                xtpmSnapshotFlags = U32(source, offset + 740);
            }

            uint routingFlags = 0;
            IReadOnlyList<TpmPeiIoSadRoute> routing = Array.Empty<TpmPeiIoSadRoute>();
            if (version == CurrentVersion)
            {
                uint routingCount = U32(source, offset + 744);
                routingFlags = U32(source, offset + 748);
                if (routingCount > RoutingCapacity)
                {
                    throw new InvalidDataException("TpmDebugReportInvalid");
                }
                var parsedRoutes = new TpmPeiIoSadRoute[routingCount];
                for (int route = 0; route < parsedRoutes.Length; route++)
                {
                    int current = offset + 752 + route * 20;
                    parsedRoutes[route] = new(source[current], U16(source, current + 2),
                        U32(source, current + 4), U32(source, current + 8),
                        U32(source, current + 12), U32(source, current + 16));
                }
                routing = parsedRoutes;
            }

            uint routeFixFlags = 0;
            uint routeFixLgmrBefore = uint.MaxValue;
            uint routeFixLgmrRequested = uint.MaxValue;
            uint routeFixLgmrAfter = uint.MaxValue;
            uint routeFixTpmDidVidAfter = uint.MaxValue;
            uint routeFixInterfaceIdAfter = uint.MaxValue;
            uint routeFixStatus = 0x80000006u;
            if (version == RouteFixVersion)
            {
                routeFixFlags = U32(source, offset + 744);
                routeFixLgmrBefore = U32(source, offset + 748);
                routeFixLgmrRequested = U32(source, offset + 752);
                routeFixLgmrAfter = U32(source, offset + 756);
                routeFixTpmDidVidAfter = U32(source, offset + 760);
                routeFixInterfaceIdAfter = U32(source, offset + 764);
                routeFixStatus = U32(source, offset + 768);
            }

            records.Add(new(
                (TpmPeiTraceStage)U32(source, offset + 8),
                U32(source, offset + 12),
                U32(source, offset + 16),
                U32(source, offset + 20),
                U16(source, offset + 24),
                U32(source, offset + 28),
                U32(source, offset + 32),
                U16(source, offset + 36),
                U16(source, offset + 38),
                U32(source, offset + 40),
                U32(source, offset + 44),
                U32(source, offset + 48),
                U32(source, offset + 52),
                U32(source, offset + 56),
                U32(source, offset + 60),
                U32(source, offset + 64),
                U32(source, offset + 68),
                localities,
                policyLocateStatus,
                policyPpi,
                policyBytes,
                policyFlags,
                policyHash,
                policySnapshot,
                childMask,
                childHash,
                children,
                xtpmControl232C,
                xtpmSnapshotFlags,
                routingFlags,
                routing,
                routeFixFlags,
                routeFixLgmrBefore,
                routeFixLgmrRequested,
                routeFixLgmrAfter,
                routeFixTpmDidVidAfter,
                routeFixInterfaceIdAfter,
                routeFixStatus));
        }

        TpmPeiObserverProvenance provenance = ClassifyProvenance(version, records);

        return new(
            version,
            checked((ushort)recordBytes),
            records,
            provenance,
            (diagnostics & (1u << 0)) != 0,
            (diagnostics & (1u << 1)) != 0,
            (diagnostics & (1u << 2)) != 0,
            (diagnostics & (1u << 3)) != 0,
            (byte)((diagnostics >> 8) & 0xFF),
            (byte)((diagnostics >> 16) & 0xFF),
            (byte)((diagnostics >> 24) & 0xFF));
    }

    private static TpmPeiObserverProvenance ClassifyProvenance(
        ushort version,
        IReadOnlyList<TpmPeiTraceRecord> records)
    {
        bool retiredCf8 = records.Any(record => record.PreLatchViaLegacyCf8Cfc);
        bool stableStage26 = version == XtpmVersion &&
            !retiredCf8 &&
            records.Any(record =>
                record.Stage == TpmPeiTraceStage.PciCfg2Ready &&
                record.PreLatchCpuBusNoValid &&
                record.PreLatchIoSadIdValid &&
                record.PreLatchLtControlReadable);
        bool quarantinedV5 = version == CurrentVersion;
        bool stage60RouteFix = version == RouteFixVersion;

        TpmPeiObserverProvenanceKind kind = retiredCf8
            ? TpmPeiObserverProvenanceKind.Stage27RetiredCf8Cfc
            : stableStage26
                ? TpmPeiObserverProvenanceKind.Stage26StablePciCfg2First
                : quarantinedV5
                    ? TpmPeiObserverProvenanceKind.Stage18QuarantinedV5
                    : stage60RouteFix
                        ? TpmPeiObserverProvenanceKind.Stage60LgmrRouteFix
                        : version < XtpmVersion
                            ? TpmPeiObserverProvenanceKind.LegacyTrace
                            : TpmPeiObserverProvenanceKind.Unknown;

        return new(
            kind,
            StableBaselineConfirmed: kind == TpmPeiObserverProvenanceKind.Stage26StablePciCfg2First,
            RetiredEarlyCf8Observed: retiredCf8,
            QuarantinedBroadObserverObserved: quarantinedV5,
            RequiresFirmwareRollback: retiredCf8 || quarantinedV5);
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            uint x = (crc ^ value) & 0xFFu;
            for (int bit = 0; bit < 8; bit++)
            {
                x = (x >> 1) ^ ((x & 1u) != 0 ? 0xEDB88320u : 0u);
            }
            crc = (crc >> 8) ^ x;
        }
        return ~crc;
    }
}
