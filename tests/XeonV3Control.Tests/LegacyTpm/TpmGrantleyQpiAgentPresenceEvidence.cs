namespace XeonV3Control.App.Hardware;

internal sealed record TpmGrantleyQpiAgentPresenceSnapshot(
    byte IioBus,
    byte UncoreBus,
    byte QpiAgentIndex,
    byte Device,
    uint? VendorDevice,
    uint? LinkStatus,
    byte? LinkInitializationStatus,
    bool? LinkInNormalOperation,
    uint? PeerParameter2,
    byte? PeerSocketId,
    byte? PeerAgentPresence,
    bool? ConfigAgentPresent,
    bool? FirmwareAgentPresent,
    bool? RouterAgentPresent,
    bool? LtAgentPresent,
    bool? IoProxyAgentPresent,
    bool? HomeAgentPresent,
    bool? CachingAgentPresent,
    string? Error);

internal sealed record TpmGrantleyQpiAgentPresenceCorrelation(
    bool EvidenceAvailable,
    int NormalOperationLinkCount,
    int ValidParameter2LinkCount,
    IReadOnlyList<byte> ObservedPeerSocketIds,
    bool AgentPresenceConsistentPerPeerSocket,
    IReadOnlyList<byte> PeerSocketIdsAdvertisingLtAgent,
    bool ExactlyOnePeerSocketAdvertisesLtAgent,
    byte? LtAgentSocketId,
    byte? LtAgentNodeId,
    byte? LegacyMasterNodeId,
    IReadOnlyList<byte> TxtTargetNodeIds,
    bool SecurityRouteMismatchObserved,
    bool? LtAgentMatchesLegacyMaster,
    bool? LtAgentDiffersFromTxtTarget,
    bool EvidenceCompleteForTwoSocketConclusion,
    bool SecurityTargetContradictsAdvertisedLtAgent);

internal static class TpmGrantleyQpiAgentPresenceEvidence
{
    // Intel Grantley QPI_LEP2 byte layout (QpiSi.h).
    internal const byte ConfigAgentBit = 1 << 0;
    internal const byte FirmwareAgentBit = 1 << 1;
    internal const byte RouterAgentBit = 1 << 2;
    internal const byte LtAgentBit = 1 << 4;
    internal const byte IoProxyAgentBit = 1 << 5;
    internal const byte HomeAgentBit = 1 << 6;
    internal const byte CachingAgentBit = 1 << 7;

    internal static TpmGrantleyQpiAgentPresenceSnapshot BuildSnapshot(
        byte iioBus,
        byte uncoreBus,
        byte qpiAgentIndex,
        byte device,
        uint? vendorDevice,
        uint? linkStatus,
        byte? linkInitializationStatus,
        bool? linkInNormalOperation,
        uint? peerParameter2,
        string? error = null)
    {
        byte? peerSocketId = null;
        byte? peerAgentPresence = null;
        string? decodeError = null;

        if (error is null && peerParameter2.HasValue)
        {
            if (TryDecodePeerParameter2(
                peerParameter2.Value,
                out byte decodedSocketId,
                out byte decodedAgentPresence,
                out string? parameter2Error))
            {
                peerSocketId = decodedSocketId;
                peerAgentPresence = decodedAgentPresence;
            }
            else
            {
                decodeError = parameter2Error;
            }
        }

        string? effectiveError = error ?? decodeError;
        bool? configAgentPresent = DecodeFlag(peerAgentPresence, ConfigAgentBit);
        bool? firmwareAgentPresent = DecodeFlag(peerAgentPresence, FirmwareAgentBit);
        bool? routerAgentPresent = DecodeFlag(peerAgentPresence, RouterAgentBit);
        bool? ltAgentPresent = DecodeFlag(peerAgentPresence, LtAgentBit);
        bool? ioProxyAgentPresent = DecodeFlag(peerAgentPresence, IoProxyAgentBit);
        bool? homeAgentPresent = DecodeFlag(peerAgentPresence, HomeAgentBit);
        bool? cachingAgentPresent = DecodeFlag(peerAgentPresence, CachingAgentBit);

        return new TpmGrantleyQpiAgentPresenceSnapshot(
            iioBus,
            uncoreBus,
            qpiAgentIndex,
            device,
            vendorDevice,
            linkStatus,
            linkInitializationStatus,
            linkInNormalOperation,
            peerParameter2,
            peerSocketId,
            peerAgentPresence,
            configAgentPresent,
            firmwareAgentPresent,
            routerAgentPresent,
            ltAgentPresent,
            ioProxyAgentPresent,
            homeAgentPresent,
            cachingAgentPresent,
            effectiveError);
    }

    internal static bool TryDecodePeerParameter2(
        uint parameter2,
        out byte peerSocketId,
        out byte peerAgentPresence,
        out string? error)
    {
        peerSocketId = 0;
        peerAgentPresence = 0;
        error = null;

        Span<byte> bytes = stackalloc byte[4]
        {
            checked((byte)(parameter2 & 0xFFu)),
            checked((byte)((parameter2 >> 8) & 0xFFu)),
            checked((byte)((parameter2 >> 16) & 0xFFu)),
            checked((byte)((parameter2 >> 24) & 0xFFu))
        };

        int activeByteIndex = -1;
        int activeByteCount = 0;
        for (int index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] == 0)
            {
                continue;
            }

            activeByteIndex = index;
            activeByteCount++;
        }

        if (activeByteCount != 1)
        {
            error = $"QPILP2 must contain exactly one non-zero peer-agent byte; raw=0x{parameter2:X8}, activeBytes={activeByteCount}";
            return false;
        }

        // Grantley QpiLib.c ParseCpuLep maps the four QPILP2 bytes in reverse order:
        // byte0 -> SOCKET_ID 3, byte1 -> 2, byte2 -> 1, byte3 -> 0.
        peerSocketId = checked((byte)(3 - activeByteIndex));
        peerAgentPresence = bytes[activeByteIndex];
        return true;
    }

    internal static TpmGrantleyQpiAgentPresenceCorrelation BuildCorrelation(
        IReadOnlyList<TpmGrantleyQpiAgentPresenceSnapshot> snapshots,
        byte? legacyMasterNodeId,
        byte? socket0NodeId,
        byte? socket1NodeId,
        IReadOnlyList<byte> txtTargetNodeIds,
        bool securityRouteMismatchObserved)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(txtTargetNodeIds);

        TpmGrantleyQpiAgentPresenceSnapshot[] normalLinks = snapshots
            .Where(snapshot => snapshot.Error is null && snapshot.LinkInNormalOperation == true)
            .ToArray();
        TpmGrantleyQpiAgentPresenceSnapshot[] validParameter2 = normalLinks
            .Where(snapshot =>
                snapshot.PeerSocketId.HasValue &&
                snapshot.PeerAgentPresence.HasValue &&
                snapshot.LtAgentPresent.HasValue)
            .ToArray();

        byte[] observedPeerSocketIds = validParameter2
            .Select(snapshot => snapshot.PeerSocketId!.Value)
            .Distinct()
            .OrderBy(value => value)
            .ToArray();

        bool agentPresenceConsistentPerPeerSocket = validParameter2
            .GroupBy(snapshot => snapshot.PeerSocketId!.Value)
            .All(group => group.Select(snapshot => snapshot.PeerAgentPresence!.Value).Distinct().Count() == 1);

        byte[] peerSocketIdsAdvertisingLtAgent = validParameter2
            .Where(snapshot => snapshot.LtAgentPresent == true)
            .Select(snapshot => snapshot.PeerSocketId!.Value)
            .Distinct()
            .OrderBy(value => value)
            .ToArray();

        bool exactlyOnePeerSocketAdvertisesLtAgent = peerSocketIdsAdvertisingLtAgent.Length == 1;
        byte? ltAgentSocketId = exactlyOnePeerSocketAdvertisesLtAgent
            ? peerSocketIdsAdvertisingLtAgent[0]
            : null;
        byte? ltAgentNodeId = ltAgentSocketId switch
        {
            0 => socket0NodeId,
            1 => socket1NodeId,
            _ => null
        };

        byte[] distinctTxtTargets = txtTargetNodeIds
            .Distinct()
            .OrderBy(value => value)
            .ToArray();
        bool? ltAgentMatchesLegacyMaster = ltAgentNodeId.HasValue && legacyMasterNodeId.HasValue
            ? ltAgentNodeId.Value == legacyMasterNodeId.Value
            : null;
        bool? ltAgentDiffersFromTxtTarget = ltAgentNodeId.HasValue && distinctTxtTargets.Length == 1
            ? ltAgentNodeId.Value != distinctTxtTargets[0]
            : null;

        bool evidenceAvailable = normalLinks.Length > 0 && validParameter2.Length == normalLinks.Length;
        bool bothTwoSocketPeersObserved = observedPeerSocketIds.Contains((byte)0) && observedPeerSocketIds.Contains((byte)1);
        bool evidenceCompleteForTwoSocketConclusion =
            evidenceAvailable &&
            bothTwoSocketPeersObserved &&
            agentPresenceConsistentPerPeerSocket &&
            exactlyOnePeerSocketAdvertisesLtAgent &&
            ltAgentNodeId.HasValue &&
            legacyMasterNodeId.HasValue &&
            distinctTxtTargets.Length == 1 &&
            securityRouteMismatchObserved;
        bool securityTargetContradictsAdvertisedLtAgent =
            evidenceCompleteForTwoSocketConclusion &&
            ltAgentMatchesLegacyMaster == true &&
            ltAgentDiffersFromTxtTarget == true;

        return new TpmGrantleyQpiAgentPresenceCorrelation(
            evidenceAvailable,
            normalLinks.Length,
            validParameter2.Length,
            observedPeerSocketIds,
            agentPresenceConsistentPerPeerSocket,
            peerSocketIdsAdvertisingLtAgent,
            exactlyOnePeerSocketAdvertisesLtAgent,
            ltAgentSocketId,
            ltAgentNodeId,
            legacyMasterNodeId,
            distinctTxtTargets,
            securityRouteMismatchObserved,
            ltAgentMatchesLegacyMaster,
            ltAgentDiffersFromTxtTarget,
            evidenceCompleteForTwoSocketConclusion,
            securityTargetContradictsAdvertisedLtAgent);
    }

    private static bool? DecodeFlag(byte? value, byte mask) =>
        value.HasValue ? (value.Value & mask) != 0 : null;
}
