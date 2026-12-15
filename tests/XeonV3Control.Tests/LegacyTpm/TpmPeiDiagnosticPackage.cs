using System.Buffers.Binary;
using System.Security.Cryptography;

namespace XeonV3Control.Core;

/// <summary>Recognizes the archived TPM route-fix PEIM and its APRIORI entry.</summary>
internal static class TpmPeiDiagnosticPackage
{
    internal static readonly Guid ObserverFileGuid = TpmFirmwareInspector.LegacyPeiObserverFileGuid;

    private static readonly Guid AprioriFileGuid = new("1b45cc0a-156a-428a-af62-49864da0e6e6");
    internal static readonly Guid PeiRamBootGuid = new("08efd15d-ec55-4023-b648-7ba40df7d05d");
    private static readonly Guid PchInitGuid = new("fd236ae7-0791-48c4-b29e-29bdeee1a838");
    internal static readonly Guid PadFileGuid = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

    private const string ResourceFolder = "Firmware.TpmDebug";
    private const string ResourceFile = "XeonV3TpmPeiObserver.ffs";
    private const string ExpectedPeiRamBootSha256 = "672C645B94E6527C43082F1FD01658A546957EB9EEB610AB3480E08F68ABEF95";

    // This is a board/firmware-layout compatibility signature, not a generic X99 offset table.
    // Every value is revalidated before mutation.
    private const int ExpectedImageBytes = 0x01000000;
    internal const int ExpectedPeiVolumeOffset = 0x00DA0000;
    private const int ExpectedAprioriOffset = 0x00DA0078;
    internal const int ExpectedAprioriSlotGuidOffset = 0x00DA0124;
    internal const int ExpectedObserverOffset = 0x00EB3990;
    internal const int ExpectedOriginalPadSize = 0x0014A528;
    internal const int ExpectedFixedDataStart = 0x00FFD000;
    private const byte PeimFfsType = 0x06;
    private const byte RawSectionType = 0x19;

    private static readonly Guid[] ExpectedApriori =
    [
        new("e9dd7f62-25ec-4f9d-a4ab-aad20bf59a10"),
        new("9029f23e-e1ee-40d1-9382-36dd61a63eaa"),
        new("9b3ada4f-ae56-4c24-8dea-f03b7558ae50"),
        new("0d1ed2f7-e92b-4562-92dd-5c82ec917eae"),
        new("838dcf34-907b-4d55-9a4b-a0ef7167b5f4"),
        new("01359d99-9446-456d-ada4-50a711c03ada"),
        new("c1fbd624-27ea-40d1-aa48-94c3dc5c7e0d"),
        new("1d88c542-9df7-424a-aa90-02b61f286938"),
        new("147b4839-5dbe-413f-917f-dfeb687c6312"),
        PeiRamBootGuid,
        PchInitGuid,
        new("654fe61a-2eda-4749-a76a-56ed7ade1cbe"),
        new("1988a1d8-04fc-4d68-b58d-636f36f30d82")
    ];

    internal readonly record struct State(bool Compatible, bool Installed, bool Current, int ObserverSize, int ObserverSpan);

    internal static bool HasObserverAprioriHook(ReadOnlySpan<byte> source)
    {
        if (ExpectedAprioriSlotGuidOffset < 0 ||
            ExpectedAprioriSlotGuidOffset > source.Length - AmiSecureBootSpecification.FfsNameBytes)
        {
            return false;
        }

        return new Guid(source.Slice(ExpectedAprioriSlotGuidOffset, AmiSecureBootSpecification.FfsNameBytes)) == ObserverFileGuid;
    }

    internal static State Inspect(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (source.Length != ExpectedImageBytes)
        {
            return default;
        }

        FirmwareVolume? peiVolume = image.Volumes.SingleOrDefault(volume => volume.Offset == ExpectedPeiVolumeOffset);
        if (peiVolume is null || !UefiFfsVolumeScanner.TryReadFiles(source, peiVolume, token, out UefiFfsVolumeLayout layout,
                out IReadOnlyList<UefiFfsFileLocation> files) || layout.EraseByte != byte.MaxValue)
        {
            return default;
        }

        UefiFfsFileLocation[] aprioriMatches = files.Where(file => file.Guid == AprioriFileGuid).ToArray();
        UefiFfsFileLocation[] ramBootMatches = files.Where(file => file.Guid == PeiRamBootGuid).ToArray();
        if (aprioriMatches.Length != 1 || ramBootMatches.Length != 1 || aprioriMatches[0].Offset != ExpectedAprioriOffset)
        {
            return default;
        }

        UefiFfsFileLocation apriori = aprioriMatches[0];
        UefiFfsFileLocation ramBoot = ramBootMatches[0];
        string ramBootHash = Convert.ToHexString(SHA256.HashData(source.Slice(ramBoot.Offset, ramBoot.Size)));
        if (!string.Equals(ramBootHash, ExpectedPeiRamBootSha256, StringComparison.Ordinal))
        {
            return default;
        }

        if (!TryReadApriori(source, apriori, out int payloadOffset, out Guid[] order) ||
            payloadOffset + 9 * 16 != ExpectedAprioriSlotGuidOffset || order.Length != ExpectedApriori.Length)
        {
            return default;
        }

        bool cleanOrder = true;
        bool instrumentedOrder = true;
        for (int index = 0; index < order.Length; index++)
        {
            Guid expected = ExpectedApriori[index];
            if (order[index] != expected)
            {
                cleanOrder = false;
            }

            Guid instrumentedExpected = index == 9 ? ObserverFileGuid : expected;
            if (order[index] != instrumentedExpected)
            {
                instrumentedOrder = false;
            }
        }
        if (!cleanOrder && !instrumentedOrder)
        {
            return default;
        }

        byte[] currentObserver = AdaptPhysicalState(EmbeddedObserver(), layout.EraseByte);
        int currentSpan = Align(currentObserver.Length, AmiSecureBootSpecification.FfsAlignmentBytes);
        if (ExpectedObserverOffset > source.Length - currentSpan - AmiSecureBootSpecification.FfsFileHeaderBytes ||
            ExpectedFixedDataStart <= ExpectedObserverOffset + currentSpan + AmiSecureBootSpecification.FfsFileHeaderBytes)
        {
            return default;
        }

        if (instrumentedOrder)
        {
            if (!TryReadFfs(source, ExpectedObserverOffset, layout.End, layout.EraseByte, out FfsFileHeaderInfo installedHeader) ||
                installedHeader.Guid != ObserverFileGuid || installedHeader.Type != PeimFfsType ||
                installedHeader.State != FfsFileState.DataValid)
            {
                return default;
            }

            int installedSpan = Align(installedHeader.Size, AmiSecureBootSpecification.FfsAlignmentBytes);
            if (installedHeader.Size < AmiSecureBootSpecification.FfsFileHeaderBytes ||
                installedSpan <= 0 || installedSpan >= ExpectedOriginalPadSize ||
                ExpectedFixedDataStart <= ExpectedObserverOffset + installedSpan + AmiSecureBootSpecification.FfsFileHeaderBytes)
            {
                return default;
            }

            int padOffset = ExpectedObserverOffset + installedSpan;
            int expectedPadSize = ExpectedOriginalPadSize - installedSpan;
            bool padValid = TryReadFfs(source, padOffset, layout.End, layout.EraseByte, out FfsFileHeaderInfo padHeader) &&
                padHeader.Guid == PadFileGuid && padHeader.Type == UefiPiCode.FfsPad &&
                padHeader.Size == expectedPadSize && padHeader.State == FfsFileState.DataValid;
            if (!padValid)
            {
                return default;
            }

            bool current = installedHeader.Size == currentObserver.Length &&
                source.Slice(ExpectedObserverOffset, currentObserver.Length).SequenceEqual(currentObserver) &&
                HasDirectPe32Section(source.Slice(ExpectedObserverOffset, currentObserver.Length)) &&
                HasExpectedPe32ImageBase(source.Slice(ExpectedObserverOffset, currentObserver.Length)) &&
                HasNativeXipPe32Layout(source.Slice(ExpectedObserverOffset, currentObserver.Length));

            // Deliberately accept an older observer build here.  The GUID, APRIORI slot,
            // exact carve-out geometry and following PAD prove that this is a diagnostic
            // observer owned by this application and can be safely removed/upgraded.
            return new(true, true, current, installedHeader.Size, installedSpan);
        }

        bool cleanPad = TryReadFfs(source, ExpectedObserverOffset, layout.End, layout.EraseByte, out FfsFileHeaderInfo cleanHeader) &&
            cleanHeader.Guid == PadFileGuid && cleanHeader.Type == UefiPiCode.FfsPad &&
            cleanHeader.Size == ExpectedOriginalPadSize && cleanHeader.State == FfsFileState.DataValid;
        return cleanPad
            ? new(true, false, false, currentObserver.Length, currentSpan)
            : default;
    }

    private static bool HasNativeXipPe32Layout(ReadOnlySpan<byte> ffs)
    {
        int cursor = AmiSecureBootSpecification.FfsFileHeaderBytes;
        while (cursor <= ffs.Length - 4)
        {
            int size = ffs[cursor] | ffs[cursor + 1] << 8 | ffs[cursor + 2] << 16;
            byte type = ffs[cursor + 3];
            if (size < 4 || cursor > ffs.Length - size)
            {
                return false;
            }

            if (type == UefiPiCode.SectionPe32)
            {
                ReadOnlySpan<byte> pe = ffs.Slice(cursor + 4, size - 4);
                if (pe.Length < 0x40)
                {
                    return false;
                }

                int peOffset = BinaryPrimitives.ReadInt32LittleEndian(pe.Slice(0x3C, 4));
                if (peOffset < 0 || peOffset > pe.Length - 0x60)
                {
                    return false;
                }

                int coff = peOffset + 4;
                ushort numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(pe.Slice(coff + 2, 2));
                ushort optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(pe.Slice(coff + 16, 2));
                int optional = coff + 20;
                if (optional > pe.Length - 72)
                {
                    return false;
                }

                ushort dllCharacteristics = BinaryPrimitives.ReadUInt16LittleEndian(pe.Slice(optional + 70, 2));
                if (dllCharacteristics != 0 || numberOfSections != 2)
                {
                    return false;
                }

                int sectionTable = optional + optionalSize;
                if (sectionTable < 0 || sectionTable > pe.Length - numberOfSections * 40)
                {
                    return false;
                }

                for (int index = 0; index < numberOfSections; index++)
                {
                    int entry = sectionTable + index * 40;
                    uint characteristics = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(entry + 36, 4));
                    if ((characteristics & 0x80000000u) != 0)
                    {
                        return false;
                    }
                }

                return true;
            }

            cursor = Align(cursor + size, 4);
        }

        return false;
    }

    private static bool HasExpectedPe32ImageBase(ReadOnlySpan<byte> ffs)
    {
        if (ffs.Length < AmiSecureBootSpecification.FfsFileHeaderBytes + 4)
        {
            return false;
        }

        int cursor = AmiSecureBootSpecification.FfsFileHeaderBytes;
        while (cursor <= ffs.Length - 4)
        {
            int size = ffs[cursor] | ffs[cursor + 1] << 8 | ffs[cursor + 2] << 16;
            byte type = ffs[cursor + 3];
            if (size < 4 || cursor > ffs.Length - size)
            {
                return false;
            }

            if (type == UefiPiCode.SectionPe32)
            {
                ReadOnlySpan<byte> pe = ffs.Slice(cursor + 4, size - 4);
                if (pe.Length < 0x40 || pe[0] != (byte)'M' || pe[1] != (byte)'Z')
                {
                    return false;
                }

                int peOffset = BinaryPrimitives.ReadInt32LittleEndian(pe.Slice(0x3C, 4));
                if (peOffset < 0 || peOffset > pe.Length - 0x38)
                {
                    return false;
                }

                int optional = peOffset + 24;
                if (BinaryPrimitives.ReadUInt16LittleEndian(pe.Slice(optional, 2)) != 0x10B)
                {
                    return false;
                }

                uint imageBase = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(optional + 28, 4));
                return imageBase == 0xFFEB39B4u;
            }

            cursor = Align(cursor + size, 4);
        }

        return false;
    }

    private static bool HasDirectPe32Section(ReadOnlySpan<byte> ffs)
    {
        if (ffs.Length < AmiSecureBootSpecification.FfsFileHeaderBytes + 4)
        {
            return false;
        }

        int cursor = AmiSecureBootSpecification.FfsFileHeaderBytes;
        bool sawDepex = false;
        while (cursor <= ffs.Length - 4)
        {
            int size = ffs[cursor] | ffs[cursor + 1] << 8 | ffs[cursor + 2] << 16;
            byte type = ffs[cursor + 3];
            if (size < 4 || cursor > ffs.Length - size)
            {
                return false;
            }

            if (type == UefiPiCode.SectionPe32)
            {
                return sawDepex;
            }

            if (type == UefiPiCode.SectionGuidDefined || type == UefiPiCode.SectionCompression)
            {
                return false;
            }

            if (type == UefiPiCode.SectionPeiDepex)
            {
                sawDepex = true;
            }

            cursor = Align(cursor + size, 4);
        }
        return false;
    }

    private static bool TryReadApriori(ReadOnlySpan<byte> source, UefiFfsFileLocation file, out int payloadOffset, out Guid[] order)
    {
        payloadOffset = 0;
        order = [];
        int sectionOffset = file.Offset + file.HeaderSize;
        if (sectionOffset > source.Length - AmiSecureBootSpecification.SectionHeaderBytes)
        {
            return false;
        }
        int sectionSize = source[sectionOffset] | source[sectionOffset + 1] << 8 | source[sectionOffset + 2] << 16;
        if (source[sectionOffset + 3] != RawSectionType || sectionSize < AmiSecureBootSpecification.SectionHeaderBytes ||
            sectionOffset > file.Offset + file.Size - sectionSize)
        {
            return false;
        }
        payloadOffset = sectionOffset + AmiSecureBootSpecification.SectionHeaderBytes;
        int payloadBytes = sectionSize - AmiSecureBootSpecification.SectionHeaderBytes;
        if ((payloadBytes & 15) != 0)
        {
            return false;
        }
        order = new Guid[payloadBytes / 16];
        for (int index = 0; index < order.Length; index++)
        {
            order[index] = new Guid(source.Slice(payloadOffset + index * 16, 16));
        }
        return true;
    }

    private static bool TryReadFfs(ReadOnlySpan<byte> source, int offset, int limit, byte eraseByte, out FfsFileHeaderInfo header) =>
        UefiFfsFileParser.TryRead(source, offset, limit, eraseByte, out header);

    internal static byte[] EmbeddedObserver()
    {
        string resourceName = EmbeddedResourceNames.File(ResourceFolder, ResourceFile);
        using Stream stream = typeof(TpmPeiDiagnosticPackage).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    internal static byte[] AdaptPhysicalState(ReadOnlySpan<byte> template, byte eraseByte)
    {
        byte[] candidate = template.ToArray();
        byte logical = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        candidate[AmiSecureBootSpecification.FfsStateOffset] = eraseByte == byte.MaxValue
            ? unchecked((byte)~logical)
            : logical;
        if (!UefiFfsChecksum.TryRecalculate(candidate, AmiSecureBootSpecification.FfsFileHeaderBytes) ||
            !UefiFfsFileParser.TryRead(candidate, 0, candidate.Length, eraseByte, out FfsFileHeaderInfo header) ||
            header.Guid != ObserverFileGuid || header.Type != PeimFfsType || header.State != FfsFileState.DataValid)
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }
        return candidate;
    }

    internal static int Align(int value, int alignment) => checked((value + alignment - 1) & ~(alignment - 1));
}
