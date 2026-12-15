using System.Buffers.Binary;

namespace XeonV3Control.App.Hardware;

internal sealed record UefiTxtGetsecPackageReport(
    uint PackageId,
    uint EnabledProcessorCount,
    uint CompletedProcessorCount,
    uint SmxSupportedCount,
    uint FeatureControlReadCount,
    uint GetsecExecutedCount,
    uint ChipsetPresentCount,
    uint CapabilityAnd,
    uint CapabilityOr,
    uint FirstProcessorNumber,
    uint FirstCpuid1Eax,
    uint FirstCpuid1Ecx,
    ulong FeatureControlAnd,
    ulong FeatureControlOr,
    ulong FirstOriginalCr4,
    ulong FirstIa32FeatureControl,
    uint FirstGetsecCapabilitiesEax)
{
    public bool AllEnabledProcessorsCompleted => EnabledProcessorCount != 0 && CompletedProcessorCount == EnabledProcessorCount;
    public bool AllEnabledProcessorsSmxSupported => EnabledProcessorCount != 0 && SmxSupportedCount == EnabledProcessorCount;
    public bool AllEnabledProcessorsGetsecExecuted => EnabledProcessorCount != 0 && GetsecExecutedCount == EnabledProcessorCount;
    public bool AllGetsecQueriesReportTxtCapableChipset => GetsecExecutedCount != 0 && ChipsetPresentCount == GetsecExecutedCount;
    public bool CapabilityValuesConsistent => GetsecExecutedCount <= 1 || CapabilityAnd == CapabilityOr;
    public bool FeatureControlValuesConsistent => FeatureControlReadCount <= 1 || FeatureControlAnd == FeatureControlOr;
    public bool FeatureControlLockedOnAllReadProcessors => FeatureControlReadCount != 0 && (FeatureControlAnd & 1UL) != 0;
    public bool VmxInsideSmxEnabledOnAllReadProcessors => FeatureControlReadCount != 0 && (FeatureControlAnd & (1UL << 1)) != 0;
    public bool VmxOutsideSmxEnabledOnAllReadProcessors => FeatureControlReadCount != 0 && (FeatureControlAnd & (1UL << 2)) != 0;
    public bool SenterGlobalEnabledOnAllReadProcessors => FeatureControlReadCount != 0 && (FeatureControlAnd & (1UL << 15)) != 0;
    public uint SenterLocalFunctionEnableMaskAnd => (uint)((FeatureControlAnd >> 8) & 0x7FUL);
    public uint SenterLocalFunctionEnableMaskOr => (uint)((FeatureControlOr >> 8) & 0x7FUL);
}

internal sealed record UefiTxtGetsecProbeReport(
    ushort ReportVersion,
    uint ProbeVersion,
    uint Flags,
    uint Cpuid1Eax,
    uint Cpuid1Ecx,
    ulong OriginalCr4,
    uint GetsecCapabilitiesEax,
    ulong Ia32FeatureControl,
    ulong MpServicesLocateStatus,
    ulong MpGetNumberOfProcessorsStatus,
    ulong MpWhoAmIStatus,
    uint ProcessorCount,
    uint EnabledProcessorCount,
    uint BspProcessorNumber,
    uint ProcessorInfoFailureCount,
    uint CompletedProcessorCount,
    uint SmxSupportedCount,
    uint FeatureControlReadCount,
    uint GetsecExecutedCount,
    uint ChipsetPresentCount,
    uint StartupFailureCount,
    uint PackageCount,
    uint StoredPackageCount,
    uint FirstFailedProcessorNumber,
    ulong FirstStartupThisApStatus,
    uint GetsecCapabilitiesAnd,
    uint GetsecCapabilitiesOr,
    ulong Ia32FeatureControlAnd,
    ulong Ia32FeatureControlOr,
    uint PreTxtEsts,
    uint PreTxtSpadExist,
    uint PreTxtErrorCode,
    uint PreTxtSpadHigh,
    uint PostTxtEsts,
    uint PostTxtSpadExist,
    uint PostTxtErrorCode,
    uint PostTxtSpadHigh,
    IReadOnlyList<UefiTxtGetsecPackageReport> Packages)
{
    public bool SmxSupported => (Flags & (1u << 0)) != 0;
    public bool Cr4SmxeWasSet => (Flags & (1u << 1)) != 0;
    public bool Cr4SmxeTemporarilySet => (Flags & (1u << 2)) != 0;
    public bool GetsecCapabilitiesExecuted => (Flags & (1u << 3)) != 0;
    public bool TxtCapableChipsetPresent => (Flags & (1u << 4)) != 0;

    public bool MpServicesAvailable => ReportVersion >= 2 && (Flags & (1u << 5)) != 0;
    public bool AllEnabledProcessorsCompleted => ReportVersion >= 2 && (Flags & (1u << 6)) != 0;
    public bool AllEnabledProcessorsGetsecExecuted => ReportVersion >= 2 && (Flags & (1u << 7)) != 0;
    public bool AllEnabledProcessorsReportTxtCapableChipset => ReportVersion >= 2 && (Flags & (1u << 8)) != 0;
    public bool CapabilityAsymmetryObserved => ReportVersion >= 2 && (Flags & (1u << 9)) != 0;
    public bool FeatureControlAsymmetryObserved => ReportVersion >= 2 && (Flags & (1u << 10)) != 0;
    public bool PackageAsymmetryObserved => ReportVersion >= 2 && (Flags & (1u << 11)) != 0;
    public bool TxtPublicChangedDuringProbe => ReportVersion >= 2 && (Flags & (1u << 12)) != 0;
    public bool PackageStorageOverflow => ReportVersion >= 2 && (Flags & (1u << 13)) != 0;

    public bool Ia32FeatureControlLocked => ReportVersion >= 2 && (Ia32FeatureControl & 1UL) != 0;
    public bool VmxInsideSmxEnabled => ReportVersion >= 2 && (Ia32FeatureControl & (1UL << 1)) != 0;
    public bool VmxOutsideSmxEnabled => ReportVersion >= 2 && (Ia32FeatureControl & (1UL << 2)) != 0;
    public bool SenterGlobalEnabled => ReportVersion >= 2 && (Ia32FeatureControl & (1UL << 15)) != 0;
    public uint SenterLocalFunctionEnableMask => ReportVersion >= 2 ? (uint)((Ia32FeatureControl >> 8) & 0x7FUL) : 0u;

    public bool FeatureControlLockedOnAllReadProcessors => ReportVersion >= 2 && FeatureControlReadCount != 0 && (Ia32FeatureControlAnd & 1UL) != 0;
    public bool SenterGlobalEnabledOnAllReadProcessors => ReportVersion >= 2 && FeatureControlReadCount != 0 && (Ia32FeatureControlAnd & (1UL << 15)) != 0;
    public uint SenterLocalFunctionEnableMaskAnd => ReportVersion >= 2 ? (uint)((Ia32FeatureControlAnd >> 8) & 0x7FUL) : 0u;
    public uint SenterLocalFunctionEnableMaskOr => ReportVersion >= 2 ? (uint)((Ia32FeatureControlOr >> 8) & 0x7FUL) : 0u;

    public bool TxtPublicAllOnesBefore => ReportVersion >= 2 &&
        PreTxtEsts == uint.MaxValue && PreTxtSpadExist == uint.MaxValue &&
        PreTxtErrorCode == uint.MaxValue && PreTxtSpadHigh == uint.MaxValue;
    public bool TxtPublicAllOnesAfter => ReportVersion >= 2 &&
        PostTxtEsts == uint.MaxValue && PostTxtSpadExist == uint.MaxValue &&
        PostTxtErrorCode == uint.MaxValue && PostTxtSpadHigh == uint.MaxValue;

    public bool EnteraccsSupported => (GetsecCapabilitiesEax & (1u << 2)) != 0;
    public bool ExitacSupported => (GetsecCapabilitiesEax & (1u << 3)) != 0;
    public bool SenterSupported => (GetsecCapabilitiesEax & (1u << 4)) != 0;
    public bool SexitSupported => (GetsecCapabilitiesEax & (1u << 5)) != 0;
    public bool ParametersSupported => (GetsecCapabilitiesEax & (1u << 6)) != 0;
    public bool SmctrlSupported => (GetsecCapabilitiesEax & (1u << 7)) != 0;
    public bool WakeupSupported => (GetsecCapabilitiesEax & (1u << 8)) != 0;
}

internal static partial class UefiTxtGetsecProbeReader
{
    private const uint Signature = 0x31534754; // "TGS1"
    private const ushort PreviousVersion = 1;
    private const ushort CurrentVersion = 2;
    private const int PreviousReportBytes = 56;
    internal const int ReportBytes = 896;
    private const int PreviousCrcOffset = 52;
    private const int CurrentCrcOffset = 892;
    private const int PackageOffset = 188;
    private const int PackageBytes = 88;
    private const int MaximumPackages = 8;

    internal static UefiTxtGetsecProbeReport Parse(ReadOnlySpan<byte> source)
    {
        if (source.Length < 8 || U32(source, 0) != Signature)
        {
            throw new InvalidDataException("TxtGetsecProbeReportInvalid");
        }

        ushort version = U16(source, 4);
        int expectedBytes = version switch
        {
            PreviousVersion => PreviousReportBytes,
            CurrentVersion => ReportBytes,
            _ => 0
        };
        int crcOffset = version switch
        {
            PreviousVersion => PreviousCrcOffset,
            CurrentVersion => CurrentCrcOffset,
            _ => 0
        };
        if (expectedBytes == 0 || source.Length != expectedBytes || U16(source, 6) != expectedBytes)
        {
            throw new InvalidDataException("TxtGetsecProbeReportInvalid");
        }

        uint expectedCrc = U32(source, crcOffset);
        Span<byte> crcBuffer = stackalloc byte[ReportBytes];
        source.CopyTo(crcBuffer);
        BinaryPrimitives.WriteUInt32LittleEndian(crcBuffer.Slice(crcOffset, 4), 0);
        if (Crc32(crcBuffer[..expectedBytes]) != expectedCrc)
        {
            throw new InvalidDataException("TxtGetsecProbeReportInvalid");
        }

        return version == PreviousVersion ? ParseVersion1(source) : ParseVersion2(source);
    }

    private static UefiTxtGetsecProbeReport ParseVersion1(ReadOnlySpan<byte> source)
    {
        uint flags = U32(source, 12);
        uint getsecCapabilities = U32(source, 32);
        ValidateBsp(flags, getsecCapabilities);

        return new UefiTxtGetsecProbeReport(
            PreviousVersion,
            U32(source, 8),
            flags,
            U32(source, 16),
            U32(source, 20),
            U64(source, 24),
            getsecCapabilities,
            0,
            0, 0, 0,
            0, 0, uint.MaxValue, 0, 0, 0, 0, 0, 0, 0,
            0, 0, uint.MaxValue, 0,
            0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0,
            Array.Empty<UefiTxtGetsecPackageReport>());
    }

    private static UefiTxtGetsecProbeReport ParseVersion2(ReadOnlySpan<byte> source)
    {
        uint flags = U32(source, 12);
        uint bspGetsec = U32(source, 40);
        ValidateBsp(flags, bspGetsec);

        uint processorCount = U32(source, 72);
        uint enabledProcessorCount = U32(source, 76);
        uint processorInfoFailureCount = U32(source, 84);
        uint completedProcessorCount = U32(source, 88);
        uint smxSupportedCount = U32(source, 92);
        uint featureControlReadCount = U32(source, 96);
        uint getsecExecutedCount = U32(source, 100);
        uint chipsetPresentCount = U32(source, 104);
        uint startupFailureCount = U32(source, 108);
        uint packageCount = U32(source, 112);
        uint storedPackageCount = U32(source, 116);
        uint capabilityAnd = U32(source, 132);
        uint capabilityOr = U32(source, 136);
        ulong featureControlAnd = U64(source, 140);
        ulong featureControlOr = U64(source, 148);

        if (enabledProcessorCount > processorCount || completedProcessorCount > enabledProcessorCount ||
            smxSupportedCount > completedProcessorCount || featureControlReadCount > completedProcessorCount ||
            getsecExecutedCount > completedProcessorCount || chipsetPresentCount > getsecExecutedCount ||
            storedPackageCount > MaximumPackages || packageCount < storedPackageCount)
        {
            throw new InvalidDataException("TxtGetsecProbeReportInvalid");
        }
        if ((getsecExecutedCount == 0 && (capabilityAnd != 0 || capabilityOr != 0)) ||
            (featureControlReadCount == 0 && (featureControlAnd != 0 || featureControlOr != 0)))
        {
            throw new InvalidDataException("TxtGetsecProbeReportInvalid");
        }

        bool mpAvailable = (flags & (1u << 5)) != 0;
        bool computedComplete = mpAvailable && U64(source, 56) == 0 && enabledProcessorCount != 0 &&
            processorInfoFailureCount == 0 && startupFailureCount == 0 &&
            completedProcessorCount == enabledProcessorCount;
        bool computedGetsecComplete = computedComplete && getsecExecutedCount == enabledProcessorCount;
        bool computedChipsetComplete = computedGetsecComplete && chipsetPresentCount == enabledProcessorCount;
        bool capabilityAsymmetry = getsecExecutedCount > 1 && capabilityAnd != capabilityOr;
        bool featureControlAsymmetry = featureControlReadCount > 1 && featureControlAnd != featureControlOr;
        bool txtPublicChanged = U32(source, 156) != U32(source, 172) ||
                                U32(source, 160) != U32(source, 176) ||
                                U32(source, 164) != U32(source, 180) ||
                                U32(source, 168) != U32(source, 184);
        if (((flags & (1u << 6)) != 0) != computedComplete ||
            ((flags & (1u << 7)) != 0) != computedGetsecComplete ||
            ((flags & (1u << 8)) != 0) != computedChipsetComplete ||
            ((flags & (1u << 9)) != 0) != capabilityAsymmetry ||
            ((flags & (1u << 10)) != 0) != featureControlAsymmetry ||
            ((flags & (1u << 12)) != 0) != txtPublicChanged)
        {
            throw new InvalidDataException("TxtGetsecProbeReportInvalid");
        }

        var packages = new List<UefiTxtGetsecPackageReport>(checked((int)storedPackageCount));
        for (int index = 0; index < storedPackageCount; index++)
        {
            int offset = PackageOffset + (index * PackageBytes);
            uint packageEnabled = U32(source, offset + 4);
            uint packageCompleted = U32(source, offset + 8);
            uint packageSmx = U32(source, offset + 12);
            uint packageFeatureReads = U32(source, offset + 16);
            uint packageGetsec = U32(source, offset + 20);
            uint packageChipset = U32(source, offset + 24);
            uint packageCapabilityAnd = U32(source, offset + 28);
            uint packageCapabilityOr = U32(source, offset + 32);
            ulong packageFeatureAnd = U64(source, offset + 48);
            ulong packageFeatureOr = U64(source, offset + 56);
            if (packageCompleted > packageEnabled || packageSmx > packageCompleted ||
                packageFeatureReads > packageCompleted || packageGetsec > packageCompleted ||
                packageChipset > packageGetsec ||
                (packageGetsec == 0 && (packageCapabilityAnd != 0 || packageCapabilityOr != 0)) ||
                (packageFeatureReads == 0 && (packageFeatureAnd != 0 || packageFeatureOr != 0)))
            {
                throw new InvalidDataException("TxtGetsecProbeReportInvalid");
            }

            packages.Add(new UefiTxtGetsecPackageReport(
                U32(source, offset),
                packageEnabled,
                packageCompleted,
                packageSmx,
                packageFeatureReads,
                packageGetsec,
                packageChipset,
                packageCapabilityAnd,
                packageCapabilityOr,
                U32(source, offset + 36),
                U32(source, offset + 40),
                U32(source, offset + 44),
                packageFeatureAnd,
                packageFeatureOr,
                U64(source, offset + 64),
                U64(source, offset + 72),
                U32(source, offset + 80)));
        }

        bool packageAsymmetry = false;
        if (packages.Count > 1)
        {
            UefiTxtGetsecPackageReport first = packages[0];
            for (int index = 1; index < packages.Count; index++)
            {
                UefiTxtGetsecPackageReport current = packages[index];
                if (first.CapabilityAnd != current.CapabilityAnd || first.CapabilityOr != current.CapabilityOr ||
                    first.FeatureControlAnd != current.FeatureControlAnd || first.FeatureControlOr != current.FeatureControlOr ||
                    first.AllGetsecQueriesReportTxtCapableChipset != current.AllGetsecQueriesReportTxtCapableChipset)
                {
                    packageAsymmetry = true;
                    break;
                }
            }
        }
        if (((flags & (1u << 11)) != 0) != packageAsymmetry)
        {
            throw new InvalidDataException("TxtGetsecProbeReportInvalid");
        }

        return new UefiTxtGetsecProbeReport(
            CurrentVersion,
            U32(source, 8),
            flags,
            U32(source, 16),
            U32(source, 20),
            U64(source, 24),
            bspGetsec,
            U64(source, 32),
            U64(source, 48),
            U64(source, 56),
            U64(source, 64),
            processorCount,
            enabledProcessorCount,
            U32(source, 80),
            processorInfoFailureCount,
            completedProcessorCount,
            smxSupportedCount,
            featureControlReadCount,
            getsecExecutedCount,
            chipsetPresentCount,
            startupFailureCount,
            packageCount,
            storedPackageCount,
            U32(source, 120),
            U64(source, 124),
            capabilityAnd,
            capabilityOr,
            featureControlAnd,
            featureControlOr,
            U32(source, 156),
            U32(source, 160),
            U32(source, 164),
            U32(source, 168),
            U32(source, 172),
            U32(source, 176),
            U32(source, 180),
            U32(source, 184),
            packages);
    }

    private static void ValidateBsp(uint flags, uint getsecCapabilities)
    {
        bool executed = (flags & (1u << 3)) != 0;
        bool reportedChipsetPresent = (flags & (1u << 4)) != 0;
        bool decodedChipsetPresent = (getsecCapabilities & 1u) != 0;
        if (executed && reportedChipsetPresent != decodedChipsetPresent)
        {
            throw new InvalidDataException("TxtGetsecProbeReportInvalid");
        }
        if (!executed && (getsecCapabilities != 0 || reportedChipsetPresent))
        {
            throw new InvalidDataException("TxtGetsecProbeReportInvalid");
        }
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    private static uint U32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static ulong U64(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);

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
