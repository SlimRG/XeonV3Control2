using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class SpiTests
{
    [TestMethod]
    [DataRow(0x3F, true)]
    [DataRow(0x4F, true)]
    [DataRow(0x55, false)]
    public void SpiHostCpuModelRecognizesHaswellAndBroadwell(int model, bool supported)
    {
        Assert.AreEqual(supported, X99Platform.IsSupportedCpuModel(model));
    }

    [TestMethod]
    [DataRow(0x8D408086u, true)]
    [DataRow(0x8D448086u, true)]
    [DataRow(0x8D478086u, true)]
    [DataRow(0x8CC48086u, false)]
    [DataRow(0x8D401234u, false)]
    [DataRow(uint.MaxValue, false)]
    public void SpiHostLpcCheckRequiresExactWellsburgVendorAndDevice(uint id, bool supported)
    {
        Assert.AreEqual(supported, X99Platform.IsSupportedLpcDeviceId(id));
    }

    [TestMethod]
    [DataRow(0x8C508086u, true, false)] // The generic flasher still rejects B85.
    [DataRow(0x8D448086u, true, true)]
    [DataRow(0x8C501234u, false, false)]
    [DataRow(0x8C4C8086u, false, false)]
    public void SpiDumpAllowsExactB85WithoutExtendingTheGenericWriter(uint id, bool dump, bool write)
    {
        Assert.AreEqual(dump, X99Platform.IsSpiDumpLpcDeviceId(id));
        Assert.AreEqual(write, X99Platform.IsSupportedLpcDeviceId(id));
    }

    [TestMethod]
    [DataRow(0x8C508086u, "MACHINIST", "X99-RS9", true)]
    [DataRow(0x8C508086u, "Machinist ", " x99-rs9", true)]
    [DataRow(0x8C508086u, "MACHINIST", "X99-RS9 Plus", false)]
    [DataRow(0x8C508086u, "Other", "X99-RS9", false)]
    [DataRow(0x8C508086u, null, "X99-RS9", false)]
    [DataRow(0x8C508086u, "MACHINIST", null, false)]
    [DataRow(0x8C4F8086u, "MACHINIST", "X99-RS9", false)]
    [DataRow(0x8C501234u, "MACHINIST", "X99-RS9", false)]
    public void B85WriterRequiresExactBoardAndLpcIdentity(uint id, string? manufacturer, string? product, bool allowed)
    {
        Assert.AreEqual(allowed, X99Platform.IsMachinistRs9B85BiosFlash(id, manufacturer, product));
    }

    [TestMethod]
    [DataRow(0x04, 2, 0x07u, false, true)]
    [DataRow(0x04, 2, 0x8007u, false, false)]
    [DataRow(0x08, 4, 0x1000u, false, true)]
    [DataRow(0x08, 4, 0x1001u, false, false)]
    [DataRow(0x08, 4, 0x02000000u, false, false)]
    [DataRow(0x06, 2, X99Platform.Spi.ReadCycleCommand, true, true)]
    [DataRow(0x06, 2, X99Platform.Spi.ReadCycleCommand, false, false)]
    [DataRow(0x06, 2, X99Platform.Spi.ProgramCycleCommand, true, false)]
    [DataRow(0x06, 2, X99Platform.Spi.Erase4KCycleCommand, true, false)]
    [DataRow(0x10, 4, 0u, true, false)]
    [DataRow(0x50, 4, 0u, true, false)]
    [DataRow(0x74, 4, 0u, true, false)]
    public void SpiDumpCanOnlyWriteRegistersNeededForReadCycles(
        int offset, int width, uint value, bool hasPendingAddress, bool expected)
    {
        Assert.AreEqual(expected, X99Platform.Spi.AllowsReadCycleWrite(offset, width, value, hasPendingAddress));
    }

    [TestMethod]
    public void ReadsCompleteSpiWhenAllMappedRegionsAreReadable()
    {
        var fake = new Registers();
        var reader = new X99SpiReader(fake);

        FirmwareReadSnapshot snapshot = reader.ReadFirmware(null, CancellationToken.None);

        Assert.AreEqual(FirmwareReadScope.FullSpi, snapshot.Scope);
        Assert.HasCount(Registers.FlashLength, snapshot.Data);
        Assert.AreEqual(Registers.FlashLength / X99Platform.Spi.TransferBytes, fake.Cycles);
        Assert.IsFalse(reader.Capabilities.CanWrite);
        Assert.AreEqual(0u, fake.FirstAddress);
        Assert.AreEqual(
            Registers.FlashLength - (uint)X99Platform.Spi.TransferBytes,
            fake.Address);
        Assert.IsTrue(snapshot.Regions.All(region => region.Readable));
        CollectionAssert.AreEqual(fake.Flash, snapshot.Data);
    }

    [TestMethod]
    public void UsesOptimizedDataWindowTransportWhenAvailable()
    {
        var registers = new Registers();
        var optimized = new OptimizedRegisters(registers);

        FirmwareReadSnapshot snapshot = new X99SpiReader(optimized).ReadFirmware(null, CancellationToken.None);

        CollectionAssert.AreEqual(registers.Flash, snapshot.Data);
        Assert.AreEqual(registers.Cycles, optimized.DataWindowReads);
        Assert.AreEqual(0, optimized.IndividualDataRegisterReads);
    }

    [TestMethod]
    public void UnreadableManagementEngineProducesExplicitPartialSpiImage()
    {
        var fake = new Registers
        {
            Permissions = X99Platform.Spi.DescriptorRegionReadAccess |
                X99Platform.Spi.BiosRegionReadAccess |
                X99Platform.Spi.GigabitEthernetRegionReadAccess
        };

        FirmwareReadSnapshot snapshot = new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None);

        Assert.AreEqual(FirmwareReadScope.PartialSpi, snapshot.Scope);
        FirmwareRegionReadStatus me = snapshot.Regions.Single(region => region.Kind == FlashRegionKind.ME);
        Assert.IsFalse(me.Readable);
        Assert.IsTrue(snapshot.Data.AsSpan((int)me.Start, me.Length).ToArray().All(value => value == byte.MaxValue));
        Assert.IsTrue(snapshot.Regions.Single(region => region.Kind == FlashRegionKind.Descriptor).Readable);
        Assert.IsTrue(snapshot.Regions.Single(region => region.Kind == FlashRegionKind.BIOS).Readable);
    }

    [TestMethod]
    public void PersistentManagementEngineCycleErrorStillProducesVerifiedPartialSpiShape()
    {
        var fake = new Registers { CycleErrorAddress = Registers.MeStart };

        FirmwareReadSnapshot snapshot = new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None);

        Assert.AreEqual(FirmwareReadScope.PartialSpi, snapshot.Scope);
        FirmwareRegionReadStatus me = snapshot.Regions.Single(region => region.Kind == FlashRegionKind.ME);
        FirmwareRegionReadStatus bios = snapshot.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        Assert.IsFalse(me.Readable);
        Assert.IsTrue(bios.Readable);
        Assert.IsTrue(snapshot.Data.AsSpan((int)me.Start, me.Length).ToArray().All(value => value == byte.MaxValue));
        CollectionAssert.AreEqual(
            fake.Flash.AsSpan((int)bios.Start, bios.Length).ToArray(),
            snapshot.Data.AsSpan((int)bios.Start, bios.Length).ToArray());
    }

    [TestMethod]
    public void DescriptorReadPermissionMissingFallsBackToBiosRegion()
    {
        var fake = new Registers
        {
            Permissions = X99Platform.Spi.BiosRegionReadAccess
        };

        FirmwareReadSnapshot snapshot = new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None);

        Assert.AreEqual(FirmwareReadScope.BiosRegion, snapshot.Scope);
        Assert.HasCount(Registers.BiosLength, snapshot.Data);
        CollectionAssert.AreEqual(
            fake.Flash.AsSpan((int)Registers.BiosStart, Registers.BiosLength).ToArray(),
            snapshot.Data);
    }

    [TestMethod]
    public void BiosReadPermissionDeniedDoesNotStartACycle()
    {
        var fake = new Registers
        {
            Permissions = X99Platform.Spi.DescriptorRegionReadAccess
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None));

        Assert.AreEqual(OperationError.ReadProtected, error.Message);
        Assert.AreEqual(0, fake.Cycles);
    }

    [TestMethod]
    public void CanonicalUnusedDescriptorRegionIsAccepted()
    {
        var fake = new Registers();

        FirmwareReadSnapshot snapshot = new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None);

        Assert.IsFalse(snapshot.Regions.Any(region => region.Kind == FlashRegionKind.PDR));
        Assert.IsTrue(snapshot.Regions.Any(region => region.Kind == FlashRegionKind.BIOS));
    }

    [TestMethod]
    public void InvalidDescriptorStatusDoesNotStartACycle()
    {
        var fake = new Registers { Status = 0 };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None));

        Assert.AreEqual(OperationError.DescriptorUnavailable, error.Message);
        Assert.AreEqual(0, fake.Cycles);
    }

    [TestMethod]
    public void BusyControllerIsNeverOverwritten()
    {
        var fake = new Registers
        {
            Status = X99Platform.Spi.DescriptorValid | X99Platform.Spi.CycleInProgress
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None));

        Assert.AreEqual(OperationError.SpiBusy, error.Message);
        Assert.AreEqual(0, fake.Cycles);
    }

    [TestMethod]
    public void StaleCompletionStatusIsRejectedBeforeStartingNewCycle()
    {
        var fake = new Registers
        {
            Status = X99Platform.Spi.DescriptorValid | X99Platform.Spi.CycleDone,
            IgnoreCompletionStatusClear = true
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None));

        Assert.AreEqual(OperationError.SpiStatusClearFailed, error.Message);
        Assert.AreEqual(0, fake.Cycles);
    }

    [TestMethod]
    public void PersistentCycleErrorRetriesAndThenStops()
    {
        var fake = new Registers { CycleErrorAddress = Registers.BiosStart };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None));

        Assert.AreEqual(OperationError.SpiCycleError, error.Message);
        Assert.AreEqual(Registers.BiosStart, fake.Address);
        Assert.IsTrue(fake.Cycles >= 3);
    }

    [TestMethod]
    public void TransientCycleErrorIsRetriedForReadOnlyCycle()
    {
        var fake = new Registers { CycleErrorsRemaining = 1 };

        FirmwareReadSnapshot snapshot = new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None);

        Assert.AreEqual(FirmwareReadScope.FullSpi, snapshot.Scope);
        Assert.AreEqual(Registers.FlashLength / X99Platform.Spi.TransferBytes + 1, fake.Cycles);
        CollectionAssert.AreEqual(fake.Flash, snapshot.Data);
    }

    [TestMethod]
    public void PersistentNonBiosCycleErrorFallsBackToBiosRegion()
    {
        var fake = new Registers { CycleErrorAddress = Registers.DescriptorStart };

        FirmwareReadSnapshot snapshot = new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None);

        Assert.AreEqual(FirmwareReadScope.BiosRegion, snapshot.Scope);
        Assert.IsFalse(snapshot.Regions.Single(region => region.Kind == FlashRegionKind.Descriptor).Readable);
        Assert.IsTrue(snapshot.Regions.Single(region => region.Kind == FlashRegionKind.BIOS).Readable);
    }

    [TestMethod]
    public void DescriptorAccessErrorFallsBackWithoutPretendingItWasRead()
    {
        var fake = new Registers { AccessErrorAddress = Registers.DescriptorStart };

        FirmwareReadSnapshot snapshot = new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None);

        Assert.AreEqual(FirmwareReadScope.BiosRegion, snapshot.Scope);
        Assert.IsFalse(snapshot.Regions.Single(region => region.Kind == FlashRegionKind.Descriptor).Readable);
        Assert.IsTrue(snapshot.Regions.Single(region => region.Kind == FlashRegionKind.BIOS).Readable);
    }

    [TestMethod]
    public void CancelDoesNotStartACycle()
    {
        var fake = new Registers();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            new X99SpiReader(fake).ReadFirmware(null, cancellation.Token));
        Assert.AreEqual(0, fake.Cycles);
    }

    [TestMethod]
    public void DescriptorComponentDensityDefinesWholeFlashSize()
    {
        var fake = new Registers();
        var descriptor = new FirmwareRegionReadStatus(
            FlashRegionKind.Descriptor,
            Registers.DescriptorStart,
            checked((int)(Registers.DescriptorEndExclusive - Registers.DescriptorStart)),
            true);

        bool decoded = X99SpiReader.TryDecodeFlashSize(fake.Flash, descriptor, out uint flashSize);

        Assert.IsTrue(decoded);
        Assert.AreEqual((uint)Registers.FlashLength, flashSize);
    }

    [TestMethod]
    public void DisabledRegionIsRejectedByBiosDecoder()
    {
        uint disabled = EncodeRegionFields(X99Platform.Spi.RegionFieldMask, 0);
        Assert.Throws<InvalidDataException>(() => X99SpiReader.DecodeBiosRegion(disabled));
    }

    [TestMethod]
    public void ExtendedRegionAddressBitsWithinWellsburgHardwareLimitAreAccepted()
    {
        const uint extendedEndExclusive = 0x01180000;
        uint register = EncodeRegion(Registers.BiosStart, extendedEndExclusive);

        var region = X99SpiReader.DecodeBiosRegion(register);

        Assert.AreEqual(Registers.BiosStart, region.Start);
        Assert.AreEqual(checked((int)(extendedEndExclusive - Registers.BiosStart)), region.Length);
    }

    [TestMethod]
    public void ManagementEngineRegionUsesItsOwnDescriptorIndex()
    {
        uint register = EncodeRegion(WritableRegisters.EngineStart, WritableRegisters.EngineEndExclusive);

        var region = X99SpiReader.DecodeFlashRegion(FlashRegionKind.ME, register);

        Assert.AreEqual(WritableRegisters.EngineStart, region.Start);
        Assert.AreEqual(WritableRegisters.EngineLength, region.Length);
    }

    [TestMethod]
    public void RegionAboveHardwareSequencingAddressLimitIsRejected()
    {
        uint register = EncodeRegion(Registers.BiosStart, X99Platform.Spi.MaximumHardwareSequenceAddressExclusive + 0x1000);
        Assert.Throws<InvalidDataException>(() => X99SpiReader.DecodeBiosRegion(register));
    }

    [TestMethod]
    public void ReservedRegionBitsAreRejected()
    {
        uint register = EncodeRegion(Registers.BiosStart, Registers.BiosEndExclusive) |
            X99Platform.Spi.RegionLimitReservedBit;
        Assert.Throws<InvalidDataException>(() => X99SpiReader.DecodeBiosRegion(register));
    }

    [TestMethod]
    public void ReservedBaseRegionBitsAreRejected()
    {
        uint register = EncodeRegion(Registers.BiosStart, Registers.BiosEndExclusive) |
            X99Platform.Spi.RegionBaseReservedBit;
        Assert.Throws<InvalidDataException>(() => X99SpiReader.DecodeBiosRegion(register));
    }

    [TestMethod]
    public async Task OverlappingDescriptorRegionsRemainAnalyzableButNotWritable()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] full = await File.ReadAllBytesAsync(path);
        BiosImage original = BiosImageLoader.Analyze(full);
        FlashRegion originalBios = original.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);

        uint flmap0 = BinaryPrimitives.ReadUInt32LittleEndian(full.AsSpan(0x14));
        int frba = (int)((flmap0 >> 16) & 0xFF) * 16;
        int count = (int)(((flmap0 >> 24) & 0x7) + 1);
        int entry = -1;
        for (int n = 0; n < count; ++n)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(full.AsSpan(frba + n * 4));
            long start = (value & 0x7FFF) << 12;
            long end = (((value >> 16) & 0x7FFF) << 12) | 0xFFF;
            if (start == originalBios.Offset && end == originalBios.Offset + originalBios.Length - 1) entry = n;
        }
        Assert.IsTrue(entry >= 0);
        // GIGABYTE X99 images declare the BIOS region as the whole flash.
        BinaryPrimitives.WriteUInt32LittleEndian(full.AsSpan(frba + entry * 4), 0x0FFF0000);

        BiosImage overlapping = BiosImageLoader.Analyze(full);
        BiosImageLoader.EnsureValidBiosImage(overlapping);
        Assert.IsTrue(overlapping.HasRegionOverlap);
        Assert.ThrowsExactly<InvalidDataException>(() => X99SpiFlasher.EnsureBiosWriteIsIsolated(overlapping.Regions));
    }

    [TestMethod]
    public void BiosWriteGuardRejectsAnyOverlapWithAnotherRegion()
    {
        FlashRegion bios = new(FlashRegionKind.BIOS, 0x200000, 0xE00000, true);
        FlashRegion engine = new(FlashRegionKind.ME, 0x3000, 0x1FD000, true);
        FlashRegion descriptor = new(FlashRegionKind.Descriptor, 0, 0x1000, true);
        X99SpiFlasher.EnsureBiosWriteIsIsolated([bios, engine, descriptor]);

        Assert.ThrowsExactly<InvalidDataException>(() =>
            X99SpiFlasher.EnsureBiosWriteIsIsolated([new(FlashRegionKind.BIOS, 0, 0x1000000, true), engine]));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            X99SpiFlasher.EnsureBiosWriteIsIsolated([new(FlashRegionKind.BIOS, 0, 0x1000000, true), descriptor]));
    }

    [TestMethod]
    public async Task FlashCompatibilityIgnoresBoardAndBiosFamilyMetadataWhenBootStructureMatches()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] full = await File.ReadAllBytesAsync(path);
        BiosImage fullImage = BiosImageLoader.Analyze(full);
        FlashRegion biosRegion = fullImage.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        byte[] bios = full.AsSpan(checked((int)biosRegion.Offset), checked((int)biosRegion.Length)).ToArray();
        BiosImage targetImage = BiosImageLoader.Analyze(bios);

        FirmwareImageIdentity alternateIdentity = new(
            "American Megatrends, Inc.",
            "SOME_OTHER_CHINESE_X99_BIOS",
            null,
            "Another vendor",
            "Another compatible X99 board",
            "rev.X",
            null);
        BiosImage currentImage = targetImage with { FirmwareIdentity = alternateIdentity };

        bool compatible = X99SpiFlasher.FirmwareBootCompatibilityForFlash(
            bios, currentImage, bios, targetImage, CancellationToken.None, out string evidence);

        Assert.IsTrue(compatible, evidence);
        StringAssert.Contains(evidence, "boot-compatibility:");
        Assert.IsFalse(evidence.Contains("board", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task FlashCompatibilityAcceptsCx99De78ToX9F8PWhenBootStructureMatches()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] full = await File.ReadAllBytesAsync(path);
        BiosImage fullImage = BiosImageLoader.Analyze(full);
        FlashRegion biosRegion = fullImage.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        byte[] bios = full.AsSpan(checked((int)biosRegion.Offset), checked((int)biosRegion.Length)).ToArray();
        BiosImage targetImage = BiosImageLoader.Analyze(bios);
        BiosImage currentImage = targetImage with
        {
            FirmwareIdentity = new FirmwareImageIdentity(
                "American Megatrends, Inc.", "CX99DE78", null, null, null, null, null)
        };

        bool compatible = X99SpiFlasher.FirmwareBootCompatibilityForFlash(
            bios, currentImage, bios, targetImage, CancellationToken.None, out string evidence);

        Assert.IsTrue(compatible, evidence);
        StringAssert.Contains(evidence, "x99Target=1");
    }

    [TestMethod]
    public async Task FlashCompatibilityRejectsTargetWithErasedResetVector()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] full = await File.ReadAllBytesAsync(path);
        BiosImage fullImage = BiosImageLoader.Analyze(full);
        FlashRegion biosRegion = fullImage.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        byte[] current = full.AsSpan(checked((int)biosRegion.Offset), checked((int)biosRegion.Length)).ToArray();
        byte[] target = current.ToArray();
        target.AsSpan(target.Length - 16, 16).Fill(0xFF);
        BiosImage currentImage = BiosImageLoader.Analyze(current);
        BiosImage targetImage = BiosImageLoader.Analyze(target);

        bool compatible = X99SpiFlasher.FirmwareBootCompatibilityForFlash(
            current, currentImage, target, targetImage, CancellationToken.None, out string evidence);

        Assert.IsFalse(compatible);
        StringAssert.Contains(evidence, "target-boot-structure:reset-vector-invalid");
    }

    [TestMethod]
    public async Task FlashCompatibilityRejectsTargetWithoutX99PlatformEvidence()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] full = await File.ReadAllBytesAsync(path);
        BiosImage fullImage = BiosImageLoader.Analyze(full);
        FlashRegion biosRegion = fullImage.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        byte[] bios = full.AsSpan(checked((int)biosRegion.Offset), checked((int)biosRegion.Length)).ToArray();
        BiosImage currentImage = BiosImageLoader.Analyze(bios);
        BiosImage targetImage = currentImage with
        {
            Markers = [],
            TurboBoostUnlock = TurboBoostUnlockReport.Empty
        };

        bool compatible = X99SpiFlasher.FirmwareBootCompatibilityForFlash(
            bios, currentImage, bios, targetImage, CancellationToken.None, out string evidence);

        Assert.IsFalse(compatible);
        StringAssert.Contains(evidence, "target-platform-evidence:x99-or-haswell-ep-not-found");
    }

    [TestMethod]
    public async Task FlashTopologyComparisonIgnoresNestedFirmwareVolumeDiscoveryDifferences()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage image = BiosImageLoader.Analyze(source);
        FirmwareVolume outer = FindFirstTopLevelVolume(image.Volumes);
        Assert.IsTrue(outer.Length >= 0x1000);
        var nested = new FirmwareVolume(
            outer.Offset + 0x100,
            0x100,
            Guid.Parse("11111111-2222-3333-4444-555555555555"),
            true);
        BiosImage withNestedDiscovery = image with
        {
            Volumes = image.Volumes.Concat([nested]).ToArray()
        };

        bool compatible = X99SpiFlasher.TopLevelFirmwareVolumeTopologyCompatible(
            source, image, source, withNestedDiscovery, out _, out _);

        Assert.IsTrue(compatible,
            "Nested FV discovery differences inside an otherwise identical top-level FV must not block flashing.");
    }

    [TestMethod]
    public async Task FlashTopologyComparisonStillRejectsTopLevelFirmwareVolumeGeometryChange()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage image = BiosImageLoader.Analyze(source);
        FirmwareVolume first = FindFirstTopLevelVolume(image.Volumes);
        FirmwareVolume changed = first with { Length = first.Length - 0x100 };
        FirmwareVolume[] volumes = image.Volumes
            .Select(volume => volume == first ? changed : volume)
            .ToArray();
        BiosImage changedLayout = image with { Volumes = volumes };

        bool compatible = X99SpiFlasher.TopLevelFirmwareVolumeTopologyCompatible(
            source, image, source, changedLayout, out _, out _);

        Assert.IsFalse(compatible);
    }

    [TestMethod]
    public async Task FlashTopologyComparisonStillRejectsTopLevelFirmwareVolumeHeaderChange()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage image = BiosImageLoader.Analyze(source);
        FirmwareVolume first = FindFirstTopLevelVolume(image.Volumes);
        byte[] target = source.ToArray();
        int attributesOffset = checked((int)first.Offset) + UefiFirmwareSpecification.FirmwareVolumeAttributesOffset;
        target[attributesOffset] ^= 0x01;

        bool compatible = X99SpiFlasher.TopLevelFirmwareVolumeTopologyCompatible(
            source, image, target, image, out _, out _);

        Assert.IsFalse(compatible);
    }


    [TestMethod]
    public async Task FlashTopologyComparisonIgnoresDuplicateVolumeDiscoveryRecords()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage image = BiosImageLoader.Analyze(source);
        FirmwareVolume duplicate = image.Volumes[0];
        BiosImage withDuplicate = image with
        {
            Volumes = image.Volumes.Concat([duplicate]).ToArray()
        };

        bool compatible = X99SpiFlasher.TopLevelFirmwareVolumeTopologyCompatible(
            source, image, source, withDuplicate, out _, out _);

        Assert.IsTrue(compatible,
            "Duplicate discovery records for the same FV must not be treated as a different flash layout.");
    }

    [TestMethod]
    public async Task FlashTopologyComparisonAllowsStructurallyMatchingLiveOnlyBootFvInErasedTargetSlot()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] fullImage = await File.ReadAllBytesAsync(path);
        BiosImage full = BiosImageLoader.Analyze(fullImage);
        FlashRegion biosRegion = full.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        byte[] target = fullImage.AsSpan(checked((int)biosRegion.Offset), checked((int)biosRegion.Length)).ToArray();
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        FirmwareVolume[] targetTopLevel = FindTopLevelVolumes(targetImage.Volumes);
        Assert.AreEqual(3, targetTopLevel.Length);
        Assert.AreEqual(0L, targetTopLevel[0].Offset);
        Assert.AreEqual(0x40000L, targetTopLevel[0].Length);
        Assert.IsTrue(target.AsSpan(0x40000, 0x40000).ToArray().All(value => value == 0xFF));

        byte[] current = target.ToArray();
        current.AsSpan(0, 0x40000).CopyTo(current.AsSpan(0x40000, 0x40000));
        BiosImage currentImage = BiosImageLoader.Analyze(current);
        FirmwareVolume[] currentTopLevel = FindTopLevelVolumes(currentImage.Volumes);
        Assert.AreEqual(4, currentTopLevel.Length);
        Assert.AreEqual(0x40000L, currentTopLevel[1].Offset);

        bool compatible = X99SpiFlasher.TopLevelFirmwareVolumeTopologyCompatible(
            current, currentImage, target, targetImage, out string currentTopology, out string targetTopology);

        Assert.IsTrue(compatible,
            $"A structurally matching live-only boot FV in an erased catalog slot must be tolerated when later anchors match. " +
            $"Current={currentTopology}; target={targetTopology}");
    }

    [TestMethod]
    public async Task FlashTopologyComparisonAllowsContentDifferentLiveOnlyBootFvWhenStableHeaderMatches()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] fullImage = await File.ReadAllBytesAsync(path);
        BiosImage full = BiosImageLoader.Analyze(fullImage);
        FlashRegion biosRegion = full.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        byte[] target = fullImage.AsSpan(checked((int)biosRegion.Offset), checked((int)biosRegion.Length)).ToArray();
        BiosImage targetImage = BiosImageLoader.Analyze(target);

        byte[] current = target.ToArray();
        current.AsSpan(0, 0x40000).CopyTo(current.AsSpan(0x40000, 0x40000));
        current[0x40000 + 0x1000] ^= 0x01;
        BiosImage currentImage = BiosImageLoader.Analyze(current);

        bool compatible = X99SpiFlasher.TopLevelFirmwareVolumeTopologyCompatible(
            current, currentImage, target, targetImage, out _, out _);

        Assert.IsTrue(compatible,
            "A live-only boot FV may carry different payload bytes when geometry, filesystem, stable header, erased target slot and later anchors all match.");
    }

    [TestMethod]
    public async Task FlashTopologyComparisonRejectsLiveOnlyExtraFvWhenTargetSlotIsNotErased()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] fullImage = await File.ReadAllBytesAsync(path);
        BiosImage full = BiosImageLoader.Analyze(fullImage);
        FlashRegion biosRegion = full.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        byte[] target = fullImage.AsSpan(checked((int)biosRegion.Offset), checked((int)biosRegion.Length)).ToArray();
        target[0x88000] = 0x00; // any non-erased byte anywhere in the catalog gap must block the exception
        BiosImage targetImage = BiosImageLoader.Analyze(target);

        byte[] current = target.ToArray();
        current.AsSpan(0, 0x40000).CopyTo(current.AsSpan(0x40000, 0x40000));
        BiosImage currentImage = BiosImageLoader.Analyze(current);

        bool compatible = X99SpiFlasher.TopLevelFirmwareVolumeTopologyCompatible(
            current, currentImage, target, targetImage, out _, out _);

        Assert.IsFalse(compatible,
            "The live-only boot-FV exception must not activate unless the corresponding target slot is fully erased.");
    }

    [TestMethod]
    public async Task FlashTopologyComparisonAllowsSingleMissingLeadingBootFvWhenLaterAnchorsMatch()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] fullImage = await File.ReadAllBytesAsync(path);
        BiosImage analyzedFullImage = BiosImageLoader.Analyze(fullImage);
        FlashRegion biosRegion = analyzedFullImage.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        byte[] bios = fullImage.AsSpan(checked((int)biosRegion.Offset), checked((int)biosRegion.Length)).ToArray();
        BiosImage targetImage = BiosImageLoader.Analyze(bios);
        FirmwareVolume[] topLevel = FindTopLevelVolumes(targetImage.Volumes);
        Assert.AreEqual(3, topLevel.Length);
        Assert.AreEqual(0L, topLevel[0].Offset);

        long missingEnd = checked(topLevel[0].Offset + topLevel[0].Length);
        BiosImage currentImage = targetImage with
        {
            Volumes = targetImage.Volumes
                .Where(volume => volume.Offset < topLevel[0].Offset || volume.Offset >= missingEnd)
                .ToArray()
        };

        bool compatible = X99SpiFlasher.TopLevelFirmwareVolumeTopologyCompatible(
            bios, currentImage, bios, targetImage, out string currentTopology, out string targetTopology);

        Assert.IsTrue(compatible,
            $"A single undiscoverable leading boot FV must be tolerated when two later outer FVs match exactly. " +
            $"Current={currentTopology}; target={targetTopology}");
    }

    [TestMethod]
    public async Task FlashTopologyComparisonRejectsMissingMiddleTopLevelFv()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] fullImage = await File.ReadAllBytesAsync(path);
        BiosImage analyzedFullImage = BiosImageLoader.Analyze(fullImage);
        FlashRegion biosRegion = analyzedFullImage.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        byte[] bios = fullImage.AsSpan(checked((int)biosRegion.Offset), checked((int)biosRegion.Length)).ToArray();
        BiosImage targetImage = BiosImageLoader.Analyze(bios);
        FirmwareVolume[] topLevel = FindTopLevelVolumes(targetImage.Volumes);
        Assert.AreEqual(3, topLevel.Length);

        long missingEnd = checked(topLevel[1].Offset + topLevel[1].Length);
        BiosImage currentImage = targetImage with
        {
            Volumes = targetImage.Volumes
                .Where(volume => volume.Offset < topLevel[1].Offset || volume.Offset >= missingEnd)
                .ToArray()
        };

        bool compatible = X99SpiFlasher.TopLevelFirmwareVolumeTopologyCompatible(
            bios, currentImage, bios, targetImage, out _, out _);

        Assert.IsFalse(compatible, "A missing middle/top-level FV must remain a hard layout mismatch.");
    }

    [TestMethod]
    public async Task FlashTopologyComparisonRejectsMissingLeadingFvsWithOnlyOneSharedAnchor()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] fullImage = await File.ReadAllBytesAsync(path);
        BiosImage analyzedFullImage = BiosImageLoader.Analyze(fullImage);
        FlashRegion biosRegion = analyzedFullImage.Regions.Single(region => region.Kind == FlashRegionKind.BIOS);
        byte[] bios = fullImage.AsSpan(checked((int)biosRegion.Offset), checked((int)biosRegion.Length)).ToArray();
        BiosImage targetImage = BiosImageLoader.Analyze(bios);
        FirmwareVolume[] topLevel = FindTopLevelVolumes(targetImage.Volumes);
        Assert.AreEqual(3, topLevel.Length);

        long secondEnd = checked(topLevel[1].Offset + topLevel[1].Length);
        BiosImage currentImage = targetImage with
        {
            Volumes = targetImage.Volumes
                .Where(volume => volume.Offset >= secondEnd)
                .ToArray()
        };

        bool compatible = X99SpiFlasher.TopLevelFirmwareVolumeTopologyCompatible(
            bios, currentImage, bios, targetImage, out _, out _);

        Assert.IsFalse(compatible,
            "The leading-FV repair exception must not activate when fewer than two exact outer-FV anchors remain.");
    }

    private static FirmwareVolume[] FindTopLevelVolumes(IReadOnlyList<FirmwareVolume> volumes)
    {
        return volumes
            .GroupBy(volume => (volume.Offset, volume.Length, volume.FileSystem))
            .Select(group => group.First())
            .Where(candidate =>
            {
                long candidateEnd = checked(candidate.Offset + candidate.Length);
                return !volumes.Any(outer =>
                    outer != candidate &&
                    outer.Offset >= 0 && outer.Length > 0 &&
                    outer.Offset <= candidate.Offset &&
                    checked(outer.Offset + outer.Length) >= candidateEnd &&
                    (outer.Offset != candidate.Offset || outer.Length != candidate.Length));
            })
            .OrderBy(volume => volume.Offset)
            .ThenByDescending(volume => volume.Length)
            .ToArray();
    }

    private static FirmwareVolume FindFirstTopLevelVolume(IReadOnlyList<FirmwareVolume> volumes)
    {
        foreach (FirmwareVolume candidate in volumes.OrderBy(volume => volume.Offset))
        {
            long candidateEnd = checked(candidate.Offset + candidate.Length);
            bool nested = volumes.Any(outer =>
                outer != candidate &&
                outer.Offset >= 0 && outer.Length > 0 &&
                outer.Offset <= candidate.Offset &&
                checked(outer.Offset + outer.Length) >= candidateEnd &&
                (outer.Offset != candidate.Offset || outer.Length != candidate.Length));
            if (!nested)
            {
                return candidate;
            }
        }

        throw new AssertFailedException("No top-level firmware volume found in test image.");
    }


    [TestMethod]
    public async Task FlasherPreservesContentDifferentLiveOnlyBootFvInsteadOfErasingIt()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] target = await File.ReadAllBytesAsync(path);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        BiosImageLoader.EnsureValidBiosImage(targetImage);

        byte[] current = target.ToArray();
        int biosBase = checked((int)WritableRegisters.BiosStart);
        current.AsSpan(biosBase, 0x40000).CopyTo(current.AsSpan(biosBase + 0x40000, 0x40000));
        current[biosBase + 0x40000 + 0x1000] ^= 0x01;
        current[biosBase + 0x88000] = 0x5A; // opaque live byte inside the otherwise-erased catalog gap
        var registers = new WritableRegisters(current);

        FirmwareFlashResult result = new X99SpiFlasher(registers).FlashBios(target, targetImage);

        Assert.AreEqual(0, result.ChangedSectors,
            "The structurally matching live-only boot FV must be preserved rather than erased to match the catalog gap.");
        Assert.AreEqual(0, registers.EraseCycles);
        CollectionAssert.AreEqual(current, registers.Flash);
        Assert.AreNotEqual(registers.Flash[biosBase + 0x1000], registers.Flash[biosBase + 0x40000 + 0x1000],
            "The preservation path must not require live-only FV content to mirror the first boot FV.");
        Assert.AreEqual(0x5A, registers.Flash[biosBase + 0x88000],
            "Opaque live bytes in the erased catalog gap must be preserved with the live-only boot FV.");
    }

    [TestMethod]
    public async Task FlasherPreservesVendorLiveBootFvWhileWritingChangedSector()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] originalTarget = await File.ReadAllBytesAsync(path);
        BiosImage originalImage = BiosImageLoader.Analyze(originalTarget);
        BiosImageLoader.EnsureValidBiosImage(originalImage);
        byte[] current = originalTarget.ToArray();
        int biosBase = checked((int)WritableRegisters.BiosStart);
        current.AsSpan(biosBase, 0x40000).CopyTo(current.AsSpan(biosBase + 0x40000, 0x40000));
        current[biosBase + 0x40000 + 0x1000] ^= 0x01;
        current[biosBase + 0x88000] = 0x5A;
        byte[] target = originalTarget.ToArray();
        target[biosBase + 0x590000] = 0x7E;
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        BiosImageLoader.EnsureValidBiosImage(targetImage);
        var registers = new WritableRegisters(current);

        FirmwareFlashResult result = new X99SpiFlasher(registers).FlashBios(target, targetImage);

        Assert.IsTrue(result.ChangedSectors >= 1);
        Assert.AreEqual(0x7E, registers.Flash[biosBase + 0x590000]);
        CollectionAssert.AreEqual(
            current.AsSpan(biosBase + 0x40000, 0x50000).ToArray(),
            registers.Flash.AsSpan(biosBase + 0x40000, 0x50000).ToArray(),
            "The live-only vendor boot FV and opaque gap bytes must be preserved during a real flash.");
        Assert.AreEqual(0x5A, registers.Flash[biosBase + 0x88000]);
    }

    [TestMethod]
    public async Task FlasherWritesOnlyChangedBiosSectorsAndVerifiesFinalImage()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        Assert.IsTrue(plan.CanExecute);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        BiosImageLoader.EnsureValidBiosImage(targetImage);
        var registers = new WritableRegisters(source);

        FirmwareFlashResult result = new X99SpiFlasher(registers).FlashBios(target, targetImage);

        Assert.IsTrue(result.ChangedSectors > 0);
        CollectionAssert.AreEqual(target, registers.Flash);
        CollectionAssert.AreEqual(source.AsSpan(0, (int)WritableRegisters.BiosStart).ToArray(),
            registers.Flash.AsSpan(0, (int)WritableRegisters.BiosStart).ToArray());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public async Task FlasherEnforcesAbsoluteSectorAllowListBeforeAnyErase(int mode)
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var allowed = new HashSet<uint>();
        for (int offset = (int)WritableRegisters.BiosStart; offset < source.Length; offset += 4096)
        {
            if (!source.AsSpan(offset, 4096).SequenceEqual(target.AsSpan(offset, 4096)))
                allowed.Add((uint)offset);
        }
        Assert.IsTrue(allowed.Count > 1);
        if (mode == 0) allowed.Clear();
        if (mode == 1) allowed.Remove(allowed.Max());
        var registers = new WritableRegisters(source);
        if (mode == 2)
        {
            FirmwareFlashResult result = new X99SpiFlasher(registers).FlashBios(target, targetImage,
                allowedSectorAddresses: allowed);
            Assert.AreEqual(allowed.Count, result.ChangedSectors);
            CollectionAssert.AreEqual(target, registers.Flash);
        }
        else
        {
            Assert.Throws<IOException>(() => new X99SpiFlasher(registers).FlashBios(target, targetImage,
                allowedSectorAddresses: allowed));
            Assert.AreEqual(0, registers.EraseCycles);
            Assert.AreEqual((byte)0x08, registers.BiosControl);
            CollectionAssert.AreEqual(source, registers.Flash);
        }
    }

    [TestMethod]
    public async Task FlasherAllowsUnlockedProtectionConfigurationWhenItRemainsStable()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source)
        {
            Status = X99Platform.Spi.DescriptorValid | X99Platform.Spi.BlockEraseSize4K
        };

        FirmwareFlashResult result = new X99SpiFlasher(registers).FlashBios(target, targetImage);

        Assert.IsTrue(result.ChangedSectors > 0);
        Assert.IsTrue(registers.EraseCycles > 0);
        CollectionAssert.AreEqual(target, registers.Flash);
    }

    [TestMethod]
    public async Task ProtectionDriftAfterEraseCompletesCurrentSectorThenStops()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        registers.OnFirstErase = () => registers.Permissions ^= X99Platform.Spi.DescriptorRegionReadAccess;

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashProtectionStateChanged, error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        int firstChanged = Enumerable.Range((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength)
            .First(index => source[index] != target[index]);
        int sectorStart = firstChanged & ~0xFFF;
        CollectionAssert.AreEqual(target.AsSpan(sectorStart, 4096).ToArray(),
            registers.Flash.AsSpan(sectorStart, 4096).ToArray(),
            "The sector whose erase already started must be programmed and verified before protection drift is reported.");
    }

    [TestMethod]
    public async Task ProtectedRangeOverlapBlocksBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        int firstChanged = Enumerable.Range((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength)
            .First(index => source[index] != target[index]);
        uint protectedStart = checked((uint)(firstChanged & ~0xFFF));
        registers.ProtectedRanges[0] = EncodeProtectedRange(protectedStart, protectedStart + 4096u);

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.WriteProtected, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task Non4KBlockEraseIsRejectedBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source)
        {
            Status = X99Platform.Spi.DescriptorValid | X99Platform.Spi.FlashConfigurationLockDown |
                (2u << 3) // 8 KiB BERASE.
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashEraseSizeUnsupported, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    [DataRow("read")]
    [DataRow("write")]
    public async Task BiosFlasherRequiresBiosReadAndWritePermissionBeforeAnyErase(string failure)
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        registers.Permissions &= failure == "read"
            ? ~(1u << (int)FlashRegionKind.BIOS)
            : ~(1u << (8 + (int)FlashRegionKind.BIOS));

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.WriteProtected, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        Assert.AreEqual((byte)0x08, registers.BiosControl);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task BiosRegionMapDriftAfterFirstEraseCompletesSectorThenStops()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        registers.OnFirstErase = () =>
            registers.BiosRegionValue = EncodeRegion(
                WritableRegisters.BiosStart, WritableRegisters.BiosEndExclusive - 0x1000);

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashProtectionStateChanged, error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        int firstChanged = Enumerable.Range((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength)
            .First(index => source[index] != target[index]);
        int sectorStart = firstChanged & ~0xFFF;
        CollectionAssert.AreEqual(target.AsSpan(sectorStart, 4096).ToArray(),
            registers.Flash.AsSpan(sectorStart, 4096).ToArray());
    }

    [TestMethod]
    public async Task InitialOverlappingLiveRegionMapBlocksBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source)
        {
            BiosRegionValue = EncodeRegion(WritableRegisters.EngineStart, WritableRegisters.BiosEndExclusive)
        };

        InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(FirmwareValidationError.OverlappingRegions, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        Assert.AreEqual((byte)0x08, registers.BiosControl);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task EraseSizeDriftAfterFirstEraseStopsBeforeNextSector()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        registers.OnFirstErase = () =>
            registers.Status = (registers.Status & ~X99Platform.Spi.BlockEraseSizeMask) | (2u << 3);

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashEraseSizeUnsupported, error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        int firstChanged = Enumerable.Range((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength)
            .First(index => source[index] != target[index]);
        int sectorStart = firstChanged & ~0xFFF;
        CollectionAssert.AreEqual(target.AsSpan(sectorStart, 4096).ToArray(),
            registers.Flash.AsSpan(sectorStart, 4096).ToArray());
    }

    [TestMethod]
    public async Task BleDriftAfterEraseCompletesSectorThenStops()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        registers.OnFirstErase = () => registers.BiosControl ^= X99Platform.BiosLockEnable;

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashProtectionStateChanged, error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        int firstChanged = Enumerable.Range((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength)
            .First(index => source[index] != target[index]);
        int sectorStart = firstChanged & ~0xFFF;
        CollectionAssert.AreEqual(target.AsSpan(sectorStart, 4096).ToArray(),
            registers.Flash.AsSpan(sectorStart, 4096).ToArray());
    }

    [TestMethod]
    public async Task StaleCompletionStatusBlocksFlasherBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source)
        {
            IgnoreCompletionStatusClear = true,
            Status = X99Platform.Spi.DescriptorValid | X99Platform.Spi.FlashConfigurationLockDown |
                X99Platform.Spi.BlockEraseSize4K | X99Platform.Spi.CycleDone
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.SpiStatusClearFailed, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task BusyControllerBlocksFlasherBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        registers.Status |= X99Platform.Spi.CycleInProgress;

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.SpiBusy, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task EngineEraseSizeDriftAfterFirstEraseStopsBeforeNextSector()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] sourceEngine = source
            .AsSpan((int)WritableRegisters.EngineStart, WritableRegisters.EngineLength)
            .ToArray();
        byte[] targetEngine = sourceEngine.ToArray();
        targetEngine[0] ^= 0xFF;
        targetEngine[4096] ^= 0xFF;
        var registers = new WritableRegisters(source);
        registers.OnFirstErase = () =>
            registers.Status = (registers.Status & ~X99Platform.Spi.BlockEraseSizeMask) | (2u << 3);

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashEngineRegionUnverified(source, image, targetEngine));

        Assert.AreEqual(OperationError.FlashEraseSizeUnsupported, error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        CollectionAssert.AreEqual(targetEngine.AsSpan(0, 4096).ToArray(),
            registers.Flash.AsSpan((int)WritableRegisters.EngineStart, 4096).ToArray());
    }

    [TestMethod]
    [DataRow("frap")]
    [DataRow("pr")]
    [DataRow("freg")]
    public async Task BiosSectorWriteRevokedAfterEraseStopsBeforeProgram(string failure)
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        int firstChanged = Enumerable.Range((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength)
            .First(index => source[index] != target[index]);
        int sectorStart = firstChanged & ~0xFFF;
        var registers = new WritableRegisters(source);
        registers.OnFirstErase = () =>
        {
            if (failure == "frap")
            {
                registers.Permissions &= ~(1u << (8 + (int)FlashRegionKind.BIOS));
            }
            else if (failure == "pr")
            {
                registers.ProtectedRanges[0] = EncodeProtectedRange(
                    (uint)sectorStart, (uint)(sectorStart + 4096));
            }
            else
            {
                registers.BiosRegionValue = sectorStart < WritableRegisters.BiosStart + 0x100000
                    ? EncodeRegion(WritableRegisters.BiosStart + 0x100000, WritableRegisters.BiosEndExclusive)
                    : EncodeRegion(WritableRegisters.BiosStart, WritableRegisters.BiosStart + 0x80000);
            }
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashSectorWriteAccessLost, error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        Assert.IsTrue(registers.Flash.AsSpan(sectorStart, 4096).IndexOfAnyExcept(byte.MaxValue) < 0,
            "The erased sector must remain blank after write access is revoked.");
    }

    [TestMethod]
    public async Task BiosSectorWriteRevokedAfterFirstProgramStopsBeforeNextChunk()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        registers.OnFirstProgram = () =>
            registers.Permissions &= ~(1u << (8 + (int)FlashRegionKind.BIOS));

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashSectorWriteAccessLost, error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        Assert.AreEqual(1, registers.ProgramCycles);
    }

    [TestMethod]
    [DataRow("afterErase")]
    [DataRow("afterProgram")]
    public async Task EngineSectorWriteRevokedStopsProgramming(string failure)
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = TpmBiosRepairImageUpdater.Apply(source,
            TpmBiosRepairPlanner.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        if (failure == "afterErase")
        {
            registers.OnFirstErase = () =>
                registers.Permissions &= ~(1u << (8 + (int)FlashRegionKind.ME));
        }
        else
        {
            registers.OnFirstProgram = () =>
                registers.Permissions &= ~(1u << (8 + (int)FlashRegionKind.ME));
        }

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashEngine(target, targetImage));

        Assert.AreEqual(OperationError.FlashSectorWriteAccessLost, error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        Assert.AreEqual(failure == "afterErase" ? 0 : 1, registers.ProgramCycles);
    }

    [TestMethod]
    public async Task InitialBiosWriteEnableIsNotReenabledAfterExternalRevocation()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source)
        {
            BiosControl = (byte)(0x08 | X99Platform.BiosWriteEnable)
        };
        registers.OnFirstErase = () =>
            registers.BiosControl &= unchecked((byte)~X99Platform.BiosWriteEnable);

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashSectorWriteAccessLost, error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        Assert.AreEqual(0, registers.BiosControl & X99Platform.BiosWriteEnable,
            "BIOSWE was enabled before the operation and must not be re-enabled after revocation.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BiosWriteRestoreFailureIsReported(bool eraseFails)
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source)
        {
            RejectBiosWriteDisable = true,
            FailFirstEraseCycle = eraseFails
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashBiosWriteRestoreFailed, error.Message);
        Assert.IsTrue((registers.BiosControl & X99Platform.BiosWriteEnable) != 0);
        if (eraseFails)
        {
            Assert.IsTrue(error.Data["Flash operation failure"]?.ToString()?
                .Contains(OperationError.SpiCycleError, StringComparison.Ordinal) == true);
            CollectionAssert.AreEqual(source, registers.Flash);
        }
        else
        {
            CollectionAssert.AreEqual(target, registers.Flash);
        }
    }

    [TestMethod]
    public async Task BusyAfterEraseBlocksProgramBeforeDataWindowWrite()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source) { BusyAfterFirstEraseCompletion = true };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.SpiBusy, error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
    }

    [TestMethod]
    public async Task FlashAddressReadbackMismatchBlocksBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source) { FlashAddressReadbackOverride = 0xDEAD0000 };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.SpiCycleError, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task EraseSizeChangeBetweenPreflightAndEraseStartBlocksCycle()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        int firstChanged = Enumerable.Range((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength)
            .First(index => source[index] != target[index]);
        uint sectorAddress = (uint)(firstChanged & ~0xFFF);
        int seen = 0;
        var registers = new WritableRegisters(source);
        registers.OnFlashAddressWrite = address =>
        {
            if (address == sectorAddress && ++seen == 3)
            {
                registers.Status = (registers.Status & ~X99Platform.Spi.BlockEraseSizeMask) | (2u << 3);
            }
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashEraseSizeUnsupported, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public void ReaderRejectsDescriptorAndLiveRegionMapMismatch()
    {
        var fake = new Registers();
        BinaryPrimitives.WriteUInt32LittleEndian(
            fake.Flash.AsSpan(IntelFlashDescriptorSpecification.MinimumRegionTableOffset +
                IntelFlashDescriptorSpecification.RegionEntryBytes),
            EncodeRegion(Registers.BiosStart, Registers.BiosEndExclusive - 0x1000));

        InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
            new X99SpiReader(fake).ReadFirmware(null, CancellationToken.None));

        Assert.AreEqual(FirmwareValidationError.InvalidDescriptor, error.Message);
    }

    [TestMethod]
    public async Task VerifiedDumpRejectsFullSpiSnapshotWithUnreadableRegion()
    {
        string destination = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            byte[] data = FirmwareTests.Image();
            var snapshot = new FirmwareReadSnapshot(
                data,
                FirmwareReadScope.FullSpi,
                [
                    new FirmwareRegionReadStatus(FlashRegionKind.BIOS, 0, data.Length, true),
                    new FirmwareRegionReadStatus(FlashRegionKind.ME, 0, 0x1000, false)
                ]);
            var reader = new SnapshotReader(snapshot);

            InvalidDataException error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                VerifiedDump.CreateAsync(reader, destination));

            Assert.AreEqual(OperationError.DumpInvalid, error.Message);
            Assert.IsFalse(File.Exists(destination));
        }
        finally
        {
            if (File.Exists(destination))
            {
                File.Delete(destination);
            }
        }
    }

    [TestMethod]
    public async Task FullSpiTargetWithDifferentBiosRegionOffsetIsRejected()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = LegacyTpmPackageBuilder.Apply(source,
            LegacyTpmPackageBuilder.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        BiosImage shiftedImage = targetImage with
        {
            Regions = targetImage.Regions
                .Select(region => region.Kind == FlashRegionKind.BIOS
                    ? region with { Offset = 0x400000 }
                    : region)
                .ToArray()
        };
        var registers = new WritableRegisters(source);

        InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, shiftedImage));

        Assert.AreEqual(OperationError.FlashLayoutMismatch, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task RawBiosRegionTargetIsAcceptedWithoutDescriptorRegions()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        byte[] rawBios = source
            .AsSpan((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength)
            .ToArray();
        BiosImage rawImage = BiosImageLoader.Analyze(rawBios);
        BiosImageLoader.EnsureValidBiosImage(rawImage);
        Assert.HasCount(0, rawImage.Regions);
        var registers = new WritableRegisters(source);

        FirmwareFlashResult result = new X99SpiFlasher(registers).FlashBios(rawBios, rawImage);

        Assert.AreEqual(0, result.ChangedSectors);
        Assert.AreEqual(0, registers.EraseCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task CancellationAfterEraseFinishesCurrentSectorBeforeStopping()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        BiosImageLoader.EnsureValidBiosImage(targetImage);
        var registers = new WritableRegisters(source);
        using var cancellation = new CancellationTokenSource();
        registers.OnFirstErase = cancellation.Cancel;

        Assert.Throws<OperationCanceledException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage, cancellationToken: cancellation.Token));

        int firstChanged = Enumerable.Range((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength)
            .First(index => source[index] != target[index]);
        int sectorStart = firstChanged & ~0xFFF;
        CollectionAssert.AreEqual(target.AsSpan(sectorStart, 4096).ToArray(),
            registers.Flash.AsSpan(sectorStart, 4096).ToArray(),
            "The sector whose erase already started must be fully programmed and verified before cancellation is observed.");
    }

    [TestMethod]
    public async Task FlasherTemporarilyEnablesAndRestoresBiosWriteEnable()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source) { BiosControl = 0x08 };

        _ = new X99SpiFlasher(registers).FlashBios(target, targetImage);

        Assert.AreEqual((byte)0x08, registers.BiosControl, "Original BIOSWE=0 state must be restored.");
        CollectionAssert.AreEqual(target, registers.Flash);
    }

    [TestMethod]
    public async Task BiosWriteEnableIsRestoredWhenEraseCycleFails()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source)
        {
            BiosControl = 0x08,
            FailFirstEraseCycle = true
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.SpiCycleError, error.Message);
        Assert.AreEqual((byte)0x08, registers.BiosControl, "BIOSWE must be restored after an erase failure.");
    }

    [TestMethod]
    public async Task SmmBwpBlocksBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source)
        {
            BiosControl = (byte)(0x08 | X99Platform.SmmBiosWriteProtection)
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashSmmWriteProtectionEnabled, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BiosPreflightChecksSmmProtectionWithoutProgramming(bool smmProtected)
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        byte initialControl = smmProtected ? (byte)(0x08 | X99Platform.SmmBiosWriteProtection) : (byte)0x08;
        var registers = new WritableRegisters(source) { BiosControl = initialControl };
        var flasher = new X99SpiFlasher(registers);

        if (smmProtected)
        {
            IOException error = Assert.Throws<IOException>(() => flasher.CheckBiosFlash(target, targetImage));
            Assert.AreEqual(OperationError.FlashSmmWriteProtectionEnabled, error.Message);
        }
        else
        {
            flasher.CheckBiosFlash(target, targetImage);
        }

        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        Assert.AreEqual(initialControl, registers.BiosControl);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SmmBwpAfterEraseStopsProgrammingAndReportsInterruption(bool appearsWhenBiosWeIsReenabled)
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source) { BiosControl = X99Platform.BiosLockEnable };
        registers.OnFirstErase = () =>
        {
            if (appearsWhenBiosWeIsReenabled)
            {
                registers.BiosControl = (byte)(registers.BiosControl & ~X99Platform.BiosWriteEnable);
                registers.OnBiosWriteEnabled = () => registers.BiosControl |= X99Platform.SmmBiosWriteProtection;
            }
            else
            {
                registers.BiosControl |= X99Platform.SmmBiosWriteProtection;
            }
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(
            appearsWhenBiosWeIsReenabled
                ? OperationError.FlashSectorWriteAccessLost
                : OperationError.FlashSmmWriteProtectionAfterErase,
            error.Message);
        Assert.AreEqual(1, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        Assert.AreEqual(
            appearsWhenBiosWeIsReenabled
                ? (byte)X99Platform.BiosLockEnable
                : (byte)(X99Platform.BiosLockEnable | X99Platform.SmmBiosWriteProtection),
            registers.BiosControl);
    }

    [TestMethod]
    public async Task BiosWriteEnableRejectedBlocksBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmDebugDriverPlan plan = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        byte[] target = LegacyTpmPackageBuilder.Apply(source, plan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source)
        {
            BiosControl = 0x08,
            RejectBiosWriteEnable = true
        };

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashBios(target, targetImage));

        Assert.AreEqual(OperationError.FlashBiosWriteEnableUnavailable, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }


    [TestMethod]
    public async Task LiveEngineReaderReportsDescriptorDefinedSourceWithoutWriting()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        var registers = new WritableRegisters(source) { BiosControl = 0x08 };

        LiveIntelEngineFirmwareReport live = new X99SpiFlasher(registers).ReadLiveEngineFirmware();

        Assert.AreEqual(WritableRegisters.EngineStart, live.RegionStart);
        Assert.AreEqual(WritableRegisters.EngineLength, live.RegionLength);
        Assert.AreEqual(sourceImage.IntelEngineFirmware.RegionSha256, live.Firmware.RegionSha256);
        Assert.AreEqual("3.1.3.72", live.Firmware.Version);
        Assert.IsTrue(live.IsKnownRepairSource);
        Assert.IsFalse(live.MatchesRepairDonor);
        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual((byte)0x08, registers.BiosControl);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task LiveEngineReaderRequiresMeReadPermissionBeforeDataCycles()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        var registers = new WritableRegisters(source);
        registers.Permissions &= ~(1u << (int)FlashRegionKind.ME);

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).ReadLiveEngineFirmware());

        Assert.AreEqual(OperationError.ReadProtected, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task EngineFlasherWritesOnlyDescriptorDefinedEngineRegionWithoutBiosWe()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmBiosRepairPlan repairPlan = TpmBiosRepairPlanner.Plan(source, sourceImage);
        Assert.AreEqual(TpmBiosRepairDisposition.Ready, repairPlan.Disposition);
        byte[] target = TpmBiosRepairImageUpdater.Apply(source, repairPlan);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        BiosImageLoader.EnsureValidBiosImage(targetImage);
        var registers = new WritableRegisters(source) { BiosControl = 0x08 };

        FirmwareRegionFlashResult result = new X99SpiFlasher(registers).FlashEngine(target, targetImage);

        Assert.AreEqual(FlashRegionKind.ME, result.Region);
        Assert.IsTrue(result.ChangedSectors > 0);
        Assert.AreEqual((byte)0x08, registers.BiosControl, "Engine flashing must not toggle BIOSWE.");
        CollectionAssert.AreEqual(target, registers.Flash);
        CollectionAssert.AreEqual(
            source.AsSpan((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength).ToArray(),
            registers.Flash.AsSpan((int)WritableRegisters.BiosStart, WritableRegisters.BiosLength).ToArray());
    }

    [TestMethod]
    public async Task EngineFlasherRequiresMeReadAndWritePermissionBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = TpmBiosRepairImageUpdater.Apply(source, TpmBiosRepairPlanner.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        registers.Permissions &= ~(1u << (8 + (int)FlashRegionKind.ME));

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashEngine(target, targetImage));

        Assert.AreEqual(OperationError.WriteProtected, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task EngineFlasherRejectsUnknownLiveEngineBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = TpmBiosRepairImageUpdater.Apply(source, TpmBiosRepairPlanner.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        registers.Flash[(int)WritableRegisters.EngineStart + 0x2000] ^= 0x01;

        InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
            new X99SpiFlasher(registers).FlashEngine(target, targetImage));

        Assert.AreEqual(TpmBiosRepairReason.EngineVersionUnsupported, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
    }

    [TestMethod]
    public async Task EngineFlasherRejectsProtectedRangeOverlapBeforeAnyErase()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] target = TpmBiosRepairImageUpdater.Apply(source, TpmBiosRepairPlanner.Plan(source, sourceImage));
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var registers = new WritableRegisters(source);
        registers.ProtectedRanges[0] = EncodeProtectedRange(
            WritableRegisters.EngineStart, WritableRegisters.EngineStart + 4096u);

        IOException error = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(registers).FlashEngine(target, targetImage));

        Assert.AreEqual(OperationError.WriteProtected, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        CollectionAssert.AreEqual(source, registers.Flash);
    }

    [TestMethod]
    public async Task CleanedEngineFlasherWritesOnlyVerifiedMeRegion()
    {
        byte[] source = await CreateSignedMeImageAsync();
        BiosImage image = BiosImageLoader.Analyze(source);
        IntelEngineWritePlan plan = IntelEngineWritePlanner.PlanCleaned(
            source.AsSpan((int)WritableRegisters.EngineStart, WritableRegisters.EngineLength));
        Assert.IsTrue(plan.CanWrite, string.Join(Environment.NewLine, plan.Issues));
        var registers = new WritableRegisters(source) { BiosControl = 0x08 };

        FirmwareRegionFlashResult result = new X99SpiFlasher(registers).FlashEngineRegion(source, image, plan.Target);

        Assert.AreEqual(FlashRegionKind.ME, result.Region);
        Assert.IsTrue(result.ChangedSectors > 0);
        Assert.AreEqual((byte)0x08, registers.BiosControl);
        byte[] expected = source.ToArray();
        plan.Target.CopyTo(expected, (int)WritableRegisters.EngineStart);
        CollectionAssert.AreEqual(expected, registers.Flash);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CombinedEngineAndBiosFlashUsesLiveSourceForEngineVerification(bool revokeBiosWriteAfterEngine)
    {
        byte[] source = await CreateSignedMeImageAsync();
        BiosImage sourceImage = BiosImageLoader.Analyze(source);
        BiosImageLoader.EnsureValidBiosImage(sourceImage);
        IntelEngineWritePlan plan = IntelEngineWritePlanner.PlanCleaned(
            source.AsSpan((int)WritableRegisters.EngineStart, WritableRegisters.EngineLength));
        Assert.IsTrue(plan.CanWrite, string.Join(Environment.NewLine, plan.Issues));
        byte[] target = source.ToArray();
        plan.Target.CopyTo(target, (int)WritableRegisters.EngineStart);
        int biosOffset = (int)WritableRegisters.BiosStart + 0x590000;
        target[biosOffset] ^= 0x7E;
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        BiosImageLoader.EnsureValidBiosImage(targetImage);

        var wrongRegisters = new WritableRegisters(source);
        IOException wrongSource = Assert.Throws<IOException>(() =>
            new X99SpiFlasher(wrongRegisters).FlashEngineRegion(target, targetImage, plan.Target));
        Assert.AreEqual(OperationError.EngineSourceChanged, wrongSource.Message);
        Assert.AreEqual(0, wrongRegisters.EraseCycles);
        CollectionAssert.AreEqual(source, wrongRegisters.Flash);

        var registers = new WritableRegisters(source) { BiosControl = 0x08 };
        var flasher = new X99SpiFlasher(registers);
        flasher.CheckBiosFlash(target, targetImage);
        FirmwareRegionFlashResult engine = flasher.FlashEngineRegion(source, sourceImage, plan.Target);

        Assert.IsTrue(engine.ChangedSectors > 0);
        byte[] expected = source.ToArray();
        plan.Target.CopyTo(expected, (int)WritableRegisters.EngineStart);
        if (revokeBiosWriteAfterEngine)
        {
            registers.Permissions &= ~(1u << (8 + (int)FlashRegionKind.BIOS));
            Assert.Throws<IOException>(() => flasher.FlashBios(target, targetImage));
        }
        else
        {
            FirmwareFlashResult bios = flasher.FlashBios(target, targetImage);
            Assert.IsTrue(bios.ChangedSectors > 0);
            expected[biosOffset] ^= 0x7E;
        }
        CollectionAssert.AreEqual(expected, registers.Flash);
    }

    [TestMethod]
    [DataRow("signature")]
    [DataRow("length")]
    [DataRow("read")]
    [DataRow("write")]
    [DataRow("protected")]
    [DataRow("stale")]
    public async Task CleanedEngineFlasherRefusesUnsafeInputsBeforeErase(string failure)
    {
        byte[] source = await CreateSignedMeImageAsync();
        BiosImage image = BiosImageLoader.Analyze(source);
        IntelEngineWritePlan plan = IntelEngineWritePlanner.PlanCleaned(
            source.AsSpan((int)WritableRegisters.EngineStart, WritableRegisters.EngineLength));
        Assert.IsTrue(plan.CanWrite, string.Join(Environment.NewLine, plan.Issues));
        byte[] target = plan.Target;
        var registers = new WritableRegisters(source);
        switch (failure)
        {
            case "signature":
                IntelEnginePartition ftpr = IntelEngineRegionVerifier.Verify(target).Report.Partitions.Single(p => p.Name == "FTPR");
                target[(int)ftpr.Offset + 0x184] ^= 1;
                Assert.IsFalse(IntelEngineRegionVerifier.Verify(target).Valid);
                break;
            case "length":
                Array.Resize(ref target, target.Length - 4096);
                break;
            case "read":
                registers.Permissions &= ~(1u << (int)FlashRegionKind.ME);
                break;
            case "write":
                registers.Permissions &= ~(1u << (8 + (int)FlashRegionKind.ME));
                break;
            case "protected":
                registers.ProtectedRanges[0] = EncodeProtectedRange(WritableRegisters.EngineStart, WritableRegisters.EngineEndExclusive);
                break;
            case "stale":
                registers.Flash[(int)WritableRegisters.EngineStart] ^= 1;
                break;
        }
        byte[] before = registers.Flash.ToArray();
        string expected = failure switch
        {
            "signature" => OperationError.IntelMeRegionInvalid,
            "length" => OperationError.FlashLayoutMismatch,
            "stale" => OperationError.EngineSourceChanged,
            _ => OperationError.WriteProtected
        };
        Exception error = failure is "signature" or "length"
            ? Assert.Throws<InvalidDataException>(() => new X99SpiFlasher(registers).FlashEngineRegion(source, image, target))
            : Assert.Throws<IOException>(() => new X99SpiFlasher(registers).FlashEngineRegion(source, image, target));
        Assert.AreEqual(expected, error.Message);
        Assert.AreEqual(0, registers.EraseCycles);
        Assert.AreEqual(0, registers.ProgramCycles);
        CollectionAssert.AreEqual(before, registers.Flash);
    }

    private static async Task<byte[]> CreateSignedMeImageAsync()
    {
        byte[] source = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        byte[] engine = FirmwareTests.SyntheticIntelEngine(0x10, 2);
        FirmwareTests.AddSyntheticMe9Modules(engine);
        // Use a test RSA key and an uncompressed BUP module. The cleaner may erase UPDATE and MFS,
        // while the signed FTPR manifest and BUP remain intact.
        Span<byte> ftpr = engine.AsSpan(0x100, 0x800);
        ftpr.Slice(0x294, 16).Clear();
        "BUP"u8.CopyTo(ftpr[0x294..]);
        BinaryPrimitives.WriteUInt32LittleEndian(ftpr[0x2E0..], 0);
        using RSA rsa = RSA.Create(2048);
        RSAParameters key = rsa.ExportParameters(false);
        key.Modulus!.Reverse().ToArray().CopyTo(ftpr[0x80..]);
        BinaryPrimitives.WriteUInt32LittleEndian(ftpr[0x180..], 65537);
        byte[] signed = [.. ftpr[..0x80], .. ftpr[0x284..0x350]];
        byte[] signature = rsa.SignData(signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        signature.Reverse().ToArray().CopyTo(ftpr[0x184..]);
        source.AsSpan((int)WritableRegisters.EngineStart, WritableRegisters.EngineLength).Fill(0xFF);
        engine.CopyTo(source, (int)WritableRegisters.EngineStart);
        return source;
    }

    private static uint EncodeRegion(uint start, uint endExclusive)
    {
        uint startField = start >> X99Platform.Spi.RegionAddressShift;
        uint endField = (endExclusive - 1) >> X99Platform.Spi.RegionAddressShift;
        return EncodeRegionFields(startField, endField);
    }

    private static uint EncodeProtectedRange(uint start, uint endExclusive)
    {
        uint startField = start >> X99Platform.Spi.RegionAddressShift;
        uint endField = (endExclusive - 1) >> X99Platform.Spi.RegionAddressShift;
        Assert.IsTrue(startField <= X99Platform.Spi.ProtectedRangeFieldMask);
        Assert.IsTrue(endField <= X99Platform.Spi.ProtectedRangeFieldMask);
        return X99Platform.Spi.ProtectedRangeWriteProtection | startField | (endField << 16);
    }

    private static uint EncodeRegionFields(uint startField, uint endField) =>
        (startField & X99Platform.Spi.RegionFieldMask) |
        ((endField & X99Platform.Spi.RegionFieldMask) << 16);


    private sealed class WritableRegisters : IX99SpiFlashAccess, ISpiDataWindowReader
    {
        internal const uint EngineStart = 0x00001000;
        internal const int EngineLength = 0x007FF000;
        internal const uint EngineEndExclusive = EngineStart + EngineLength;
        internal const uint BiosStart = 0x00800000;
        internal const int BiosLength = 0x00800000;
        internal const uint BiosEndExclusive = BiosStart + BiosLength;
        private readonly byte[] dataWindow = new byte[X99Platform.Spi.TransferBytes];
        private uint address;
        private uint status = X99Platform.Spi.DescriptorValid | X99Platform.Spi.FlashConfigurationLockDown |
            X99Platform.Spi.BlockEraseSize4K;
        private bool firstErase = true;
        private bool firstProgram = true;
        private bool busyAfterEraseArmed;

        internal WritableRegisters(byte[] source)
        {
            Flash = source.ToArray();
            Assert.AreEqual((int)BiosEndExclusive, Flash.Length);
        }

        internal byte[] Flash { get; }
        internal uint[] ProtectedRanges { get; } = new uint[X99Platform.Spi.ProtectedRangeCount];
        internal int EraseCycles { get; private set; }
        internal int ProgramCycles { get; private set; }
        internal uint Status { get => status; set => status = value; }
        internal uint Permissions { get; set; } =
            (1u << (int)FlashRegionKind.BIOS) |
            (1u << (int)FlashRegionKind.ME) |
            (1u << (8 + (int)FlashRegionKind.ME)) |
            (1u << (8 + (int)FlashRegionKind.BIOS));
        internal uint BiosRegionValue { get; set; } = EncodeRegion(BiosStart, BiosEndExclusive);
        internal uint EngineRegionValue { get; set; } = EncodeRegion(EngineStart, EngineEndExclusive);
        internal Action? OnFirstErase { get; set; }
        internal Action? OnFirstProgram { get; set; }
        internal Action? OnBiosWriteEnabled { get; set; }
        internal Action<uint>? OnFlashAddressWrite { get; set; }
        internal byte BiosControl { get; set; } = 0x08;
        internal bool RejectBiosWriteEnable { get; set; }
        internal bool RejectBiosWriteDisable { get; set; }
        internal bool FailFirstEraseCycle { get; set; }
        internal bool IgnoreCompletionStatusClear { get; set; }
        internal bool BusyAfterFirstEraseCompletion { get; set; }
        internal uint? FlashAddressReadbackOverride { get; set; }

        public byte ReadBiosControl() => BiosControl;

        public void ReadDataWindow(Span<byte> destination)
        {
            Assert.AreEqual(X99Platform.Spi.TransferBytes, destination.Length);
            dataWindow.AsSpan().CopyTo(destination);
        }

        public void SetBiosWriteEnable(bool enabled)
        {
            if (enabled && RejectBiosWriteEnable)
            {
                BiosControl = (byte)(BiosControl & ~X99Platform.BiosWriteEnable);
                return;
            }
            if (!enabled && RejectBiosWriteDisable)
            {
                return;
            }
            BiosControl = enabled
                ? (byte)(BiosControl | X99Platform.BiosWriteEnable)
                : (byte)(BiosControl & ~X99Platform.BiosWriteEnable);
            if (enabled)
            {
                OnBiosWriteEnabled?.Invoke();
            }
        }

        public uint Read(int offset, int width)
        {
            if (offset == X99Platform.Spi.HardwareStatusRegister)
            {
                Assert.AreEqual(X99Platform.Spi.WordWidth, width);
                uint result = status;
                if (busyAfterEraseArmed)
                {
                    busyAfterEraseArmed = false;
                    status |= X99Platform.Spi.CycleInProgress;
                }
                return result;
            }
            if (offset == X99Platform.Spi.FlashAddressRegister)
            {
                Assert.AreEqual(X99Platform.Spi.DwordWidth, width);
                return FlashAddressReadbackOverride ?? address;
            }
            if (offset == X99Platform.Spi.FlashRegionAccessPermissionsRegister)
            {
                Assert.AreEqual(X99Platform.Spi.DwordWidth, width);
                return Permissions;
            }
            if (offset == X99Platform.Spi.BiosRegionRegister)
            {
                Assert.AreEqual(X99Platform.Spi.DwordWidth, width);
                return BiosRegionValue;
            }
            if (offset == X99Platform.Spi.ManagementEngineRegionRegister)
            {
                Assert.AreEqual(X99Platform.Spi.DwordWidth, width);
                return EngineRegionValue;
            }
            if (offset == X99Platform.Spi.FlashDescriptorRegionRegister)
            {
                return EncodeRegion(0, EngineStart);
            }
            if (offset is X99Platform.Spi.GigabitEthernetRegionRegister or X99Platform.Spi.PlatformDataRegionRegister)
            {
                return 0x7FFF;
            }
            if (offset >= X99Platform.Spi.ProtectedRange0Register &&
                offset <= X99Platform.Spi.ProtectedRange4Register)
            {
                Assert.AreEqual(X99Platform.Spi.DwordWidth, width);
                Assert.AreEqual(0, (offset - X99Platform.Spi.ProtectedRange0Register) %
                    X99Platform.Spi.ProtectedRangeRegisterStride);
                int index = (offset - X99Platform.Spi.ProtectedRange0Register) /
                    X99Platform.Spi.ProtectedRangeRegisterStride;
                return ProtectedRanges[index];
            }
            if (offset >= X99Platform.Spi.FlashData0Register && offset <= X99Platform.Spi.FlashDataLastRegister)
            {
                int dataOffset = offset - X99Platform.Spi.FlashData0Register;
                return BinaryPrimitives.ReadUInt32LittleEndian(dataWindow.AsSpan(dataOffset, sizeof(uint)));
            }
            throw new AssertFailedException($"Unexpected writable-register read at 0x{offset:X} width {width}.");
        }

        public void Write(int offset, int width, uint value)
        {
            if (offset == X99Platform.Spi.HardwareStatusRegister)
            {
                Assert.AreEqual(X99Platform.Spi.WordWidth, width);
                Assert.AreEqual(0u, value & ~X99Platform.Spi.CompletionStatusWriteOneToClear);
                if (!IgnoreCompletionStatusClear)
                {
                    status &= ~value;
                }
                return;
            }
            if (offset == X99Platform.Spi.FlashAddressRegister)
            {
                Assert.AreEqual(X99Platform.Spi.DwordWidth, width);
                Assert.IsTrue(value <= Flash.Length - X99Platform.Spi.TransferBytes);
                address = value;
                OnFlashAddressWrite?.Invoke(value);
                return;
            }
            if (offset >= X99Platform.Spi.FlashData0Register && offset <= X99Platform.Spi.FlashDataLastRegister)
            {
                Assert.AreEqual(X99Platform.Spi.DwordWidth, width);
                Assert.AreEqual(0u, status & X99Platform.Spi.CycleInProgress,
                    "FDATA must not be written while the SPI controller is busy.");
                int dataOffset = offset - X99Platform.Spi.FlashData0Register;
                BinaryPrimitives.WriteUInt32LittleEndian(dataWindow.AsSpan(dataOffset, sizeof(uint)), value);
                return;
            }
            if (offset == X99Platform.Spi.HardwareControlRegister)
            {
                Assert.AreEqual(X99Platform.Spi.WordWidth, width);
                status &= ~(X99Platform.Spi.CycleDone | X99Platform.Spi.CycleError | X99Platform.Spi.AccessError);
                if (value == X99Platform.Spi.ReadCycleCommand)
                {
                    Flash.AsSpan(checked((int)address), X99Platform.Spi.TransferBytes).CopyTo(dataWindow);
                }
                else if (value == X99Platform.Spi.ProgramCycleCommand)
                {
                    ProgramCycles++;
                    if (address >= BiosStart)
                    {
                        Assert.IsTrue((BiosControl & X99Platform.BiosWriteEnable) != 0,
                            "BIOS program cycle must not start with BIOSWE=0.");
                    }
                    dataWindow.AsSpan().CopyTo(Flash.AsSpan(checked((int)address), X99Platform.Spi.TransferBytes));
                    if (firstProgram)
                    {
                        firstProgram = false;
                        OnFirstProgram?.Invoke();
                    }
                }
                else if (value == X99Platform.Spi.Erase4KCycleCommand)
                {
                    if (address >= BiosStart)
                    {
                        Assert.IsTrue((BiosControl & X99Platform.BiosWriteEnable) != 0,
                            "BIOS erase cycle must not start with BIOSWE=0.");
                    }
                    Assert.AreEqual(0u, address & 0xFFFu);
                    EraseCycles++;
                    if (firstErase && FailFirstEraseCycle)
                    {
                        firstErase = false;
                        status |= X99Platform.Spi.CycleDone | X99Platform.Spi.CycleError;
                        return;
                    }
                    Flash.AsSpan(checked((int)address), 4096).Fill(byte.MaxValue);
                    if (firstErase)
                    {
                        firstErase = false;
                        OnFirstErase?.Invoke();
                    }
                    if (BusyAfterFirstEraseCompletion && EraseCycles == 1)
                    {
                        busyAfterEraseArmed = true;
                    }
                }
                else
                {
                    throw new AssertFailedException($"Unexpected hardware cycle command 0x{value:X}.");
                }
                status |= X99Platform.Spi.CycleDone;
                return;
            }
            throw new AssertFailedException($"Unexpected writable-register write at 0x{offset:X} width {width}.");
        }
    }

    private sealed class OptimizedRegisters(Registers inner) : ISpiRegisters, ISpiDataWindowReader
    {
        internal int DataWindowReads { get; private set; }
        internal int IndividualDataRegisterReads { get; private set; }

        public uint Read(int offset, int width)
        {
            if (offset >= X99Platform.Spi.FlashData0Register &&
                offset <= X99Platform.Spi.FlashDataLastRegister)
            {
                IndividualDataRegisterReads++;
            }
            return inner.Read(offset, width);
        }

        public void Write(int offset, int width, uint value) => inner.Write(offset, width, value);

        public void ReadDataWindow(Span<byte> destination)
        {
            Assert.AreEqual(X99Platform.Spi.TransferBytes, destination.Length);
            inner.Flash.AsSpan(checked((int)inner.Address), destination.Length).CopyTo(destination);
            DataWindowReads++;
        }
    }

    private sealed class Registers : ISpiRegisters
    {
        internal const uint DescriptorStart = 0x00000000;
        internal const uint DescriptorEndExclusive = 0x00001000;
        internal const uint GbeStart = DescriptorEndExclusive;
        internal const uint GbeEndExclusive = 0x00003000;
        internal const uint MeStart = GbeEndExclusive;
        internal const uint MeEndExclusive = 0x00080000;
        internal const uint BiosStart = MeEndExclusive;
        internal const int BiosLength = X99Platform.Spi.MinimumReadableBiosRegionBytes;
        internal const uint BiosEndExclusive = BiosStart + BiosLength;
        internal const int FlashLength = (int)BiosEndExclusive;

        public uint[] RegionRegisters { get; } =
        [
            EncodeRegion(DescriptorStart, DescriptorEndExclusive),
            EncodeRegion(BiosStart, BiosEndExclusive),
            EncodeRegion(MeStart, MeEndExclusive),
            EncodeRegion(GbeStart, GbeEndExclusive),
            IntelFlashDescriptorSpecification.RegionAddressFieldMask
        ];

        public Registers()
        {
            Flash = new byte[FlashLength];
            for (int index = 0; index < Flash.Length; index++)
            {
                Flash[index] = unchecked((byte)(index * 37 + 11));
            }

            BinaryPrimitives.WriteUInt32LittleEndian(
                Flash.AsSpan(IntelFlashDescriptorSpecification.SignatureOffset),
                IntelFlashDescriptorSpecification.Signature);
            uint regionTableBase = checked((uint)(
                IntelFlashDescriptorSpecification.MinimumRegionTableOffset /
                IntelFlashDescriptorSpecification.RegionTableAddressUnitBytes));
            uint componentBase = 4u;
            uint flashMap0 =
                componentBase << IntelFlashDescriptorSpecification.ComponentBaseFieldShift |
                regionTableBase << IntelFlashDescriptorSpecification.RegionBaseFieldShift |
                ((uint)(RegionRegisters.Length - 1)) << IntelFlashDescriptorSpecification.RegionCountFieldShift;
            BinaryPrimitives.WriteUInt32LittleEndian(
                Flash.AsSpan(IntelFlashDescriptorSpecification.FlashMap0Offset),
                flashMap0);
            for (int index = 0; index < RegionRegisters.Length; index++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(
                    Flash.AsSpan(IntelFlashDescriptorSpecification.MinimumRegionTableOffset +
                        index * IntelFlashDescriptorSpecification.RegionEntryBytes),
                    RegionRegisters[index]);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(
                Flash.AsSpan(checked((int)(componentBase *
                    IntelFlashDescriptorSpecification.ComponentSectionAddressUnitBytes))),
                1u); // One 1 MiB component on Wellsburg.
        }

        public byte[] Flash { get; }
        public uint Status = X99Platform.Spi.DescriptorValid;
        public uint Permissions = X99Platform.Spi.DescriptorRegionReadAccess |
            X99Platform.Spi.BiosRegionReadAccess |
            X99Platform.Spi.ManagementEngineRegionReadAccess |
            X99Platform.Spi.GigabitEthernetRegionReadAccess;
        public int CycleErrorsRemaining;
        public uint? CycleErrorAddress;
        public uint? AccessErrorAddress;
        public bool IgnoreCompletionStatusClear;
        public int Cycles;
        public uint Address;
        public uint FirstAddress;

        public uint Read(int offset, int width)
        {
            if (offset == X99Platform.Spi.HardwareStatusRegister)
            {
                return Status;
            }
            if (offset == X99Platform.Spi.FlashRegionAccessPermissionsRegister)
            {
                return Permissions;
            }
            if (offset >= X99Platform.Spi.FirstFlashRegionRegister &&
                offset <= X99Platform.Spi.LastFlashRegionRegister)
            {
                int regionIndex = (offset - X99Platform.Spi.FirstFlashRegionRegister) /
                    X99Platform.Spi.FlashRegionRegisterStride;
                return RegionRegisters[regionIndex];
            }
            if (offset >= X99Platform.Spi.FlashData0Register && offset <= X99Platform.Spi.FlashDataLastRegister)
            {
                int dataOffset = offset - X99Platform.Spi.FlashData0Register;
                return BinaryPrimitives.ReadUInt32LittleEndian(
                    Flash.AsSpan(checked((int)Address + dataOffset), sizeof(uint)));
            }

            throw new AssertFailedException($"Unexpected register read at 0x{offset:X} with width {width}.");
        }

        public void Write(int offset, int width, uint value)
        {
            switch (offset)
            {
                case X99Platform.Spi.HardwareStatusRegister:
                    Assert.AreEqual(X99Platform.Spi.WordWidth, width);
                    Assert.AreEqual(0u, value & ~X99Platform.Spi.CompletionStatusWriteOneToClear);
                    if (!IgnoreCompletionStatusClear)
                    {
                        Status &= ~value;
                    }
                    break;
                case X99Platform.Spi.FlashAddressRegister:
                    Assert.AreEqual(X99Platform.Spi.DwordWidth, width);
                    Assert.IsTrue(value <= FlashLength - X99Platform.Spi.TransferBytes);
                    Address = value;
                    if (Cycles == 0)
                    {
                        FirstAddress = value;
                    }
                    break;
                case X99Platform.Spi.HardwareControlRegister:
                    Assert.AreEqual(X99Platform.Spi.WordWidth, width);
                    Assert.AreEqual(X99Platform.Spi.ReadCycleCommand, value);
                    Cycles++;
                    bool cycleError = CycleErrorAddress == Address || CycleErrorsRemaining > 0;
                    if (CycleErrorsRemaining > 0)
                    {
                        CycleErrorsRemaining--;
                    }
                    Status |= cycleError
                        ? X99Platform.Spi.CycleError
                        : AccessErrorAddress == Address
                            ? X99Platform.Spi.AccessError
                            : X99Platform.Spi.CycleDone;
                    break;
                default:
                    throw new AssertFailedException($"Unexpected register write at 0x{offset:X} with width {width}.");
            }
        }
    }

    private sealed class SnapshotReader(FirmwareReadSnapshot snapshot) : IFirmwareReader
    {
        public FirmwareCapabilities Capabilities => new(true, false, snapshot.Scope);

        public FirmwareReadSnapshot ReadFirmware(IProgress<double>? progress, CancellationToken cancellationToken) =>
            new(snapshot.Data.ToArray(), snapshot.Scope, snapshot.Regions.ToArray());
    }

    [TestMethod]
    public void ProtectionSnapshotReportsRawSpiRegisters()
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        var registers = new WritableRegisters(source);
        X99SpiFlasher.SpiProtectionSnapshot snapshot = new X99SpiFlasher(registers).ReadProtectionSnapshot();
        Assert.AreEqual(
            registers.Read(X99Platform.Spi.FlashRegionAccessPermissionsRegister, X99Platform.Spi.DwordWidth),
            snapshot.Permissions);
        Assert.AreEqual(X99Platform.Spi.ProtectedRangeCount, snapshot.ProtectedRanges.Length);
        for (int index = 0; index < snapshot.ProtectedRanges.Length; ++index)
        {
            Assert.AreEqual(registers.Read(
                X99Platform.Spi.ProtectedRange0Register + index * X99Platform.Spi.ProtectedRangeRegisterStride,
                X99Platform.Spi.DwordWidth), snapshot.ProtectedRanges[index]);
        }
    }
}
