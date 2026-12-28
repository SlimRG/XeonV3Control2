using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharpCompress.Compressors.LZMA;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class ImageParserHardeningTests
{
    private const int FvHeaderBytes =
        UefiFirmwareSpecification.FirmwareVolumeBlockMapOffset +
        2 * UefiFirmwareSpecification.FirmwareVolumeBlockMapEntryBytes;
    private static readonly Guid DxeVolumeFile = new("9e21fd93-9c72-4c15-8c4b-e77f1db2d792");

    [TestMethod]
    public void FfsParserRejectsTruncatedAndOverflowingHeaders()
    {
        Guid guid = Guid.NewGuid();
        byte[] normal = BuildFfs(guid, type: 0x07, size: 0x30, inverted: false, logicalState: 0x07);
        Assert.IsTrue(UefiFfsFileParser.TryRead(normal, 0, normal.Length, 0, out FfsFileHeaderInfo header));
        Assert.AreEqual(normal.Length, header.Size);

        // Length one byte past the available range, plus invalid offset/limit/erase arguments.
        Assert.IsFalse(UefiFfsFileParser.TryRead(normal, 0, normal.Length - 1, 0, out _));
        Assert.IsFalse(UefiFfsFileParser.TryRead(normal, -1, normal.Length, 0, out _));
        Assert.IsFalse(UefiFfsFileParser.TryRead(normal, 0, normal.Length + 1, 0, out _));
        Assert.IsFalse(UefiFfsFileParser.TryRead(normal, 10, 5, 0, out _));
        Assert.IsFalse(UefiFfsFileParser.TryRead(normal, 0, normal.Length, 0x12, out _));

        byte[] large = BuildLargeFfs(guid, extendedSize: 0x40);
        Assert.IsTrue(UefiFfsFileParser.TryRead(large, 0, large.Length, 0, out FfsFileHeaderInfo largeHeader));
        Assert.AreEqual(large.Length, largeHeader.Size);

        // Truncated extended header, then one byte short of the declared extended size.
        Assert.IsFalse(UefiFfsFileParser.TryRead(large, 0, AmiSecureBootSpecification.FfsExtendedFileHeaderBytes - 1, 0, out _));
        Assert.IsFalse(UefiFfsFileParser.TryRead(large, 0, large.Length - 1, 0, out _));

        byte[] overflowing = BuildLargeFfs(guid, extendedSize: ulong.MaxValue);
        Assert.IsFalse(UefiFfsFileParser.TryRead(overflowing, 0, overflowing.Length, 0, out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void VolumeScannerRejectsErasedHeaderWithHiddenTrailingData(bool inverted)
    {
        byte[] empty = new byte[0x2000];
        WriteVolume(empty, 0, empty.Length, inverted);
        FirmwareVolume emptyVolume = new(0, empty.Length, UefiFirmwareSpecification.StandardFirmwareFileSystems[1], true);
        Assert.IsTrue(UefiFfsVolumeScanner.TryReadFiles(empty, emptyVolume, CancellationToken.None, out _, out var emptyFiles));
        Assert.IsEmpty(emptyFiles);

        byte[] file = BuildFfs(Guid.NewGuid(), type: 0x07, size: 0x30, inverted: inverted, logicalState: 0x07);
        byte[] volume = new byte[0x2000];
        WriteVolume(volume, 0, volume.Length, inverted, file);
        FirmwareVolume firmwareVolume = new(
            0,
            volume.Length,
            UefiFirmwareSpecification.StandardFirmwareFileSystems[1],
            true);
        Assert.IsTrue(UefiFfsVolumeScanner.TryReadFiles(volume, firmwareVolume, CancellationToken.None, out _, out var files));
        Assert.HasCount(1, files);

        // Non-erased bytes after what looks like an erased end-of-volume header must fail closed.
        volume[^1] = inverted ? (byte)0 : byte.MaxValue;
        Assert.IsFalse(UefiFfsVolumeScanner.TryReadFiles(volume, firmwareVolume, CancellationToken.None, out _, out _));
    }

    [TestMethod]
    [DataRow(false, (byte)0x01)]
    [DataRow(false, (byte)0x02)]
    [DataRow(false, (byte)0x20)]
    [DataRow(true, (byte)0x01)]
    [DataRow(true, (byte)0x02)]
    [DataRow(true, (byte)0x20)]
    public void VolumeScannerRejectsIncompleteFileStates(bool inverted, byte logicalState)
    {
        byte[] file = BuildFfs(Guid.NewGuid(), type: 0x07, size: 0x30, inverted: inverted, logicalState: logicalState);
        byte[] volume = new byte[0x2000];
        WriteVolume(volume, 0, volume.Length, inverted, file);
        FirmwareVolume firmwareVolume = new(
            0,
            volume.Length,
            UefiFirmwareSpecification.StandardFirmwareFileSystems[1],
            true);

        Assert.IsFalse(UefiFfsVolumeScanner.TryReadFiles(volume, firmwareVolume, CancellationToken.None, out _, out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void VolumeScannerAcceptsCompleteDeletedFileState(bool inverted)
    {
        byte[] file = BuildFfs(Guid.NewGuid(), type: 0x07, size: 0x30, inverted: inverted, logicalState: 0x17);
        byte[] volume = new byte[0x2000];
        WriteVolume(volume, 0, volume.Length, inverted, file);
        FirmwareVolume firmwareVolume = new(
            0,
            volume.Length,
            UefiFirmwareSpecification.StandardFirmwareFileSystems[1],
            true);

        Assert.IsTrue(UefiFfsVolumeScanner.TryReadFiles(volume, firmwareVolume, CancellationToken.None, out _, out var files));
        Assert.HasCount(1, files);
        Assert.AreEqual(FfsFileState.Deleted, files[0].State);
    }

    [TestMethod]
    public void UniqueFileLookupFailsClosedWhenAnotherVolumeIsIncomplete()
    {
        Guid targetGuid = Guid.NewGuid();
        byte[] target = BuildFfs(targetGuid, type: 0x07, size: 0x40, inverted: false, logicalState: 0x07);
        byte[] other = BuildFfs(Guid.NewGuid(), type: 0x07, size: 0x30, inverted: false, logicalState: 0x07);

        byte[] completeSource = new byte[0x2000];
        WriteVolume(completeSource, 0, 0x1000, false, target);
        WriteVolume(completeSource, 0x1000, 0x1000, false, other);
        BiosImage completeImage = SyntheticImage(completeSource, (0, 0x1000), (0x1000, 0x1000));
        Assert.IsTrue(AmiLzmaFfsEditor.TryLocateUniqueFile(
            completeSource, completeImage, targetGuid, CancellationToken.None, out AmiLzmaFfsEditor.LocatedFile located, out bool ambiguous));
        Assert.IsFalse(ambiguous);
        Assert.AreEqual(targetGuid, located.File.Guid);

        byte[] malformedWithTarget = new byte[0x2000];
        WriteVolume(malformedWithTarget, 0, 0x1000, false, target);
        WriteVolume(malformedWithTarget, 0x1000, 0x1000, false, target);
        malformedWithTarget[^1] = 0xFF;
        BiosImage malformedImage = SyntheticImage(malformedWithTarget, (0, 0x1000), (0x1000, 0x1000));
        Assert.IsFalse(AmiLzmaFfsEditor.TryLocateUniqueFile(
            malformedWithTarget, malformedImage, targetGuid, CancellationToken.None, out _, out ambiguous));
        Assert.IsTrue(ambiguous);

        byte[] malformedWithoutTarget = (byte[])completeSource.Clone();
        WriteVolume(malformedWithoutTarget, 0x1000, 0x1000, false, other);
        malformedWithoutTarget[^1] = 0xFF;
        Assert.IsFalse(AmiLzmaFfsEditor.TryLocateUniqueFile(
            malformedWithoutTarget, SyntheticImage(malformedWithoutTarget, (0, 0x1000), (0x1000, 0x1000)),
            targetGuid, CancellationToken.None, out _, out ambiguous));
        Assert.IsTrue(ambiguous);
    }

    [TestMethod]
    public void DescriptorBiosRegionBoundsFirmwareVolumeDiscovery()
    {
        byte[] exact = new byte[BiosImageLoader.MinBiosImageBytes];
        WriteDescriptor(exact, biosEndBlock: 64);
        // BIOS region blocks 1..64 = 0x1000..0x41000. This FV ends exactly at the boundary.
        WriteVolume(exact, 0x1000, 0x40000, inverted: true);
        // A second valid FV outside the BIOS region must not enter the analysis.
        WriteVolume(exact, 0x80000, 0x10000, inverted: true);

        BiosImage image = BiosImageLoader.Analyze(exact);

        Assert.AreEqual(ImageKind.IntelSpiImage, image.Kind);
        Assert.HasCount(1, image.Volumes);
        Assert.AreEqual(0x1000L, image.Volumes[0].Offset);
        Assert.AreEqual(0x40000L, image.Volumes[0].Length);
        Assert.IsEmpty(image.Issues);
        BiosImageLoader.EnsureValidBiosImage(image);

        byte[] crossing = new byte[BiosImageLoader.MinBiosImageBytes];
        WriteDescriptor(crossing, biosEndBlock: 64);
        WriteVolume(crossing, 0x1000, 0x20000, inverted: true);
        // Starts inside the BIOS region but declares a length past its boundary.
        WriteVolume(crossing, 0x38000, 0x20000, inverted: true);

        BiosImage crossingImage = BiosImageLoader.Analyze(crossing);

        Assert.HasCount(1, crossingImage.Volumes);
        Assert.AreEqual(0x1000L, crossingImage.Volumes[0].Offset);
        CollectionAssert.Contains(crossingImage.Issues.ToArray(), FirmwareValidationError.InvalidVolume);
        Assert.ThrowsExactly<InvalidDataException>(() => BiosImageLoader.EnsureValidBiosImage(crossingImage));
    }

    [TestMethod]
    public void GuidedSectionDecoderRejectsTrailingBytesBeyondAlignment()
    {
        byte[] expanded = new byte[512];
        for (int index = 0; index < expanded.Length; index++)
        {
            expanded[index] = (byte)(index * 7 + 3);
        }
        byte[] ffs = BuildGuidedFfs(Guid.NewGuid(), expanded, inverted: true);
        Assert.IsTrue(AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
            ffs, CancellationToken.None, out byte[] decoded, out _, out _, out _));
        CollectionAssert.AreEqual(expanded, decoded);

        int alignedLength = (ffs.Length + 3) & ~3;
        if (alignedLength > ffs.Length)
        {
            byte[] aligned = new byte[alignedLength];
            ffs.CopyTo(aligned, 0);
            Assert.IsTrue(AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
                aligned, CancellationToken.None, out decoded, out _, out _, out _),
                "Alignment padding after the last section must remain supported.");
            CollectionAssert.AreEqual(expanded, decoded);
        }

        for (int trailing = 1; trailing <= 3; trailing++)
        {
            byte[] malformed = new byte[alignedLength + trailing];
            ffs.CopyTo(malformed, 0);
            Assert.IsFalse(AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
                malformed, CancellationToken.None, out _, out _, out _, out _),
                $"Trailing {trailing} byte(s) must be rejected.");
        }
    }

    [TestMethod]
    public void SectionWalkerEnforcesCountLimitAndCancellation()
    {
        int limit = UefiDriverInspectionPolicy.MaximumSections;
        byte[] atLimit = BuildMinimalSections(limit);
        Assert.IsTrue(AmiLzmaFfsEditor.TryReadSections(atLimit, out IReadOnlyList<AmiLzmaFfsEditor.SectionInfo> sections));
        Assert.AreEqual(limit, sections.Count);

        byte[] overLimit = BuildMinimalSections(limit + 1);
        Assert.IsFalse(AmiLzmaFfsEditor.TryReadSections(overLimit, out IReadOnlyList<AmiLzmaFfsEditor.SectionInfo> none));
        Assert.IsEmpty(none);

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            AmiLzmaFfsEditor.TryReadSections(atLimit, out _, new CancellationToken(canceled: true)));
    }

    [TestMethod]
    public void NestedLzmaVolumeRequiresCompleteInnerFirmware()
    {
        byte[] inner = new byte[0x1000];
        WriteVolume(inner, 0, inner.Length, inverted: true);
        byte[] validStream = BuildFvSection(inner);
        byte[] validOuterFfs = BuildGuidedFfs(DxeVolumeFile, validStream, inverted: true, type: UefiPiCode.FfsFirmwareVolumeImage);
        byte[] source = new byte[0x4000];
        WriteVolume(source, 0, source.Length, inverted: true, validOuterFfs);
        BiosImage image = SyntheticImage(source, (0, source.Length));

        Assert.IsTrue(LzmaFirmwareVolume.TryOpen(source, image, CancellationToken.None, out LzmaFirmwareVolume? nested));
        Assert.IsNotNull(nested);
        Assert.AreEqual(4, nested.Volume.Offset);
        Assert.AreEqual(inner.Length, nested.Volume.Length);

        // The same outer container with an incomplete inner FV must fail closed.
        byte[] incompleteInner = (byte[])inner.Clone();
        incompleteInner[^1] = 0;
        byte[] badStream = BuildFvSection(incompleteInner);
        byte[] badOuterFfs = BuildGuidedFfs(DxeVolumeFile, badStream, inverted: true, type: UefiPiCode.FfsFirmwareVolumeImage);
        byte[] badSource = new byte[0x4000];
        WriteVolume(badSource, 0, badSource.Length, inverted: true, badOuterFfs);
        Assert.IsFalse(LzmaFirmwareVolume.TryOpen(
            badSource, SyntheticImage(badSource, (0, badSource.Length)), CancellationToken.None, out _));

        // Rewrite must reject a structurally corrupted replacement of the same length
        // and leave the destination buffer untouched.
        byte[] corrupted = nested.Expanded.ToArray();
        corrupted[nested.Volume.Offset + 72] = 0;
        byte[] output = new byte[source.Length];
        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() =>
            nested.Rewrite(source, output, corrupted, CancellationToken.None));
        Assert.AreEqual(TurboCheckDriverReason.OutputInvalid, error.Message);
        Assert.IsTrue(output.All(value => value == 0));

        // Same length but a changed inner FV header/checksum must also be rejected.
        byte[] badHeader = nested.Expanded.ToArray();
        badHeader[nested.Volume.Offset + UefiFirmwareSpecification.FirmwareVolumeChecksumOffset] ^= 0xFF;
        error = Assert.ThrowsExactly<InvalidDataException>(() =>
            nested.Rewrite(source, output, badHeader, CancellationToken.None));
        Assert.AreEqual(TurboCheckDriverReason.OutputInvalid, error.Message);
        Assert.IsTrue(output.All(value => value == 0));

        // Same length and valid inner FV bytes, but the enveloping FV section header was changed.
        byte[] badEnvelope = nested.Expanded.ToArray();
        badEnvelope[AmiSecureBootSpecification.SectionTypeOffset] = AmiSecureBootSpecification.RawSectionType;
        error = Assert.ThrowsExactly<InvalidDataException>(() =>
            nested.Rewrite(source, output, badEnvelope, CancellationToken.None));
        Assert.AreEqual(TurboCheckDriverReason.OutputInvalid, error.Message);
        Assert.IsTrue(output.All(value => value == 0));
    }

    [TestMethod]
    public void BoundedArchiveReadEnforcesDeclaredEntryLength()
    {
        byte[] data = new byte[32];
        for (int index = 0; index < data.Length; index++)
        {
            data[index] = (byte)(index + 1);
        }
        var context = new FirmwarePackageLoader.InspectionContext("test.zip", CancellationToken.None);

        byte[] exact = FirmwarePackageLoader.ReadBounded(
            new MemoryStream(data), data.Length, context, expectedLength: data.Length);
        CollectionAssert.AreEqual(data, exact);

        InvalidDataException shortRead = Assert.ThrowsExactly<InvalidDataException>(() =>
            FirmwarePackageLoader.ReadBounded(
                new MemoryStream(data, 0, data.Length - 1), data.Length, context, expectedLength: data.Length));
        Assert.AreEqual(OperationError.PackageUnreadable, shortRead.Message);

        InvalidDataException overlong = Assert.ThrowsExactly<InvalidDataException>(() =>
            FirmwarePackageLoader.ReadBounded(
                new MemoryStream([.. data, 1]), data.Length, context, expectedLength: data.Length));
        Assert.AreEqual(OperationError.PackageLimits, overlong.Message);

        byte[] unknownLength = FirmwarePackageLoader.ReadBounded(
            new MemoryStream(data, 0, data.Length - 12), data.Length, context);
        Assert.AreEqual(data.Length - 12, unknownLength.Length);
    }

    [TestMethod]
    public void FailedArchiveAttemptRollsBackCandidates()
    {
        byte[] corrupt = BuildZipWithCorruptedSecondEntry();
        var context = new FirmwarePackageLoader.InspectionContext("corrupt.zip", CancellationToken.None);

        bool opened = FirmwarePackageLoader.TryInspectContainer(
            new MemoryStream(corrupt, writable: false), "<TEST>", ".zip", 0, context);

        Assert.IsFalse(opened);
        Assert.IsEmpty(context.Candidates);
        Assert.IsTrue(context.EntryCount > 0, "Entries processed by failed attempts must stay in the work budget.");
    }

    private static byte[] BuildZipWithCorruptedSecondEntry()
    {
        byte[] good = FirmwareTests.Image();
        byte[] badPayload = new byte[4096];
        new Random(17).NextBytes(badPayload);
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry first = archive.CreateEntry("BIOS.bin", CompressionLevel.Optimal);
            using (Stream output = first.Open())
            {
                output.Write(good);
            }
            ZipArchiveEntry second = archive.CreateEntry("bad.bin", CompressionLevel.Optimal);
            using (Stream output = second.Open())
            {
                output.Write(badPayload);
            }
        }
        byte[] data = stream.ToArray();
        byte[] name = Encoding.ASCII.GetBytes("bad.bin");
        int nameIndex = data.AsSpan().IndexOf(name);
        Assert.IsTrue(nameIndex > 30);
        int local = nameIndex - 30;
        Assert.AreEqual(0x04034b50u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(local)));
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(local + 26));
        int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(local + 28));
        int dataStart = local + 30 + nameLength + extraLength;
        for (int index = 0; index < 4; index++)
        {
            data[dataStart + index] ^= 0xFF;
        }
        return data;
    }

    private static byte[] BuildFfs(Guid guid, byte type, int size, bool inverted, byte logicalState)
    {
        if (size < AmiSecureBootSpecification.FfsFileHeaderBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(size));
        }
        byte[] file = new byte[size];
        file.AsSpan().Fill(inverted ? byte.MaxValue : byte.MinValue);
        file.AsSpan(0, AmiSecureBootSpecification.FfsFileHeaderBytes).Clear();
        guid.TryWriteBytes(file);
        file[AmiSecureBootSpecification.FfsTypeOffset] = type;
        file[AmiSecureBootSpecification.FfsAttributesOffset] = 0;
        WriteU24(file, AmiSecureBootSpecification.FfsSizeOffset, size);
        file[AmiSecureBootSpecification.FfsStateOffset] = inverted
            ? unchecked((byte)~logicalState)
            : logicalState;
        file[AmiSecureBootSpecification.FfsFileChecksumOffset] = AmiSecureBootSpecification.FfsFixedFileChecksum;
        if (!UefiFfsChecksum.TryRecalculate(file, AmiSecureBootSpecification.FfsFileHeaderBytes))
        {
            throw new InvalidDataException("Synthetic FFS checksum recalculation failed.");
        }
        return file;
    }

    private static byte[] BuildLargeFfs(Guid guid, ulong extendedSize)
    {
        const int fileSize = 0x40;
        byte[] file = new byte[fileSize];
        guid.TryWriteBytes(file);
        file[AmiSecureBootSpecification.FfsTypeOffset] = 0x07;
        file[AmiSecureBootSpecification.FfsAttributesOffset] = AmiSecureBootSpecification.FfsLargeFileAttribute;
        file[AmiSecureBootSpecification.FfsSizeOffset] = 0;
        file[AmiSecureBootSpecification.FfsSizeOffset + 1] = 0;
        file[AmiSecureBootSpecification.FfsSizeOffset + 2] = 0;
        file[AmiSecureBootSpecification.FfsStateOffset] = 0x07;
        file[AmiSecureBootSpecification.FfsFileChecksumOffset] = AmiSecureBootSpecification.FfsFixedFileChecksum;
        BinaryPrimitives.WriteUInt64LittleEndian(
            file.AsSpan(AmiSecureBootSpecification.FfsExtendedSizeOffset),
            extendedSize);
        if (!UefiFfsChecksum.TryRecalculate(file, AmiSecureBootSpecification.FfsExtendedFileHeaderBytes))
        {
            throw new InvalidDataException("Synthetic large FFS checksum recalculation failed.");
        }
        return file;
    }

    private static byte[] BuildGuidedFfs(Guid guid, byte[] expanded, bool inverted, byte type = 0x07)
    {
        byte[] packed = EncodeLzma(expanded);
        int sectionSize = AmiSecureBootSpecification.GuidedSectionHeaderBytes + packed.Length;
        int fileSize = AmiSecureBootSpecification.FfsFileHeaderBytes + sectionSize;
        byte[] file = new byte[fileSize];
        file.AsSpan().Fill(inverted ? byte.MaxValue : byte.MinValue);
        file.AsSpan(0, AmiSecureBootSpecification.FfsFileHeaderBytes).Clear();
        guid.TryWriteBytes(file);
        file[AmiSecureBootSpecification.FfsTypeOffset] = type;
        file[AmiSecureBootSpecification.FfsAttributesOffset] = 0;
        WriteU24(file, AmiSecureBootSpecification.FfsSizeOffset, fileSize);
        file[AmiSecureBootSpecification.FfsStateOffset] = inverted
            ? unchecked((byte)~AmiSecureBootSpecification.FfsDataValidPrerequisiteMask)
            : AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        file[AmiSecureBootSpecification.FfsFileChecksumOffset] = AmiSecureBootSpecification.FfsFixedFileChecksum;

        Span<byte> section = file.AsSpan(AmiSecureBootSpecification.FfsFileHeaderBytes, sectionSize);
        section.Clear();
        WriteU24(section, 0, sectionSize);
        section[AmiSecureBootSpecification.SectionTypeOffset] = AmiSecureBootSpecification.GuidedSectionType;
        AmiSecureBootSpecification.LzmaGuidedSectionDefinition.ToByteArray().AsSpan().CopyTo(
            section[AmiSecureBootSpecification.GuidedSectionDefinitionOffset..]);
        BinaryPrimitives.WriteUInt16LittleEndian(
            section[AmiSecureBootSpecification.GuidedSectionDataOffsetOffset..],
            AmiSecureBootSpecification.GuidedSectionHeaderBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(
            section[(AmiSecureBootSpecification.GuidedSectionHeaderBytes - 2)..],
            UefiPiCode.GuidedProcessingRequired);
        packed.CopyTo(section[AmiSecureBootSpecification.GuidedSectionHeaderBytes..]);

        if (!UefiFfsChecksum.TryRecalculate(file, AmiSecureBootSpecification.FfsFileHeaderBytes))
        {
            throw new InvalidDataException("Synthetic guided FFS checksum recalculation failed.");
        }
        return file;
    }

    private static byte[] EncodeLzma(byte[] expanded)
    {
        using var compressed = new MemoryStream();
        byte[] properties;
        using (var encoder = LzmaStream.Create(
                   new LzmaEncoderProperties(false, 1 << 20, 32),
                   false,
                   compressed))
        {
            properties = encoder.Properties.ToArray();
            encoder.Write(expanded, 0, expanded.Length);
        }
        byte[] compressedBytes = compressed.ToArray();
        byte[] packed = new byte[AmiSecureBootSpecification.LzmaHeaderBytes + compressedBytes.Length];
        properties.CopyTo(packed, 0);
        BinaryPrimitives.WriteInt64LittleEndian(
            packed.AsSpan(AmiSecureBootSpecification.LzmaUncompressedSizeOffset),
            expanded.Length);
        compressedBytes.CopyTo(packed, AmiSecureBootSpecification.LzmaHeaderBytes);
        return packed;
    }

    private static byte[] BuildFvSection(byte[] innerFv)
    {
        int size = UefiPiCode.CommonSectionHeaderBytes + innerFv.Length;
        byte[] stream = new byte[size];
        WriteU24(stream, 0, size);
        stream[AmiSecureBootSpecification.SectionTypeOffset] = UefiPiCode.SectionFirmwareVolumeImage;
        innerFv.CopyTo(stream, UefiPiCode.CommonSectionHeaderBytes);
        return stream;
    }

    private static byte[] BuildMinimalSections(int count)
    {
        byte[] stream = new byte[count * UefiPiCode.CommonSectionHeaderBytes];
        for (int index = 0; index < count; index++)
        {
            Span<byte> section = stream.AsSpan(index * UefiPiCode.CommonSectionHeaderBytes, 4);
            WriteU24(section, 0, UefiPiCode.CommonSectionHeaderBytes);
            section[AmiSecureBootSpecification.SectionTypeOffset] = AmiSecureBootSpecification.RawSectionType;
        }
        return stream;
    }

    private static void WriteVolume(byte[] destination, int offset, int length, bool inverted, params byte[][] files)
    {
        Span<byte> volume = destination.AsSpan(offset, length);
        volume.Fill(inverted ? byte.MaxValue : byte.MinValue);
        volume[..FvHeaderBytes].Clear();
        UefiFirmwareSpecification.StandardFirmwareFileSystems[1].TryWriteBytes(
            volume[UefiFirmwareSpecification.FirmwareVolumeFileSystemOffset..]);
        BinaryPrimitives.WriteUInt64LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeLengthOffset..],
            checked((ulong)length));
        UefiFirmwareSpecification.FirmwareVolumeSignature.CopyTo(
            volume[UefiFirmwareSpecification.FirmwareVolumeSignatureOffset..]);
        BinaryPrimitives.WriteUInt16LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeHeaderLengthOffset..],
            FvHeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeAttributesOffset..],
            inverted ? UefiFirmwareSpecification.FirmwareVolumeErasePolarityMask : 0u);
        volume[UefiFirmwareSpecification.FirmwareVolumeReservedOffset] = 0;
        volume[UefiFirmwareSpecification.FirmwareVolumeRevisionOffset] = UefiFirmwareSpecification.FirmwareVolumeRevision2;
        BinaryPrimitives.WriteUInt32LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeBlockMapOffset..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(
            volume[(UefiFirmwareSpecification.FirmwareVolumeBlockMapOffset + sizeof(uint))..],
            checked((uint)length));

        int cursor = Align8(FvHeaderBytes);
        foreach (byte[] file in files)
        {
            if (cursor > length - file.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(files), "Synthetic FFS does not fit its volume.");
            }
            file.CopyTo(volume[cursor..]);
            cursor = Align8(checked(cursor + file.Length));
        }

        BinaryPrimitives.WriteUInt16LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeChecksumOffset..],
            0);
        uint sum = 0;
        for (int index = 0; index < FvHeaderBytes; index += sizeof(ushort))
        {
            sum += BinaryPrimitives.ReadUInt16LittleEndian(volume[index..]);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeChecksumOffset..],
            unchecked((ushort)-sum));
    }

    private static void WriteDescriptor(byte[] data, int biosEndBlock)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(IntelFlashDescriptorSpecification.SignatureOffset),
            IntelFlashDescriptorSpecification.Signature);
        uint regionTableBase = checked((uint)(
            IntelFlashDescriptorSpecification.MinimumRegionTableOffset /
            IntelFlashDescriptorSpecification.RegionTableAddressUnitBytes));
        uint flashMap0 =
            (regionTableBase << IntelFlashDescriptorSpecification.RegionBaseFieldShift) |
            (1u << IntelFlashDescriptorSpecification.RegionCountFieldShift);
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(IntelFlashDescriptorSpecification.FlashMap0Offset),
            flashMap0);
        WriteDescriptorRegion(data, 0, 0, 0);
        WriteDescriptorRegion(data, 1, 1, checked((uint)biosEndBlock));
    }

    private static void WriteDescriptorRegion(byte[] data, int index, uint startBlock, uint endBlock)
    {
        uint value =
            (startBlock & IntelFlashDescriptorSpecification.RegionAddressFieldMask) |
            ((endBlock & IntelFlashDescriptorSpecification.RegionAddressFieldMask) << 16);
        int offset = IntelFlashDescriptorSpecification.MinimumRegionTableOffset +
            index * IntelFlashDescriptorSpecification.RegionEntryBytes;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);
    }

    private static BiosImage SyntheticImage(byte[] source, params (long Offset, long Length)[] volumes) =>
        new(
            "synthetic-image.bin",
            source.Length,
            Convert.ToHexString(SHA256.HashData(source)),
            ImageKind.UefiImage,
            volumes.Select(volume => new FirmwareVolume(
                volume.Offset,
                volume.Length,
                UefiFirmwareSpecification.StandardFirmwareFileSystems[1],
                true)).ToArray(),
            [],
            [],
            []);

    private static int Align8(int value) => checked((value + 7) & ~7);

    private static void WriteU24(Span<byte> data, int offset, int value)
    {
        data[offset] = (byte)value;
        data[offset + 1] = (byte)(value >> 8);
        data[offset + 2] = (byte)(value >> 16);
    }
}
