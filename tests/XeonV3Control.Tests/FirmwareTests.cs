using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class FirmwareTests
{
    private const int SyntheticFirmwareVolumeHeaderBytes =
        UefiFirmwareSpecification.FirmwareVolumeBlockMapOffset +
        2 * UefiFirmwareSpecification.FirmwareVolumeBlockMapEntryBytes;
    private const int SyntheticCapsuleHeaderBytes = 32;

    public static byte[] Image(int length = BiosImageLoader.MinBiosImageBytes, bool inverted = false)
    {
        byte[] data = new byte[length];
        if (inverted) data.AsSpan().Fill(byte.MaxValue);
        // Header fields that stay zero (ZeroVector, reserved) must not keep the erase byte.
        data.AsSpan(0, SyntheticFirmwareVolumeHeaderBytes).Clear();
        UefiFirmwareSpecification.StandardFirmwareFileSystems[1].TryWriteBytes(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeFileSystemOffset));
        BinaryPrimitives.WriteUInt64LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeLengthOffset),
            checked((ulong)length));
        UefiFirmwareSpecification.FirmwareVolumeSignature.CopyTo(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeSignatureOffset));
        BinaryPrimitives.WriteUInt16LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeHeaderLengthOffset),
            SyntheticFirmwareVolumeHeaderBytes);
        data[UefiFirmwareSpecification.FirmwareVolumeRevisionOffset] =
            UefiFirmwareSpecification.FirmwareVolumeRevision2;
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeBlockMapOffset), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeBlockMapOffset + sizeof(uint)),
            checked((uint)length));
        if (inverted)
            BinaryPrimitives.WriteUInt32LittleEndian(
                data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeAttributesOffset),
                UefiFirmwareSpecification.FirmwareVolumeErasePolarityMask);
        RecalculateVolumeChecksum(data);
        return data;
    }

    [TestMethod]
    public void ValidImageHasExactHashAndVolume()
    {
        byte[] data = Image();
        BiosImage result = BiosImageLoader.Analyze(data);
        Assert.AreEqual(ImageKind.UefiImage, result.Kind);
        Assert.HasCount(1, result.Volumes);
        Assert.IsEmpty(result.Issues);
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData(data)), result.Sha256);
    }

    [TestMethod]
    public void FvhInstructionLiteralIsNotAMalformedVolume()
    {
        byte[] data = Image();
        const int instructionOffset = 200;
        const int instructionBytes = 64;
        const int embeddedSignatureOffset = 240;
        Array.Fill(data, (byte)0xCC, instructionOffset, instructionBytes);
        UefiFirmwareSpecification.FirmwareVolumeSignature.CopyTo(data.AsSpan(embeddedSignatureOffset));

        BiosImage result = BiosImageLoader.Analyze(data);

        Assert.HasCount(1, result.Volumes);
        Assert.IsEmpty(result.Issues);
    }

    [TestMethod]
    public async Task ReferenceX99ImageExtractsBiosAndBoardIdentityFromFirmwareBytes()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] data = await File.ReadAllBytesAsync(path);

        BiosImage image = BiosImageLoader.Analyze(data);

        Assert.AreEqual("American Megatrends, Inc.", image.FirmwareIdentity.BiosManufacturer);
        Assert.AreEqual("X9F8P Ver:003", image.FirmwareIdentity.BiosVersion);
        Assert.AreEqual("09/06/2022", image.FirmwareIdentity.BiosReleaseDate);
        Assert.IsTrue(image.FirmwareIdentity.BiosMessagePresent);
        Assert.IsFalse(image.FirmwareIdentity.BiosMessageUnreadable);
        Assert.IsFalse(image.FirmwareIdentity.BiosReleaseDateUnreadable);
        Assert.IsTrue(image.FirmwareIdentity.BoardMatched);
        Assert.IsFalse(image.FirmwareIdentity.BoardCatalogUnavailable);
        Assert.IsTrue(FirmwareImageIdentity.TryParseBiosReleaseDate("09/06/2022", out DateOnly releaseDate));
        Assert.AreEqual(new DateOnly(2022, 9, 6), releaseDate);
        Assert.AreEqual("Huananzhi", image.FirmwareIdentity.BoardManufacturer);
        Assert.AreEqual("X99-F8D Plus", image.FirmwareIdentity.BoardName);
        Assert.IsNull(image.FirmwareIdentity.BoardVersion);
        Assert.IsNull(image.FirmwareIdentity.BoardSerialNumber);
        Assert.IsTrue(image.IntelEngineFirmware.RegionPresent);
        Assert.AreEqual(IntelEngineFirmwareFamily.ServerPlatformServices, image.IntelEngineFirmware.Family);
        Assert.AreEqual("3.1.3.72", image.IntelEngineFirmware.Version);
        CollectionAssert.Contains(image.IntelEngineFirmware.Evidence.ToArray(), "SPS FW Health");
        Assert.IsTrue(image.IntelEngineFirmware.Manifests.Count >= 2);
        Assert.AreEqual(6, image.IntelEngineFirmware.PartitionCount);
        Assert.AreEqual(new IntelEnginePartition("FTPR", null, 0x21000, 0x20000),
            image.IntelEngineFirmware.Partitions.Single(partition => partition.Name == "FTPR"));
        AssertSps3ModuleInventory(image.IntelEngineFirmware);
    }

    [TestMethod]
    public void FirmwareIdentityDistinguishesUnreadableAndUnrecognizedBiosFields()
    {
        byte[] invalidDate = Encoding.ASCII.GetBytes("BIOS Message: X9F8P 13/45/2022\0");
        FirmwareImageIdentity invalid = FirmwareImageIdentityInspector.Inspect(invalidDate);
        Assert.IsTrue(invalid.BiosMessagePresent);
        Assert.IsFalse(invalid.BiosMessageUnreadable);
        Assert.IsTrue(invalid.BiosReleaseDateUnreadable);
        Assert.AreEqual("X9F8P", invalid.BiosVersion);
        Assert.AreEqual("13/45/2022", invalid.BiosReleaseDate);

        byte[] unreadable = [.. Encoding.ASCII.GetBytes("BIOS Message: "), 0xFF, 0x00];
        FirmwareImageIdentity unreadableIdentity = FirmwareImageIdentityInspector.Inspect(unreadable);
        Assert.IsTrue(unreadableIdentity.BiosMessagePresent);
        Assert.IsTrue(unreadableIdentity.BiosMessageUnreadable);
        Assert.IsNull(unreadableIdentity.BiosVersion);
        Assert.IsNull(unreadableIdentity.BiosReleaseDate);

        FirmwareImageIdentity missing = FirmwareImageIdentityInspector.Inspect(
            Encoding.ASCII.GetBytes("no identity markers here"));
        Assert.IsFalse(missing.BiosMessagePresent);
        Assert.IsFalse(missing.BiosMessageUnreadable);
        Assert.IsFalse(missing.BiosReleaseDateUnreadable);
    }

    [TestMethod]
    public void ErasedIntelEnginePlaceholderIsNotReportedAsPresent()
    {
        byte[] erased = new byte[0x4000];
        Array.Fill(erased, byte.MaxValue);

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(erased, 0x1000);

        Assert.IsFalse(report.RegionPresent);
        Assert.AreEqual(IntelEngineFirmwareFamily.Unknown, report.Family);
        Assert.IsNull(report.Version);
        Assert.IsNull(report.RegionSha256);
    }

    [TestMethod]
    public void ZeroFilledIntelEnginePlaceholderIsNotReportedAsPresent()
    {
        byte[] erased = new byte[0x4000];

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(erased, 0x1000);

        Assert.IsFalse(report.RegionPresent);
        Assert.IsNull(report.RegionSha256);
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(0x10, 2)]
    public void IntelEnginePartitionTableReportsBoundedAllocatedPartitions(int fptOffset, int count)
    {
        byte[] engine = SyntheticIntelEngine(fptOffset, count);
        byte[] original = (byte[])engine.Clone();

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engine, 0x3000);

        Assert.IsTrue(report.RegionPresent);
        Assert.AreEqual(new IntelEnginePartitionTable(fptOffset, 0x20, 0x10,
            (byte)(fptOffset + 0x20), (uint)count), report.PartitionTable);
        Assert.AreEqual(count, report.PartitionCount);
        Assert.AreEqual(new IntelEnginePartition("FTPR", "OSID", 0x100, 0x800), report.Partitions[0]);
        if (count == 2)
        {
            Assert.AreEqual(new IntelEnginePartition("MFS", "OSID", 0x900, 0x700), report.Partitions[1]);
        }
        CollectionAssert.AreEqual(original, engine);
    }

    [TestMethod]
    public void IntelEnginePartitionTableSkipsUnallocatedSlots()
    {
        byte[] engine = SyntheticIntelEngine(0x10, 2);
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(0x58), uint.MaxValue);

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engine, 0);

        Assert.AreEqual(2u, report.PartitionTable?.DeclaredPartitionCount);
        Assert.AreEqual(1, report.PartitionCount);
        Assert.AreEqual("FTPR", report.Partitions[0].Name);
    }

    [TestMethod]
    [DataRow(0x13)]
    [DataRow(0x2F)]
    [DataRow(0x6F)]
    [DataRow(0xFFF)]
    public void TruncatedIntelEnginePartitionTableOrRegionFailsClosed(int length)
    {
        byte[] engine = SyntheticIntelEngine(0x10, 2);

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engine.AsSpan(0, length), 0);

        Assert.IsNull(report.PartitionTable);
        Assert.AreEqual(0, report.PartitionCount);
        Assert.AreEqual(0, report.ModuleCount);
    }

    [TestMethod]
    [DataRow(0x14, 0xFFFFFFFFu)] // Count exceeds table bounds.
    [DataRow(0x18, 0x00302021u)] // Unsupported header and entry version.
    [DataRow(0x18, 0x00101020u)] // Invalid header length.
    [DataRow(0x58, 0xFFFFFFFEu)] // Overflowing offset.
    [DataRow(0x5C, 0xFFFFFFFFu)] // Overflowing size.
    [DataRow(0x58, 0x20u)] // Partition intersects FPT.
    [DataRow(0x5C, 0u)] // Empty allocated partition.
    public void CorruptIntelEnginePartitionTableFailsClosed(int offset, uint value)
    {
        byte[] engine = SyntheticIntelEngine(0x10, 2);
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(offset), value);
        UpdateSyntheticFptChecksum(engine, 0x10);

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engine, 0);

        Assert.IsTrue(report.RegionPresent);
        Assert.IsNull(report.PartitionTable);
        Assert.AreEqual(0, report.PartitionCount);
        Assert.AreEqual(0, report.ModuleCount);
    }

    [TestMethod]
    public void IntelEnginePartitionTableRejectsInvalidChecksum()
    {
        byte[] engine = SyntheticIntelEngine(0x10, 2);
        engine[0x1B] ^= 1;

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engine, 0);

        Assert.IsNull(report.PartitionTable);
        Assert.AreEqual(0, report.PartitionCount);
        Assert.AreEqual(0, report.ModuleCount);
    }

    [TestMethod]
    public void IntelMe9ModulesUseFtprManifestVersionAndRegionRelativeOffsets()
    {
        byte[] engine = SyntheticIntelEngine(0x10, 2);
        AddSyntheticMe9Modules(engine);
        byte[] original = (byte[])engine.Clone();

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engine, 0x3000);

        Assert.AreEqual(IntelEngineFirmwareFamily.ManagementEngine, report.Family);
        Assert.AreEqual("9.1.37.1002", report.Version);
        Assert.AreEqual(2, report.ModuleCount);
        Assert.AreEqual(new IntelEngineModule("ROMP", "9.1.37.1002", 0x390, 0x500, 128, 1), report.Modules[0]);
        Assert.AreEqual(new IntelEngineModule("UPDATE", "9.1.37.1002", 0x3F0, 0x600, 256, 2), report.Modules[1]);
        CollectionAssert.AreEqual(original, engine);
    }

    [TestMethod]
    [DataRow(0x118, 0xFFFFFFFFu)] // Manifest exceeds partition.
    [DataRow(0x118, 0xB0u)] // Declared manifest truncates the module table.
    [DataRow(0x120, 0xFFFFFFFFu)] // Excessive module count.
    [DataRow(0x3F0, 0u)] // Damaged second module tag.
    [DataRow(0x428, 0x800u)] // Offset outside FTPR.
    [DataRow(0x430, 0xFFFFFFFFu)] // Compressed data exceeds FTPR.
    [DataRow(0x500, 0u)] // Missing Huffman lookup table.
    public void MalformedIntelMe9ModulesDoNotExposePartialInventory(int offset, uint value)
    {
        byte[] engine = SyntheticIntelEngine(0x10, 2);
        AddSyntheticMe9Modules(engine);
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(offset), value);

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engine, 0);

        Assert.AreEqual(2, report.PartitionCount);
        Assert.AreEqual(0, report.ModuleCount);
        Assert.AreEqual("9.1.37.1002", report.Version);
    }

    [TestMethod]
    public void IntelEngineCatalogGroupsIdenticalRegionsAndRetainsSourceLocations()
    {
        byte[] engine = SyntheticIntelEngine(0x10, 2);
        AddSyntheticMe9Modules(engine);
        BiosImage source = BiosImageLoader.Analyze(Image(), "first.bin") with
        {
            IntelEngineFirmware = IntelEngineFirmwareInspector.InspectRegion(engine, 0x1000)
        };
        BiosImage duplicate = source with
        {
            FilePath = "second.bin",
            IntelEngineFirmware = IntelEngineFirmwareInspector.InspectRegion(engine, 0x3000)
        };
        engine[^1] ^= 1;
        BiosImage distinct = source with
        {
            FilePath = "third.bin",
            IntelEngineFirmware = IntelEngineFirmwareInspector.InspectRegion(engine, 0x1000)
        };
        BiosImage absent = source with { IntelEngineFirmware = IntelEngineFirmwareReport.Empty };

        var catalog = IntelEngineFirmwareCatalog.Create([source, duplicate, distinct, absent]);

        Assert.HasCount(2, catalog);
        var copies = catalog.Single(group => group.Key == source.IntelEngineFirmware.RegionSha256).ToArray();
        CollectionAssert.AreEqual(new[] { "first.bin", "second.bin" }, copies.Select(entry => entry.SourcePath).ToArray());
        CollectionAssert.AreEqual(new long[] { 0x1000, 0x3000 }, copies.Select(entry => entry.Firmware.RegionOffset).ToArray());
        Assert.AreEqual(1, catalog.Single(group => group.Key == distinct.IntelEngineFirmware.RegionSha256).Count());
    }

    [TestMethod]
    public async Task IntelEngineCatalogExtractsSpsFromReferenceImage()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] data = await File.ReadAllBytesAsync(path);
        BiosImage bios = BiosImageLoader.Analyze(data, path);

        IntelEngineCatalogEntry? entry = IntelEngineCatalog.FromImage(data, bios);

        Assert.IsNotNull(entry);
        Assert.AreEqual("SPS", entry.Family);
        Assert.AreEqual("3.1.3.72", entry.Version);
        Assert.IsTrue(entry.Size > 0);
        Assert.AreEqual(64, entry.Sha256.Length);
        Assert.IsTrue(entry.Sha256.All(Uri.IsHexDigit));
        Assert.AreEqual(path, entry.Source);
        Assert.AreEqual(6, entry.PartitionCount);
        Assert.AreEqual(14, entry.ModuleCount);
        FlashRegion region = bios.Regions.Single(region => region.Kind == FlashRegionKind.ME);
        Assert.AreEqual(region.Length, (long)entry.Size);
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData(data.AsSpan((int)region.Offset, entry.Size))),
            entry.Sha256);
        Assert.AreEqual(bios.Sha256, Convert.ToHexString(SHA256.HashData(data)));
    }

    [TestMethod]
    public void IntelEngineCatalogRejectsErasedImagesAndRegions()
    {
        byte[] data = new byte[BiosImageLoader.MinBiosImageBytes];
        Array.Fill(data, byte.MaxValue);
        BiosImage bios = BiosImageLoader.Analyze(data, "erased.bin");

        Assert.IsNull(IntelEngineCatalog.FromImage(data, bios));
        Assert.IsNull(IntelEngineCatalog.FromImage(data, bios with
        {
            Regions = [new(FlashRegionKind.ME, 0, data.Length, true)]
        }));
    }

    [TestMethod]
    public void IntelEngineCatalogMergeRetainsFirstEntryAndCombinesSources()
    {
        var first = new IntelEngineCatalogEntry("SPS", "3.1.3.23", 1024, new string('A', 64), "first.bin", 6, 0);
        var duplicate = new IntelEngineCatalogEntry("ME", "9.1.37.1002", 2048, first.Sha256.ToLowerInvariant(),
            "second.bin", 9, 11);
        IntelEngineCatalogEntry distinct = first with { Sha256 = new string('B', 64), Source = "third.bin" };

        IReadOnlyList<IntelEngineCatalogEntry> merged = IntelEngineCatalog.Merge([first, distinct, duplicate, first]);

        CollectionAssert.AreEqual(new[] { first with { Source = "first.bin;second.bin" }, distinct }, merged.ToArray());
    }

    [TestMethod]
    public void IntelEngineCatalogPinsDistinctMe9Collection()
    {
        IntelEngineCatalogEntry[] me9 = IntelEngineCatalog.PinnedEntries
            .Where(entry => entry.Family == "ME" && entry.Version.StartsWith("9.", StringComparison.Ordinal))
            .ToArray();

        Assert.AreEqual(15, me9.Length);
        Assert.AreEqual(me9.Length, me9.Select(entry => entry.Sha256).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        CollectionAssert.AreEquivalent(new[] { "9.1.30.1008", "9.1.37.1002", "9.1.40.1000" },
            me9.Select(entry => entry.Version).Distinct().ToArray());
        Assert.IsTrue(me9.All(entry => entry.Source == "dataset" && entry.Size > 0));
    }

    [TestMethod]
    public void IntelEngineCatalogRecognizesPinnedEmbeddedX10SpsByHash()
    {
        byte[] data = TpmBiosRepairPlanner.LoadEngineDonor();
        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(data, 0);
        string sha256 = Convert.ToHexString(SHA256.HashData(data));

        IntelEngineCatalogEntry pinned = IntelEngineCatalog.PinnedEntries.Single(entry => entry.Sha256 == sha256);

        Assert.AreEqual("SPS", pinned.Family);
        Assert.AreEqual("3.1.3.23", pinned.Version);
        Assert.AreEqual(report.Version, pinned.Version);
        Assert.AreEqual(data.Length, pinned.Size);
        Assert.AreEqual(report.PartitionCount, pinned.PartitionCount);
        // The pinned catalog predates SPS module parsing; verify the live inventory separately.
        Assert.AreEqual(0, pinned.ModuleCount);
        AssertSps3ModuleInventory(report);
    }

    [TestMethod]
    public async Task OptionalDatasetIntelSps3ImageHasRealPartitionAndModuleInventory()
    {
        string root = Environment.GetEnvironmentVariable("XEON_ME_DATASET_ROOT") ??
            @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18";
        string path = Path.Combine(root, "images",
            "00CF3BF6D19A4D52DD613A5A4F4DA95A88903C09DE1DABF92820F0D830D4CFAD.rom");
        if (!File.Exists(path))
        {
            Assert.Inconclusive("Optional SPS 3.x dataset image is absent.");
        }

        byte[] source = await File.ReadAllBytesAsync(path);
        IntelEngineFirmwareReport report = BiosImageLoader.Analyze(source).IntelEngineFirmware;

        Assert.AreEqual(IntelEngineFirmwareFamily.ServerPlatformServices, report.Family);
        Assert.AreEqual("3.1.3.72", report.Version);
        Assert.AreEqual(new IntelEnginePartitionTable(0x10, 0x20, 0x10, 0x30, 6), report.PartitionTable);
        Assert.AreEqual(6, report.PartitionCount);
        AssertSps3ModuleInventory(report);
        Assert.AreEqual(new IntelEngineModule("BUP", "3.1.3.72", 0x21290, 0x2135C, 0x17000, 0)
        {
            LoadAddress = 0x20300000
        }, report.Modules.Single(module => module.HeaderOffset == 0x21290));
        Assert.AreEqual(0x20040000u, report.Modules.Single(module => module.Name == "KERNEL").LoadAddress);
        Assert.AreEqual(0x2009D000u, report.Modules.Single(module => module.Name == "POLICY").LoadAddress);
    }

    [TestMethod]
    public async Task OptionalDatasetSpsCleanerRemovesOnlyNmChunks()
    {
        string root = Environment.GetEnvironmentVariable("XEON_ME_DATASET_ROOT") ??
            @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18";
        string path = Path.Combine(root, "images",
            "00CF3BF6D19A4D52DD613A5A4F4DA95A88903C09DE1DABF92820F0D830D4CFAD.rom");
        if (!File.Exists(path))
            Assert.Inconclusive("Optional SPS 3.x dataset image is absent.");

        byte[] source = await File.ReadAllBytesAsync(path);
        IntelEngineFirmwareReport original = BiosImageLoader.Analyze(source).IntelEngineFirmware;
        byte[] region = source.AsSpan((int)original.RegionOffset, (int)original.RegionLength).ToArray();
        byte[] cleaned = SpsCleaner.Clean(region, new HashSet<string> { "NM" });
        Assert.AreEqual(region.Length, cleaned.Length);
        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(cleaned, 0);
        AssertSps3ModuleInventory(report);
        CollectionAssert.AreEqual(original.Modules.ToArray(), report.Modules.ToArray());

        // On this fixture NM occupies virtual chunks [1348, 1580).
        // Compute the expected physical ranges independently using the known inventory.
        uint[] entries = ReadSpsFixtureChunkEntries(region);
        int[] addresses = entries.Where(entry => entry != 0x80000000u)
            .Select(entry => (int)(entry & 0xFFFFFF)).Distinct().Order().ToArray();
        var selected = entries[1348..1580].Where(entry => entry != 0x80000000u)
            .Select(entry => (int)(entry & 0xFFFFFF)).ToHashSet();
        selected.ExceptWith(entries[..1348].Concat(entries[1580..]).Select(entry => (int)(entry & 0xFFFFFF)));
        Assert.HasCount(190, selected);
        byte[] expected = region.ToArray();
        for (int i = 0; i < addresses.Length; i++)
        {
            if (!selected.Contains(addresses[i]))
                continue;
            int end = i + 1 == addresses.Length ? 0x165529 : addresses[i + 1];
            expected.AsSpan(addresses[i], end - addresses[i]).Fill(byte.MaxValue);
        }
        Assert.IsFalse(region.AsSpan().SequenceEqual(expected));
        CollectionAssert.AreEqual(expected, cleaned); // Includes KERNEL, POLICY and both BUP modules.
        AssertSpsFixtureOpr1Signature(cleaned);
        Assert.AreEqual(0, cleaned[..0x30].Sum(value => value) & 0xFF);
        Assert.AreEqual((ushort)(~cleaned[0x30..0xF0].Sum(value => value) & 0xFFFF),
            BinaryPrimitives.ReadUInt16LittleEndian(cleaned.AsSpan(0xF0)));

        Assert.IsTrue(region.AsSpan().SequenceEqual(source.AsSpan((int)original.RegionOffset, (int)original.RegionLength)));
        Assert.ThrowsExactly<ArgumentException>(() => SpsCleaner.Clean(region, new HashSet<string> { "KERNEL" }));
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            SpsCleaner.Clean(region, new HashSet<string> { "NM" }, new CancellationToken(true)));
        CollectionAssert.AreEqual(region, SpsCleaner.Clean(region, new HashSet<string>()));
        CollectionAssert.AreEqual(cleaned, SpsCleaner.Clean(cleaned, new HashSet<string> { "NM" }));
    }

    [TestMethod]
    [DataRow(0x81844, uint.MaxValue)] // LLUT table exceeds OPR1.
    [DataRow(0x81870, 0x800u)] // Unexpected chunk size.
    [DataRow(0x81848, 0x10040400u)] // Shifted virtual address base.
    [DataRow(0x81850, 0xE056Au)] // Stream extends into BUP.
    [DataRow(0x81890, 0x40000001u)] // Chunk outside the compressed stream.
    [DataRow(0x81180, 0u)] // Invalid RSA exponent.
    [DataRow(0x81184, 0u)] // Invalid RSA signature.
    [DataRow(0xF0, 0u)] // Invalid FPT checksum16.
    public async Task SpsCleanerRejectsAmbiguousOrInvalidLayout(int offset, uint value)
    {
        byte[] source = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        IntelEngineFirmwareReport report = BiosImageLoader.Analyze(source).IntelEngineFirmware;
        byte[] region = source.AsSpan((int)report.RegionOffset, (int)report.RegionLength).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(region.AsSpan(offset), value);
        byte[] original = region.ToArray();
        Assert.ThrowsExactly<InvalidDataException>(() => SpsCleaner.Clean(region, new HashSet<string> { "NM" }));
        CollectionAssert.AreEqual(original, region);
    }

    [TestMethod]
    public async Task SpsCleanerPreservesPhysicalChunkSharedWithKernel()
    {
        byte[] source = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        IntelEngineFirmwareReport report = BiosImageLoader.Analyze(source).IntelEngineFirmware;
        byte[] region = source.AsSpan((int)report.RegionOffset, (int)report.RegionLength).ToArray();
        uint[] entries = ReadSpsFixtureChunkEntries(region);
        // Redirect one of the duplicate KERNEL references to an existing NM chunk.
        // The original physical chunk still has another reference.
        uint nm = entries[1348..1580].First(entry => entry >> 24 == 0x40);
        int kernelIndex = Array.FindIndex(entries, 0, 312, entry =>
            entry >> 24 == 0x40 && entries[..312].Count(value => value == entry) > 1);
        Assert.IsTrue(kernelIndex >= 0);
        BinaryPrimitives.WriteUInt32LittleEndian(region.AsSpan(0x81880 + kernelIndex * 4), nm);
        int start = (int)(nm & 0xFFFFFF);
        int end = entries.Where(entry => entry != 0x80000000u)
            .Select(entry => (int)(entry & 0xFFFFFF)).Where(offset => offset > start).Min();
        byte[] cleaned = SpsCleaner.Clean(region, new HashSet<string> { "NM" });
        Assert.IsTrue(region.AsSpan(start, end - start).SequenceEqual(cleaned.AsSpan(start, end - start)));
        Assert.IsFalse(region.AsSpan().SequenceEqual(cleaned));
        AssertSpsFixtureOpr1Signature(cleaned);
    }

    private static uint[] ReadSpsFixtureChunkEntries(byte[] region) =>
        Enumerable.Range(0, 0x6E0)
            .Select(index => BinaryPrimitives.ReadUInt32LittleEndian(region.AsSpan(0x81880 + index * 4))).ToArray();

    private static void AssertSpsFixtureOpr1Signature(byte[] region)
    {
        const int opr1 = 0x81000;
        int length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(region.AsSpan(opr1 + 0x18)) * 4);
        using RSA rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = region.AsSpan(opr1 + 0x80, 0x100).ToArray().Reverse().ToArray(),
            Exponent = [0x11]
        });
        byte[] data = region[opr1..(opr1 + 0x80)].Concat(region[(opr1 + 0x284)..(opr1 + length)]).ToArray();
        byte[] signature = region.AsSpan(opr1 + 0x184, 0x100).ToArray().Reverse().ToArray();
        Assert.IsTrue(rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [TestMethod]
    public async Task SpsMeCleanerDisablesEverythingExceptFtpr()
    {
        byte[] current = await ReadSpsFixtureRegionAsync();
        IntelEngineFirmwareReport before = IntelEngineFirmwareInspector.InspectRegion(current, 0);
        IntelEnginePartition ftpr = before.Partitions.Single(partition => partition.Name == "FTPR");

        byte[] disabled = SpsMeCleaner.Disable(current);

        IntelEngineFirmwareReport after = IntelEngineFirmwareInspector.InspectRegion(disabled, 0);
        Assert.AreEqual(1, after.PartitionCount);
        Assert.AreEqual("FTPR", after.Partitions.Single().Name);
        Assert.IsTrue(current.AsSpan((int)ftpr.Offset, (int)ftpr.Size)
            .SequenceEqual(disabled.AsSpan((int)ftpr.Offset, (int)ftpr.Size)));
        foreach (IntelEnginePartition partition in before.Partitions.Where(item => item.Name != "FTPR"))
        {
            Assert.IsTrue(disabled.AsSpan((int)partition.Offset, (int)partition.Size)
                .IndexOfAnyExcept(byte.MaxValue) < 0, partition.Name);
        }
        int sum = 0;
        foreach (byte value in disabled.AsSpan(0, 0x30)) sum += value;
        Assert.AreEqual(0, sum & 0xFF);
    }

    [TestMethod]
    public async Task SpsUpdateBuilderRoundTripsCurrentPartitions()
    {
        byte[] current = await ReadSpsFixtureRegionAsync();
        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(current, 0);
        IntelEnginePartition opr1 = report.Partitions.Single(partition => partition.Name == "OPR1");
        IntelEnginePartition ftpr = report.Partitions.Single(partition => partition.Name == "FTPR");

        byte[] rebuilt = SpsUpdateBuilder.Build(current,
            current.AsSpan((int)opr1.Offset, (int)opr1.Size),
            current.AsSpan((int)ftpr.Offset, (int)ftpr.Size));

        CollectionAssert.AreEqual(current, rebuilt);
    }

    [TestMethod]
    public async Task SpsUpdateBuilderInstallsRepositoryImages()
    {
        const string repository = @"D:\Experiments\XeonV3Control2\work\sps-repo\extracted\SPS 3 Repository r4";
        if (!Directory.Exists(repository)) Assert.Inconclusive("SPS repository not available");
        byte[] current = await ReadSpsFixtureRegionAsync();
        byte[] opr = await File.ReadAllBytesAsync(Path.Combine(repository, "03.01.03.121_GR_PRD_OPR.bin"));
        byte[] rec = await File.ReadAllBytesAsync(Path.Combine(repository, "03.01.03.121_GR_PRD_REC.bin"));

        byte[] updated = SpsUpdateBuilder.Build(current, opr, rec);

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(updated, 0);
        Assert.AreEqual("3.1.3.121", report.Version);
        Assert.IsTrue(IntelEngineRegionVerifier.Verify(updated).Valid);
        // The board configuration partitions are preserved byte for byte.
        foreach (string name in new[] { "MFSB", "SCA", "MFS", "ASAP" })
        {
            IntelEnginePartition partition = report.Partitions.Single(item => item.Name == name);
            Assert.IsTrue(current.AsSpan((int)partition.Offset, (int)partition.Size)
                .SequenceEqual(updated.AsSpan((int)partition.Offset, (int)partition.Size)));
        }
    }

    [TestMethod]
    public async Task SpsUpdateBuilderRejectsAMismatchedIncompleteOrIncompatiblePair()
    {
        const string repository = @"D:\Experiments\XeonV3Control2\work\sps-repo\extracted\SPS 3 Repository r4";
        if (!Directory.Exists(repository)) Assert.Inconclusive("SPS repository not available");
        byte[] current = await ReadSpsFixtureRegionAsync();
        byte[] opr121 = await File.ReadAllBytesAsync(Path.Combine(repository, "03.01.03.121_GR_PRD_OPR.bin"));
        byte[] rec79 = await File.ReadAllBytesAsync(Path.Combine(repository, "03.01.03.079_GR_PRD_REC.bin"));
        byte[] opr131 = await File.ReadAllBytesAsync(Path.Combine(repository, "03.01.03.131_GR_PRD_OPR.bin"));
        byte[] rec131 = await File.ReadAllBytesAsync(Path.Combine(repository, "03.01.03.131_GR_PRD_REC.bin"));

        // OPR and REC from different versions must not be mixed.
        Assert.ThrowsExactly<InvalidDataException>(() => SpsUpdateBuilder.Build(current, opr121, rec79));
        // A truncated image no longer matches the partition size.
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SpsUpdateBuilder.Build(current, opr121, rec79.AsSpan(0, rec79.Length - 0x100)));
        // 03.01.03.131 lacks modules the SPS layout requires (ASA, ICCMOD).
        Assert.ThrowsExactly<InvalidDataException>(() => SpsUpdateBuilder.Build(current, opr131, rec131));
    }

    [TestMethod]
    public void MeUpdateBuilderReplacesOnlyCodePartitions()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        var candidates = new List<(byte[] Region, string Version)>();
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(20))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            if (report.Family != IntelEngineFirmwareFamily.ManagementEngine || report.Version is not { } version ||
                !version.StartsWith("9.", StringComparison.Ordinal)) continue;
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            candidates.Add((source.AsSpan((int)region.Offset, (int)region.Length).ToArray(), version));
        }
        foreach ((byte[] current, string currentVersion) in candidates)
        {
            IntelEngineFirmwareReport currentReport = IntelEngineFirmwareInspector.InspectRegion(current, 0);
            foreach ((byte[] donor, string donorVersion) in candidates)
            {
                if (donorVersion == currentVersion) continue;
                IntelEngineFirmwareReport donorReport = IntelEngineFirmwareInspector.InspectRegion(donor, 0);
                var code = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
                foreach (string name in MeUpdateBuilder.CodePartitions)
                {
                    IntelEnginePartition partition = donorReport.Partitions.Single(item => item.Name == name);
                    code[name] = donor.AsMemory((int)partition.Offset, (int)partition.Size);
                }
                byte[] updated;
                try
                {
                    updated = MeUpdateBuilder.Build(current, code);
                }
                catch (InvalidDataException)
                {
                    continue;
                }

                IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(updated, 0);
                Assert.AreEqual(donorVersion, report.Version);
                Assert.IsTrue(IntelEngineRegionVerifier.Verify(updated).Valid);
                foreach (IntelEnginePartition partition in currentReport.Partitions.Where(item =>
                    !MeUpdateBuilder.CodePartitions.Contains(item.Name)))
                {
                    Assert.IsTrue(current.AsSpan((int)partition.Offset, (int)partition.Size)
                        .SequenceEqual(updated.AsSpan((int)partition.Offset, (int)partition.Size)));
                }
                // Mixing code partitions from different versions is refused.
                code["NFTP"] = code["FTPR"];
                Assert.ThrowsExactly<InvalidDataException>(() => MeUpdateBuilder.Build(current, code));
                return;
            }
        }
        Assert.Inconclusive("no compatible ME donor pair found");
    }

    [TestMethod]
    public void EngineUpdateLibraryBuildsAnEmbeddedMeUpdate()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        MeUpdatePackage package = EngineUpdateLibrary.MePackages.Single();
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(20))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            if (report.Family != IntelEngineFirmwareFamily.ManagementEngine || report.Version is not { } version ||
                !version.StartsWith("9.", StringComparison.Ordinal) || version == package.Version) continue;
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            byte[] current = source.AsSpan((int)region.Offset, (int)region.Length).ToArray();
            byte[] updated;
            try
            {
                updated = EngineUpdateLibrary.BuildMeUpdate(current, package);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            IntelEngineFirmwareReport updatedReport = IntelEngineFirmwareInspector.InspectRegion(updated, 0);
            Assert.AreEqual(package.Version, updatedReport.Version);
            Assert.IsTrue(IntelEngineRegionVerifier.Verify(updated).Valid);
            return;
        }
        Assert.Inconclusive("no compatible ME base image found");
    }

    [TestMethod]
    public void AmiNvramParsesTheSetupStore()
    {
        byte[] store = new byte[0x80];
        store.AsSpan().Fill(0xFF);
        WriteNvarEntry(store, 0x00, "StdDefaults", [1, 2, 3, 4]);
        WriteNvarEntry(store, 0x30, "IntelSetup", Enumerable.Range(0, 0x20).Select(index => (byte)index).ToArray());

        IReadOnlyDictionary<string, byte[]> variables = AmiNvram.ParseStore(store);

        Assert.IsTrue(variables.ContainsKey("StdDefaults"));
        Assert.IsTrue(variables.ContainsKey("IntelSetup"));
        CollectionAssert.AreEqual(Enumerable.Range(0, 0x20).Select(index => (byte)index).ToArray(),
            variables["IntelSetup"]);
        // A record with a size beyond the store is not trusted.
        BinaryPrimitives.WriteUInt16LittleEndian(store.AsSpan(0x34), 0xFFFF);
        Assert.IsFalse(AmiNvram.ParseStore(store).ContainsKey("IntelSetup"));
    }

    private static void WriteNvarEntry(byte[] store, int offset, string name, byte[] data)
    {
        int size = 11 + name.Length + 1 + data.Length;
        "NVAR"u8.CopyTo(store.AsSpan(offset));
        BinaryPrimitives.WriteUInt16LittleEndian(store.AsSpan(offset + 4), (ushort)size);
        store.AsSpan(offset + 6, 5).Fill(0xFF);
        Encoding.ASCII.GetBytes(name).CopyTo(store, offset + 11);
        store[offset + 11 + name.Length] = 0;
        data.CopyTo(store, offset + 11 + name.Length + 1);
    }

    [TestMethod]
    public void SpdParserDecodesDdr4AndDdr3()
    {
        byte[] ddr4 = new byte[512];
        ddr4[2] = 0x0C;
        ddr4[3] = 0x02;
        ddr4[4] = 0x04;  // 4096 Mb per die
        ddr4[12] = 0x08; // 2 ranks, 8-bit device
        ddr4[13] = 0x0B; // 64-bit primary bus + 8-bit ECC/parity extension
        ddr4[18] = 10;   // tCK in MTB units
        ddr4[24] = 150;  // tAA -> CL15
        ddr4[25] = 150;
        ddr4[26] = 150;
        ddr4[27] = 0x32; // tRAS upper 2, tRC upper 3
        ddr4[28] = 0x40;
        ddr4[29] = 0x80;
        ddr4[30] = 0x00;
        ddr4[31] = 0x01;
        ddr4[36] = 0x01;
        ddr4[37] = 0x40;
        ddr4[41] = 0x00;
        ddr4[42] = 120;
        ddr4[321] = 0xCE;
        ddr4[351] = 0xAD;
        "M386A8K40BM1-CPB"u8.CopyTo(ddr4.AsSpan(329));

        SpdModule module = SpdParser.Parse(ddr4)!;

        Assert.AreEqual("DDR4", module.Standard);
        Assert.AreEqual(8192, module.CapacityMb);
        Assert.AreEqual(2, module.Ranks);
        Assert.AreEqual("Samsung", module.Manufacturer);
        Assert.AreEqual("SK hynix", module.DramManufacturer);
        Assert.AreEqual("M386A8K40BM1-CPB", module.PartNumber);
        Assert.AreEqual(15, module.CasLatency);
        Assert.AreEqual(15, module.Trcd);
        Assert.AreEqual(15, module.Trp);
        Assert.AreEqual(58, module.Tras);
        Assert.AreEqual(90, module.Trc);
        Assert.AreEqual(26, module.Trfc);
        Assert.AreEqual(12, module.Twr);
        Assert.AreEqual(32, module.Tfaw);
        Assert.IsTrue(module.Ecc);
        Assert.AreEqual("UDIMM", module.ModuleType);

        byte[] ddr3 = new byte[256];
        ddr3[2] = 0x0B;
        ddr3[3] = 0x02;
        ddr3[4] = 0x02;  // 1024 Mb per die
        ddr3[7] = 0x08;  // 2 ranks, 8-bit device
        ddr3[8] = 0x03;  // 64-bit module bus
        ddr3[11] = 0x02; // ECC
        ddr3[12] = 10;
        ddr3[16] = 130;
        ddr3[17] = 100;
        ddr3[18] = 130;
        ddr3[20] = 130;
        ddr3[21] = 0x32;
        ddr3[22] = 0x40;
        ddr3[23] = 0x80;
        ddr3[24] = 0x00;
        ddr3[25] = 0x01;
        ddr3[28] = 0x01;
        ddr3[29] = 0x2C;
        ddr3[118] = 0xCE;
        ddr3[149] = 0xAD;
        "M393B2G70DB0-YK0"u8.CopyTo(ddr3.AsSpan(128));

        SpdModule legacy = SpdParser.Parse(ddr3)!;

        Assert.AreEqual("DDR3", legacy.Standard);
        Assert.AreEqual(2048, legacy.CapacityMb);
        Assert.AreEqual("Samsung", legacy.Manufacturer);
        Assert.AreEqual("M393B2G70DB0-YK0", legacy.PartNumber);
        Assert.AreEqual(13, legacy.CasLatency);
        Assert.AreEqual(26, legacy.Trfc);
        Assert.AreEqual(10, legacy.Twr);
        Assert.AreEqual(30, legacy.Tfaw);
        Assert.IsTrue(legacy.Ecc);
        Assert.AreEqual("UDIMM", legacy.ModuleType);
        Assert.IsNull(SpdParser.Parse(new byte[128]));
        ddr4[2] = 0xAA;
        Assert.IsNull(SpdParser.Parse(ddr4));
    }

    [TestMethod]
    public void MemoryTesterRunsPatternsWithoutErrors()
    {
        byte[] buffer = new byte[1 << 20];

        MemoryTestResult result = MemoryTester.Run(buffer, passes: 2);

        Assert.AreEqual(0, result.Errors);
        Assert.AreEqual(2, result.Passes);
        Assert.AreEqual((ulong)buffer.Length * 2 * 5, result.BytesTested);
        Assert.IsTrue(result.MegabytesPerSecond > 0);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => MemoryTester.Run(buffer, 0));
        Assert.ThrowsExactly<ArgumentException>(() => MemoryTester.Run([]));
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            MemoryTester.Run(buffer, 1, 1, new CancellationToken(true)));
    }

    [TestMethod]
    public void SmbiosMemoryParsesArraysAndDevices()
    {
        byte[] table =
        [
            // Type 16: physical memory array, multi-bit ECC, 64 GiB, 2 devices.
            0x10, 0x17, 0x00, 0x01, 0x03, 0x03, 0x06,
            0x00, 0x00, 0x00, 0x04,             // capacity 0x04000000 KB = 64 GiB
            0xFF, 0xFF, 0x02, 0x00,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            // Type 17: 16 GiB, 72-bit over 64-bit (ECC), 2133 MT/s, running 1866.
            0x11, 0x28, 0x00, 0x02, 0x00, 0x01, 0xFF, 0xFF, 0x48, 0x00, 0x40, 0x00,
            0x00, 0x40, 0x09, 0x00, 0x01, 0x02, 0x1A, 0x80, 0x00, 0x55, 0x08,
            0x03, 0x04, 0x05, 0x06, 0x02, 0, 0, 0, 0,
            0x4A, 0x07, 0x50, 0x00, 0x50, 0x00, 0x50, 0x00,
            (byte)'D', (byte)'I', (byte)'M', (byte)'M', (byte)'_', (byte)'A', (byte)'1', 0,
            (byte)'B', (byte)'A', (byte)'N', (byte)'K', (byte)'_', (byte)'0', 0,
            (byte)'S', (byte)'a', (byte)'m', (byte)'s', (byte)'u', (byte)'n', (byte)'g', 0,
            (byte)'S', (byte)'N', (byte)'1', 0,
            (byte)'A', (byte)'T', (byte)'1', 0,
            (byte)'M', (byte)'3', (byte)'9', (byte)'3', (byte)'A', (byte)'2', (byte)'G', (byte)'4', (byte)'0', (byte)'D', (byte)'B', (byte)'0', 0,
            0,
            // End of table.
            0x7F, 0x04, 0x00, 0x00
        ];

        SmbiosMemoryReport report = SmbiosMemory.Parse(table);

        SmbiosMemoryArray array = report.Arrays.Single();
        Assert.AreEqual(6, array.ErrorCorrection); // multi-bit ECC
        Assert.AreEqual(65536, array.MaximumCapacityMb);
        Assert.AreEqual(2, array.DeviceCount);
        SmbiosMemoryDevice device = report.Devices.Single();
        Assert.AreEqual(16384, device.SizeMb);
        Assert.AreEqual("DIMM_A1", device.Locator);
        Assert.AreEqual("BANK_0", device.BankLocator);
        Assert.AreEqual("Samsung", device.Manufacturer);
        Assert.AreEqual("M393A2G40DB0", device.PartNumber);
        Assert.AreEqual(2133, device.SpeedMt);
        Assert.AreEqual(1866, device.ConfiguredSpeedMt);
        Assert.AreEqual(1866, device.EffectiveSpeedMt);
        Assert.AreEqual(64, device.DataWidth);
        Assert.AreEqual(72, device.TotalWidth);
        Assert.AreEqual(0x1A, device.MemoryType); // DDR4
        Assert.IsTrue(device.EccCapable);
        Assert.AreEqual(16384, report.TotalSizeMb);
        Assert.AreEqual(6, report.ErrorCorrection);
        // A truncated table is parsed only up to the last complete structure.
        Assert.AreEqual(0, SmbiosMemory.Parse(table.AsSpan(0, 3)).Devices.Count);
    }

    [TestMethod]
    public void MemoryTimingAnalyzerReadsNumericTimingFields()
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        MemoryTimingReport report = MemoryTimingAnalyzer.Analyze(source);

        Assert.IsTrue(report.Controls.Any(control =>
                control.Prompt is "tRFC" or "CAS Latency" or "tRCD" or "tRAS" or "tRRD" or "tFAW"),
            string.Join(", ", report.Controls.Select(control => control.Prompt)));
    }

    [TestMethod]
    public void MemoryTimingAnalyzerReportsTheLoadedImage()
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        MemoryTimingReport report = MemoryTimingAnalyzer.Analyze(source);

        Assert.IsFalse(report.TimingOverridePresent);
        Assert.IsTrue(report.Controls.Any(control =>
            control.Prompt.Contains("Memory Frequency", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(report.Findings.Any(finding =>
            finding.Contains("No memory timing override", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void MemoryTimingAnalyzerFindsTimingOverrideInTheDataset()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(30))
        {
            byte[] source = File.ReadAllBytes(file);
            MemoryTimingReport report;
            try { report = MemoryTimingAnalyzer.Analyze(source); }
            catch (Exception error) when (error is InvalidDataException or ArgumentException) { continue; }
            if (!report.TimingOverridePresent) continue;
            MemoryTimingControl control = report.Controls.First(item => item.TimingOverride);
            Assert.IsTrue(control.QuestionId > 0 && control.FormId > 0);
            Assert.AreEqual("IntelSetup", control.StoreName);
            return;
        }
        Assert.Inconclusive("no image with a timing override control found");
    }

    [TestMethod]
    public void MemoryTimingAnalyzerDistinguishesAHiddenTimingOverride()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(30))
        {
            byte[] source = File.ReadAllBytes(file);
            MemoryTimingReport report;
            try { report = MemoryTimingAnalyzer.Analyze(source); }
            catch (Exception error) when (error is InvalidDataException or ArgumentException) { continue; }
            MemoryTimingControl? control = report.Controls.FirstOrDefault(item => item.TimingOverride && item.Hidden);
            if (control is null) continue;
            Assert.IsTrue(control.Suppressed || control.GrayedOut || control.Disabled);
            Assert.IsTrue(control.SuppressExpressionOffset > 0 && control.SuppressExpressionLength > 0);
            Assert.IsTrue(control.SuppressIsSingleEqIdVal);
            Assert.IsTrue(control.SuppressQuestionId != 0 && control.SuppressQuestionId != 0xFFFF);
            Assert.IsTrue(report.Findings.Any(finding =>
                finding.Contains("exists but is hidden", StringComparison.Ordinal)));
            return;
        }
        Assert.Inconclusive("no hidden timing override found");
    }

    [TestMethod]
    public void MemoryTimingUnlockNeutralizesAHiddenSuppressIf()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(30))
        {
            byte[] source = File.ReadAllBytes(file);
            MemoryTimingUnlockPlan plan;
            try { plan = MemoryTimingUnlock.Plan(source); }
            catch (Exception error) when (error is InvalidDataException or ArgumentException) { continue; }
            if (!plan.CanApply) continue;
            byte[] unlocked;
            try { unlocked = MemoryTimingUnlock.Apply(source); }
            catch (InvalidDataException) { continue; }
            Assert.AreEqual(source.Length, unlocked.Length);
            Assert.IsFalse(unlocked.AsSpan().SequenceEqual(source));
            // The written condition now references the impossible question id,
            // so a second plan finds nothing patchable.
            Assert.IsFalse(MemoryTimingUnlock.Plan(unlocked).CanApply);
            MemoryTimingReport report = MemoryTimingAnalyzer.Analyze(unlocked);
            Assert.IsTrue(report.Controls.Any(control => control.TimingOverride));
            Assert.IsTrue(BiosImageLoader.Analyze(unlocked).Regions.Count > 0);
            return;
        }
        Assert.Inconclusive("no timing module could be unlocked in place");
    }

    [TestMethod]
    public void BootDiagnosticsParseThePublishedRecord()
    {
        byte[] payload = new byte[IntelEngineBootDiagnostics.HeaderLength + 5];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, IntelEngineBootDiagnostics.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), IntelEngineBootDiagnostics.Version);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(6), 5);
        "hello"u8.CopyTo(payload.AsSpan(IntelEngineBootDiagnostics.HeaderLength));

        Assert.IsTrue(IntelEngineBootDiagnostics.TryParse(payload, out string text));
        Assert.AreEqual("hello", text);
        ushort currentVersion = IntelEngineBootDiagnostics.Version;
        Assert.AreEqual((ushort)2, currentVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), IntelEngineBootDiagnostics.LegacyVersion);
        Assert.IsTrue(IntelEngineBootDiagnostics.TryParse(payload, out text));
        Assert.AreEqual("hello", text);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), 3);
        Assert.IsFalse(IntelEngineBootDiagnostics.TryParse(payload, out _));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), IntelEngineBootDiagnostics.Version);
        // A truncated record, a wrong magic, an oversized length and a zero length are all rejected.
        Assert.IsFalse(IntelEngineBootDiagnostics.TryParse(payload.AsSpan(0, 9), out _));
        payload[0] ^= 0xFF;
        Assert.IsFalse(IntelEngineBootDiagnostics.TryParse(payload, out _));
        payload[0] ^= 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(6), 6);
        Assert.IsFalse(IntelEngineBootDiagnostics.TryParse(payload, out _));
        byte[] oversized = new byte[IntelEngineBootDiagnostics.HeaderLength + 8];
        BinaryPrimitives.WriteUInt32LittleEndian(oversized, IntelEngineBootDiagnostics.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(oversized.AsSpan(4), IntelEngineBootDiagnostics.Version);
        BinaryPrimitives.WriteUInt16LittleEndian(oversized.AsSpan(6), IntelEngineBootDiagnostics.TextCapacity + 1);
        Assert.IsFalse(IntelEngineBootDiagnostics.TryParse(oversized, out _));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(6), 0);
        Assert.IsFalse(IntelEngineBootDiagnostics.TryParse(payload, out _));
    }

    [TestMethod]
    public void EngineUpdateLibraryOffersOnlyTheMatchingBranch()
    {
        EngineUpdateChoices sps = EngineUpdateLibrary.PackagesFor(IntelEngineFirmwareFamily.ServerPlatformServices);
        Assert.AreEqual(1, sps.Sps.Count);
        Assert.AreEqual(0, sps.Me.Count);
        EngineUpdateChoices me = EngineUpdateLibrary.PackagesFor(IntelEngineFirmwareFamily.ManagementEngine);
        Assert.AreEqual(0, me.Sps.Count);
        Assert.AreEqual(1, me.Me.Count);
        EngineUpdateChoices unknown = EngineUpdateLibrary.PackagesFor(IntelEngineFirmwareFamily.Unknown);
        Assert.AreEqual(0, unknown.Sps.Count);
        Assert.AreEqual(0, unknown.Me.Count);
    }

    [TestMethod]
    public async Task EngineUpdateLibraryBuildsAnEmbeddedSpsUpdate()
    {
        byte[] current = await ReadSpsFixtureRegionAsync();
        EngineUpdatePackage package = EngineUpdateLibrary.SpsPackages.Single();

        byte[] updated = EngineUpdateLibrary.BuildSpsUpdate(current, package);

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(updated, 0);
        Assert.AreEqual("3.1.3.121", report.Version);
        Assert.AreEqual(package.Version, report.Version);
        Assert.IsTrue(IntelEngineRegionVerifier.Verify(updated).Valid);
        Assert.AreEqual(current.Length, updated.Length);
    }

    private static async Task<byte[]> ReadSpsFixtureRegionAsync()
    {
        byte[] source = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        IntelEngineFirmwareReport report = BiosImageLoader.Analyze(source).IntelEngineFirmware;
        return source.AsSpan((int)report.RegionOffset, (int)report.RegionLength).ToArray();
    }

    private static void AssertSps3ModuleInventory(IntelEngineFirmwareReport report)
    {
        IntelEnginePartition ftpr = report.Partitions.Single(partition => partition.Name == "FTPR");
        IntelEnginePartition opr1 = report.Partitions.Single(partition => partition.Name == "OPR1");
        IntelEngineModule[] bootModules = report.Modules.Where(module =>
            module.HeaderOffset >= ftpr.Offset && module.HeaderOffset < ftpr.Offset + ftpr.Size).ToArray();
        IntelEngineModule[] operationalModules = report.Modules.Where(module =>
            module.HeaderOffset >= opr1.Offset && module.HeaderOffset < opr1.Offset + opr1.Size).ToArray();

        Assert.AreEqual(14, report.ModuleCount);
        Assert.HasCount(1, bootModules);
        Assert.AreEqual("BUP", bootModules[0].Name);
        Assert.HasCount(13, operationalModules);
        CollectionAssert.AreEquivalent(new[] { "BUP", "KERNEL", "POLICY", "HOSTCOMM", "ICCMOD", "ASA",
            "HOTHAM", "BASEEXT", "SC", "NM", "DENGATE", "PTASCUPS", "MCTP" },
            operationalModules.Select(module => module.Name).ToArray());
        IntelEngineModule[] huffman = operationalModules.Where(module => module.Compression == 1).ToArray();
        Assert.HasCount(12, huffman);
        Assert.IsTrue(huffman.All(module => module.Size == 0 && module.Offset == opr1.Offset + 0x840));
        Assert.IsTrue(report.Modules.All(module => module.LoadAddress != 0));
    }

    [TestMethod]
    [DataRow(0x81000 + 0x18, uint.MaxValue)] // Manifest extends beyond OPR1.
    [DataRow(0x81000 + 0x20, 14u)] // Module table extends beyond the manifest.
    [DataRow(0x81000 + 0x290 + 0x40, 0u)] // Uncompressed BUP cannot have zero size.
    [DataRow(0x81000 + 0x2F0 + 0x38, 0x200000u)] // Huffman offset outside OPR1.
    [DataRow(0x81840, 0u)] // Missing LLUT signature.
    public async Task CorruptSps3OperationalModuleInventoryFailsClosed(int offset, uint value)
    {
        byte[] source = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        IntelEngineFirmwareReport original = BiosImageLoader.Analyze(source).IntelEngineFirmware;
        AssertSps3ModuleInventory(original);
        byte[] engine = source.AsSpan((int)original.RegionOffset, (int)original.RegionLength).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(offset), value);

        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(engine, original.RegionOffset);

        Assert.AreEqual(IntelEngineFirmwareFamily.ServerPlatformServices, report.Family);
        Assert.HasCount(1, report.Modules);
        Assert.AreEqual("BUP", report.Modules[0].Name);
        Assert.AreEqual(0x21290L, report.Modules[0].HeaderOffset);
    }

    [TestMethod]
    public async Task OptionalDatasetIntelMe9ImageHasRealPartitionAndModuleInventory()
    {
        string root = Environment.GetEnvironmentVariable("XEON_ME_DATASET_ROOT") ??
            @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18";
        string path = Path.Combine(root, "images",
            "0307E5FFCE3A9981334D7EB19B13CAEED61AB8074212943438B4A423B5D2A9B8.24c");
        if (!File.Exists(path))
        {
            Assert.Inconclusive("Optional ME 9.x dataset image is absent.");
        }

        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage image = BiosImageLoader.Analyze(source);
        IntelEngineFirmwareReport report = image.IntelEngineFirmware;

        Assert.AreEqual(IntelEngineFirmwareFamily.ManagementEngine, report.Family);
        Assert.AreEqual("9.1.37.1002", report.Version);
        Assert.AreEqual(20u, report.PartitionTable?.DeclaredPartitionCount);
        Assert.AreEqual(9, report.PartitionCount);
        Assert.AreEqual(11, report.ModuleCount);
        Assert.IsTrue(report.Partitions.All(partition => partition.Offset + partition.Size <= report.RegionLength));
        Assert.IsTrue(report.Modules.Any(module => module.Name == "BUP"));

        IntelEngineCatalogEntry? entry = IntelEngineCatalog.FromImage(source, image);
        Assert.IsNotNull(entry);
        Assert.AreEqual("ME", entry.Family);
        Assert.AreEqual(report.Version, entry.Version);
        Assert.AreEqual(report.RegionSha256, entry.Sha256);
        Assert.AreEqual(report.PartitionCount, entry.PartitionCount);
        Assert.AreEqual(report.ModuleCount, entry.ModuleCount);
    }

    internal static byte[] SyntheticIntelEngine(int fptOffset, int count)
    {
        byte[] engine = new byte[0x1000];
        Span<byte> header = engine.AsSpan(fptOffset, 0x20);
        "$FPT"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)count);
        header[8] = 0x20;
        header[9] = 0x10;
        header[10] = (byte)(fptOffset + 0x20);
        Span<byte> first = engine.AsSpan(fptOffset + 0x20, 0x20);
        "FTPR"u8.CopyTo(first);
        "OSID"u8.CopyTo(first[4..]);
        BinaryPrimitives.WriteUInt32LittleEndian(first[8..], 0x100);
        BinaryPrimitives.WriteUInt32LittleEndian(first[12..], 0x800);
        if (count == 2)
        {
            Span<byte> second = engine.AsSpan(fptOffset + 0x40, 0x20);
            "MFS"u8.CopyTo(second);
            "OSID"u8.CopyTo(second[4..]);
            BinaryPrimitives.WriteUInt32LittleEndian(second[8..], 0x900);
            BinaryPrimitives.WriteUInt32LittleEndian(second[12..], 0x700);
        }
        UpdateSyntheticFptChecksum(engine, fptOffset);
        return engine;
    }

    private static void UpdateSyntheticFptChecksum(byte[] engine, int fptOffset)
    {
        engine[fptOffset + 0x0B] = 0;
        int checksum = 0;
        foreach (byte value in engine.AsSpan(0, fptOffset + 0x20))
        {
            checksum += value;
        }
        engine[fptOffset + 0x0B] = unchecked((byte)-checksum);
    }

    internal static void AddSyntheticMe9Modules(byte[] engine)
    {
        Span<byte> ftpr = engine.AsSpan(0x100, 0x800);
        BinaryPrimitives.WriteUInt32LittleEndian(ftpr[4..], 0x284 / 4);
        BinaryPrimitives.WriteUInt32LittleEndian(ftpr[0x10..], 0x8086);
        BinaryPrimitives.WriteUInt32LittleEndian(ftpr[0x18..], 0x350 / 4);
        "$MN2"u8.CopyTo(ftpr[0x1C..]);
        BinaryPrimitives.WriteUInt32LittleEndian(ftpr[0x20..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(ftpr[0x24..], 9);
        BinaryPrimitives.WriteUInt16LittleEndian(ftpr[0x26..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ftpr[0x28..], 37);
        BinaryPrimitives.WriteUInt16LittleEndian(ftpr[0x2A..], 1002);
        "FTPR"u8.CopyTo(ftpr[0x284..]);
        Span<byte> first = ftpr.Slice(0x290, 0x60);
        "$MMEROMP"u8.CopyTo(first);
        BinaryPrimitives.WriteUInt32LittleEndian(first[0x38..], 0x400);
        BinaryPrimitives.WriteUInt32LittleEndian(first[0x40..], 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(first[0x50..], 0x10);
        "LLUT"u8.CopyTo(ftpr[0x400..]);
        Span<byte> second = ftpr.Slice(0x2F0, 0x60);
        "$MMEUPDATE"u8.CopyTo(second);
        BinaryPrimitives.WriteUInt32LittleEndian(second[0x38..], 0x500);
        BinaryPrimitives.WriteUInt32LittleEndian(second[0x40..], 0x100);
        BinaryPrimitives.WriteUInt32LittleEndian(second[0x50..], 0x20);
    }

    [TestMethod]
    public async Task NalexUptImageKeepsBiosAndBoardIdentityWhenFirmwareLayoutMoves()
    {
        string path = RepositoryTestFiles.Find(
            "tests", "TurboUnlock", "ForeignCleanup", "8DPV11_nalex_upt.bin");
        byte[] data = await File.ReadAllBytesAsync(path);

        BiosImage image = BiosImageLoader.Analyze(data);

        Assert.AreEqual("American Megatrends, Inc.", image.FirmwareIdentity.BiosManufacturer);
        Assert.AreEqual("X9F8P Ver:003", image.FirmwareIdentity.BiosVersion);
        Assert.AreEqual("09/06/2022", image.FirmwareIdentity.BiosReleaseDate);
        Assert.AreEqual("Huananzhi", image.FirmwareIdentity.BoardManufacturer);
        Assert.AreEqual("X99-F8D Plus", image.FirmwareIdentity.BoardName);
        Assert.IsNull(image.FirmwareIdentity.BoardVersion);
        Assert.IsNull(image.FirmwareIdentity.BoardSerialNumber);
    }

    [TestMethod]
    public void RejectsEmpty() => Assert.Throws<InvalidDataException>(() => BiosImageLoader.Analyze([]));

    [TestMethod]
    public void RandomFileIsNotBios() =>
        Assert.AreEqual(ImageKind.Unknown, BiosImageLoader.Analyze([1, 2, 3, 4]).Kind);

    [TestMethod]
    public void StrictValidationAcceptsStructurallyValidFirmwareImage() =>
        BiosImageLoader.EnsureValidBiosImage(BiosImageLoader.Analyze(Image()));

    [TestMethod]
    public async Task VerifiedReadRejectsReplacementAndOversizedImages()
    {
        string path = TemporaryBiosPath();
        try
        {
            byte[] source = Image();
            await File.WriteAllBytesAsync(path, source);
            BiosImage image = await BiosImageLoader.LoadAsync(path);
            CollectionAssert.AreEqual(source, await BiosImageLoader.ReadVerifiedBytesAsync(image));

            source[^1] ^= 1;
            await File.WriteAllBytesAsync(path, source);
            IOException changed = await Assert.ThrowsExactlyAsync<IOException>(() =>
                BiosImageLoader.ReadVerifiedBytesAsync(image));
            Assert.AreEqual(OperationError.OutputVerification, changed.Message);

            using (var stream = File.OpenWrite(path))
            {
                stream.SetLength(BiosImageLoader.MaxImageBytes + 1L);
            }
            InvalidDataException oversized = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                BiosImageLoader.ReadVerifiedBytesAsync(image));
            Assert.AreEqual(FirmwareValidationError.ImageSize, oversized.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void StrictValidationRejectsStructurallyInvalidFullSizeInput()
    {
        byte[] data = new byte[BiosImageLoader.MinBiosImageBytes];
        Array.Fill(data, (byte)0xA5);
        BiosImage image = BiosImageLoader.Analyze(data);
        InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
            BiosImageLoader.EnsureValidBiosImage(image));
        Assert.AreEqual(FirmwareValidationError.NotBiosImage, error.Message);
    }

    [TestMethod]
    public void StrictValidationRejectsUndersizedInput()
    {
        BiosImage image = BiosImageLoader.Analyze([1, 2, 3, 4]);
        InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
            BiosImageLoader.EnsureValidBiosImage(image));
        Assert.AreEqual(FirmwareValidationError.ImageSize, error.Message);
    }

    [TestMethod]
    public void StrictValidationRejectsUnknownFirmwareFileSystem()
    {
        byte[] data = Image();
        new Guid("11111111-2222-3333-4444-555555555555").TryWriteBytes(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeFileSystemOffset));
        RecalculateVolumeChecksum(data);
        BiosImage image = BiosImageLoader.Analyze(data);
        Assert.Throws<InvalidDataException>(() => BiosImageLoader.EnsureValidBiosImage(image));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void StrictValidationChecksChecksumWithNonzeroResetVector(bool validChecksum)
    {
        byte[] data = Image();
        data[0] = 0xEB;
        data[1] = 0xCE;
        if (validChecksum)
        {
            RecalculateVolumeChecksum(data);
        }

        BiosImage image = BiosImageLoader.Analyze(data);

        Assert.HasCount(1, image.Volumes);
        Assert.AreEqual(validChecksum, image.Volumes[0].HeaderChecksumValid);
        if (validChecksum)
        {
            BiosImageLoader.EnsureValidBiosImage(image);
        }
        else
        {
            InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
                BiosImageLoader.EnsureValidBiosImage(image));
            Assert.AreEqual(FirmwareValidationError.VolumeChecksum, error.Message);
        }
    }

    [TestMethod]
    public void StrictValidationRejectsInvalidBlockMap()
    {
        byte[] data = Image();
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeBlockMapOffset), 2);
        RecalculateVolumeChecksum(data);
        BiosImage image = BiosImageLoader.Analyze(data);
        CollectionAssert.Contains(image.Issues.ToArray(), FirmwareValidationError.InvalidVolume);
        Assert.Throws<InvalidDataException>(() => BiosImageLoader.EnsureValidBiosImage(image));
    }

    [TestMethod]
    public void SupportedPickerExtensionsAreExplicitAndNormalized()
    {
        Assert.IsTrue(BiosImageLoader.SupportedFileExtensions.Count > 0);
        Assert.IsTrue(BiosImageLoader.SupportedFileExtensions.All(extension =>
            extension.StartsWith(".", StringComparison.Ordinal) && extension == extension.ToLowerInvariant()));
        CollectionAssert.Contains(BiosImageLoader.SupportedFileExtensions.ToArray(), ".bin");
        CollectionAssert.Contains(BiosImageLoader.SupportedFileExtensions.ToArray(), ".rom");
        Assert.IsTrue(BiosImageLoader.HasSupportedFileExtension("firmware.BIN"));
        Assert.IsTrue(BiosImageLoader.HasSupportedFileExtension("firmware.rom"));
        Assert.IsFalse(BiosImageLoader.HasSupportedFileExtension("firmware.bin.txt"));
        Assert.IsFalse(BiosImageLoader.HasSupportedFileExtension("firmware"));
        Assert.IsFalse(BiosImageLoader.HasSupportedFileExtension(null));
    }

    [TestMethod]
    public void TruncatedVolumeIsReported()
    {
        byte[] truncated = Image()[..512];
        BiosImage result = BiosImageLoader.Analyze(truncated);
        Assert.IsEmpty(result.Volumes);
        CollectionAssert.Contains(result.Issues.ToArray(), FirmwareValidationError.InvalidVolume);
    }

    [TestMethod]
    public void OverflowLengthCannotEscapeBounds()
    {
        byte[] data = Image();
        BinaryPrimitives.WriteUInt64LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeLengthOffset), ulong.MaxValue);
        Assert.IsEmpty(BiosImageLoader.Analyze(data).Volumes);
    }

    [TestMethod]
    public void BadChecksumIsNotAcceptedAsHealthy()
    {
        byte[] data = Image();
        data[UefiFirmwareSpecification.FirmwareVolumeChecksumOffset] ^= 1;
        Assert.IsFalse(BiosImageLoader.Analyze(data).Volumes[0].HeaderChecksumValid);
    }

    [TestMethod]
    public void IntelDescriptorRegionsUseRelativeOffsets()
    {
        int descriptorBytes = IntelFlashDescriptorSpecification.DescriptorWindowBytes;
        int biosBytes = 3 * descriptorBytes;
        byte[] data = new byte[descriptorBytes + biosBytes];
        WriteDescriptorHeader(data, regionCount: 2);
        WriteDescriptorRegion(data, 0, startBlock: 0, endBlock: 0);
        WriteDescriptorRegion(data, 1, startBlock: 1, endBlock: 3);
        Image(biosBytes).CopyTo(data, descriptorBytes);

        BiosImage result = BiosImageLoader.Analyze(data);

        Assert.AreEqual(ImageKind.IntelSpiImage, result.Kind);
        Assert.HasCount(2, result.Regions);
        Assert.AreEqual((long)descriptorBytes, result.Regions[1].Offset);
        Assert.IsEmpty(result.Issues);
    }

    [TestMethod]
    public void WellsburgSixRegionDescriptorIsAccepted()
    {
        byte[] data = new byte[BiosImageLoader.MinBiosImageBytes];
        WriteDescriptorHeader(data, regionCount: 6);
        WriteDescriptorRegion(data, 0, startBlock: 0, endBlock: 0);
        uint biosEndBlock = checked((uint)(data.Length / (1 << IntelFlashDescriptorSpecification.RegionAddressShift) - 1));
        WriteDescriptorRegion(data, 1, startBlock: 1, endBlock: biosEndBlock);
        for (int index = 2; index < 6; index++)
        {
            WriteDisabledDescriptorRegion(data, index);
        }
        Image(data.Length - IntelFlashDescriptorSpecification.DescriptorWindowBytes)
            .CopyTo(data, IntelFlashDescriptorSpecification.DescriptorWindowBytes);

        BiosImage result = BiosImageLoader.Analyze(data);

        Assert.AreEqual(ImageKind.IntelSpiImage, result.Kind);
        Assert.HasCount(2, result.Regions);
        Assert.IsFalse(result.Issues.Contains(FirmwareValidationError.InvalidDescriptor));
        BiosImageLoader.EnsureValidBiosImage(result);
    }

    [TestMethod]
    public void DescriptorCannotReferencePastEnd()
    {
        byte[] data = new byte[IntelFlashDescriptorSpecification.DescriptorWindowBytes];
        WriteDescriptorHeader(data, regionCount: 1);
        WriteDescriptorRegion(data, 0, startBlock: 0, endBlock: 1);

        CollectionAssert.Contains(
            BiosImageLoader.Analyze(data).Issues.ToArray(),
            FirmwareValidationError.RegionOutsideImage);
    }

    [TestMethod]
    public void CapsuleRetainsContainerOffsets()
    {
        int payloadBytes = IntelFlashDescriptorSpecification.DescriptorWindowBytes;
        byte[] data = new byte[SyntheticCapsuleHeaderBytes + payloadBytes];
        UefiFirmwareSpecification.CapsuleGuids[0].TryWriteBytes(data);
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.CapsuleHeaderSizeOffset),
            SyntheticCapsuleHeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.CapsuleImageSizeOffset),
            checked((uint)data.Length));
        Image(payloadBytes).CopyTo(data, SyntheticCapsuleHeaderBytes);

        BiosImage image = BiosImageLoader.Analyze(data);

        Assert.AreEqual(ImageKind.Capsule, image.Kind);
        Assert.AreEqual((long)SyntheticCapsuleHeaderBytes, image.Volumes[0].Offset);
    }

    [TestMethod]
    public void ArbitraryInputDoesNotThrowOrHang()
    {
        var random = new Random(481);
        for (int length = 1; length < 10000; length += 73)
        {
            byte[] data = new byte[length];
            random.NextBytes(data);
            _ = BiosImageLoader.Analyze(data);
        }
    }

    [TestMethod]
    public void TranslationsHaveCompleteKeyParityAndSystemFallback()
    {
        var baseline = new LocalizationCatalog(LocalizationCatalog.DefaultCulture);
        Assert.IsTrue(LocalizationCatalog.SupportedCultures.Count > 0);
        foreach (string culture in LocalizationCatalog.SupportedCultures)
        {
            string path = RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Localization", culture + ".json");
            using var resource = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            string[] names = resource.RootElement.EnumerateObject().Select(property => property.Name).ToArray();
            CollectionAssert.AllItemsAreUnique(names, culture);

            var catalog = new LocalizationCatalog(culture);
            CollectionAssert.AreEquivalent(baseline.Keys.ToArray(), catalog.Keys.ToArray());
            foreach (string key in baseline.Keys)
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(catalog[key]));
            }
            foreach (string navigationKey in new[] { "NavSource", "NavAnalysis", "NavSecureBoot", "NavDrivers" })
            {
                Assert.IsFalse(StartsWithSectionNumber(catalog[navigationKey]));
            }
        }

        Assert.AreEqual(LocalizationCatalog.DefaultCulture, new LocalizationCatalog("de-DE").Language);
        Assert.AreEqual("ru-RU", new LocalizationCatalog("ru-UA").Language);
        Assert.AreEqual("uk-UA", new LocalizationCatalog("uk-RU").Language);
        Assert.AreEqual("zh-CN", new LocalizationCatalog("zh-Hant").Language);
        Assert.AreEqual("uk-UA", new LocalizationCatalog("uk-RU").Culture.Name);
    }

    [TestMethod]
    public async Task TwoMatchingReadsAreSavedAndLoaded()
    {
        string path = TemporaryBiosPath();
        try
        {
            var provider = new Reader(Image(), Image());
            VerifiedFirmwareDump result = await VerifiedDump.CreateAsync(provider, path);
            Assert.AreEqual(2, provider.Reads);
            Assert.AreEqual(Path.GetFullPath(path), result.Image.FilePath);
            Assert.AreEqual(result.Image.Sha256, (await BiosImageLoader.LoadAsync(path)).Sha256);
            Assert.AreEqual(FirmwareReadScope.BiosRegion, result.Scope);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task FullSpiBackupRequiredRejectsBiosOnlyDump()
    {
        string path = TemporaryBiosPath();
        var provider = new Reader(Image(), Image());
        IOException error = await Assert.ThrowsAsync<IOException>(() =>
            VerifiedDump.CreateAsync(provider, path, requiredScope: FirmwareReadScope.FullSpi));
        Assert.AreEqual(OperationError.ReadProtected, error.Message);
        Assert.AreEqual(1, provider.Reads);
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task MismatchedReadsNeverPublishAnImage()
    {
        string path = TemporaryBiosPath();
        byte[] changed = Image();
        changed[100] = 1;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            VerifiedDump.CreateAsync(new Reader(Image(), changed), path));
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task MalformedMatchingDumpsAreRejected()
    {
        string path = TemporaryBiosPath();
        byte[] malformed = new byte[BiosImageLoader.MinBiosImageBytes];
        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            VerifiedDump.CreateAsync(new Reader(malformed, malformed), path));
        Assert.AreEqual(OperationError.DumpNotBiosImage, error.Message);
        Assert.AreEqual(FirmwareReadScope.BiosRegion, error.Data["Dump.Scope"]);
        Assert.AreEqual(BiosImageLoader.MinBiosImageBytes, error.Data["Dump.Size"]);
        Assert.AreEqual(new string('0', 128), error.Data["Dump.Head64"]);
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task ExistingFileIsNeverOverwritten()
    {
        string path = TemporaryBiosPath();
        try
        {
            await File.WriteAllTextAsync(path, "preserve");
            await Assert.ThrowsAsync<IOException>(() =>
                VerifiedDump.CreateAsync(new Reader(Image(), Image()), path));
            Assert.AreEqual("preserve", await File.ReadAllTextAsync(path));
            Assert.IsEmpty(Directory.GetFiles(
                Path.GetDirectoryName(path)!,
                Path.GetFileName(path) + ".*.partial"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task CancelledDumpLeavesNoOutput()
    {
        string path = TemporaryBiosPath();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            VerifiedDump.CreateAsync(
                new Reader(Image(), Image()),
                path,
                cancellationToken: cancellation.Token));
        Assert.IsFalse(File.Exists(path));
    }

    private static string TemporaryBiosPath() =>
        Path.Combine(Path.GetTempPath(), Guid.NewGuid() + BiosImageLoader.SupportedFileExtensions[0]);

    private static void RecalculateVolumeChecksum(byte[] data)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeChecksumOffset), 0);
        int headerLength = BinaryPrimitives.ReadUInt16LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeHeaderLengthOffset));
        uint sum = 0;
        for (int offset = 0; offset < headerLength; offset += sizeof(ushort))
        {
            sum += BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
        }
        BinaryPrimitives.WriteUInt16LittleEndian(
            data.AsSpan(UefiFirmwareSpecification.FirmwareVolumeChecksumOffset),
            unchecked((ushort)-sum));
    }

    private static void WriteDescriptorHeader(byte[] data, int regionCount)
    {
        if (regionCount is < 1 or > IntelFlashDescriptorSpecification.MaximumRegionCount)
        {
            throw new ArgumentOutOfRangeException(nameof(regionCount));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(IntelFlashDescriptorSpecification.SignatureOffset),
            IntelFlashDescriptorSpecification.Signature);
        uint regionTableBase = checked((uint)(
            IntelFlashDescriptorSpecification.MinimumRegionTableOffset /
            IntelFlashDescriptorSpecification.RegionTableAddressUnitBytes));
        uint flashMap0 =
            (regionTableBase << IntelFlashDescriptorSpecification.RegionBaseFieldShift) |
            (checked((uint)(regionCount - IntelFlashDescriptorSpecification.RegionCountBias)) <<
             IntelFlashDescriptorSpecification.RegionCountFieldShift);
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(IntelFlashDescriptorSpecification.FlashMap0Offset),
            flashMap0);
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

    private static void WriteDisabledDescriptorRegion(byte[] data, int index) =>
        WriteDescriptorRegion(
            data,
            index,
            IntelFlashDescriptorSpecification.RegionAddressFieldMask,
            0);

    private static bool StartsWithSectionNumber(string value) =>
        value.Length >= 2 && char.IsDigit(value[0]) && value[1] == '.';

    private sealed class Reader(byte[] first, byte[] second) : IFirmwareReader
    {
        public int Reads { get; private set; }
        public FirmwareCapabilities Capabilities => new(true, false, FirmwareReadScope.BiosRegion);

        public FirmwareReadSnapshot ReadFirmware(IProgress<double>? progress, CancellationToken cancellationToken)
        {
            _ = progress;
            cancellationToken.ThrowIfCancellationRequested();
            byte[] data = ++Reads == 1 ? first : second;
            return new FirmwareReadSnapshot(
                data,
                FirmwareReadScope.BiosRegion,
                [new FirmwareRegionReadStatus(FlashRegionKind.BIOS, 0, data.Length, true)]);
        }
    }

    [TestMethod]
    public void CleanerPlanClassifiesMeModules()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(10))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            if (report.Family != IntelEngineFirmwareFamily.ManagementEngine || report.Modules.Count == 0) continue;
            Assert.IsTrue(report.Modules.All(module => module.Size > 0));
            Assert.IsTrue(report.Modules.All(module => module.Compression is 0 or 1 or 2));
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            IntelEngineCleanPlan plan = IntelEngineCleaner.Plan(
                source.AsSpan((int)region.Offset, (int)region.Length));
            Assert.IsTrue(plan.KeptModules.All(name => name is "BUP" or "ROMP"));
            Assert.IsTrue(plan.RemovedModules.Count > 0);
            CollectionAssert.AreEquivalent(
                report.Modules.Select(module => module.Name).Distinct().Order().ToArray(),
                plan.KeptModules.Concat(plan.RemovedModules).Order().ToArray());
            return;
        }
        Assert.Inconclusive("no ME image found in the dataset sample");
    }

    [TestMethod]
    public void CleanerPlanRejectsSpsAndPlaceholders()
    {
        byte[] sps = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        BiosImage bios = BiosImageLoader.Analyze(sps);
        FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            IntelEngineCleaner.Plan(sps.AsSpan((int)region.Offset, (int)region.Length)));
        byte[] placeholder = new byte[0x100000];
        Array.Fill(placeholder, byte.MaxValue);
        Assert.ThrowsExactly<InvalidDataException>(() => IntelEngineCleaner.Plan(placeholder));
    }

    [TestMethod]
    public void FptHeaderChecksumMakesTheHeaderSumZero()
    {
        byte[] header = new byte[0x30];
        "$FPT"u8.CopyTo(header);
        header[0x10] = 0x12;
        header[0x0B] = 0xAB; // stale value must be replaced ($FPT is at 0 here)
        IntelEngineCleaner.CorrectFptChecksum(header);
        // $FPT at 0: the checksum covers the 0x20-byte header.
        Assert.AreEqual(0, header.AsSpan(0, 0x20).ToArray().Aggregate(0, (sum, value) => (sum + value) & 0xFF));
        byte corrected = header[0x0B];
        IntelEngineCleaner.CorrectFptChecksum(header);
        Assert.AreEqual(corrected, header[0x0B]);
        Assert.ThrowsExactly<ArgumentException>(() => IntelEngineCleaner.FptHeaderChecksum(new byte[0x20]));
    }

    [TestMethod]
    public void CleanRemovesUncompressedModulesAndIsIdempotent()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(10))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            if (report.Family != IntelEngineFirmwareFamily.ManagementEngine || report.Modules.Count == 0) continue;
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            byte[] original = source.AsSpan((int)region.Offset, (int)region.Length).ToArray();
            byte[] cleaned = IntelEngineCleaner.Clean(original);
            Assert.AreEqual(original.Length, cleaned.Length);
            IntelEngineFirmwareReport after = IntelEngineFirmwareInspector.InspectRegion(cleaned, 0);
            Assert.AreEqual(report.Version, after.Version);
            // me_cleaner keeps only FTPR in the partition table.
            Assert.AreEqual(1, after.PartitionCount);
            CollectionAssert.AreEqual(cleaned, IntelEngineCleaner.Clean(cleaned));
            // Byte parity with me_cleaner.py still differs in the $FPT header:
            // it also edits bytes 0x14, 0x24 and 0x30 (me_cleaner.py:816-829).
            return;
        }
        Assert.Inconclusive("no ME image found in the dataset sample");
    }

    [TestMethod]
    public void CleanMatchesTheOriginalMeCleaner()
    {
        int checkedImages = 0;
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        const string script = @"D:\Experiments\XeonV3Control2\work\reference\me_cleaner\me_cleaner.py";
        if (!Directory.Exists(dataset) || !File.Exists(script)) Assert.Inconclusive("dataset or me_cleaner.py not available");
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(10))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            if (report.Family != IntelEngineFirmwareFamily.ManagementEngine || report.Modules.Count == 0) continue;
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            int offset = (int)region.Offset, length = (int)region.Length;
            byte[] actual = IntelEngineCleaner.Clean(source.AsSpan(offset, length));
            string temp = Path.Combine(Path.GetTempPath(), "me-parity-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                string input = Path.Combine(temp, "in.bin"), output = Path.Combine(temp, "out.bin");
                File.WriteAllBytes(input, source);
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "python", $"\"{script}\" -O \"{output}\" \"{input}\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                })!;
                process.WaitForExit();
                Assert.AreEqual(0, process.ExitCode, "me_cleaner.py failed");
                byte[] expected = File.ReadAllBytes(output).AsSpan(offset, length).ToArray();
                int first = Enumerable.Range(0, expected.Length).FirstOrDefault(index => expected[index] != actual[index], -1);
                Assert.AreEqual(-1, first, $"first difference at region offset 0x{first:X}");
            }
            finally
            {
                Directory.Delete(temp, true);
            }
            if (++checkedImages == 3) return;
        }
        Assert.IsTrue(checkedImages > 0, "no ME image found in the dataset sample");
    }

    [TestMethod]
    public void RegionVerifierAcceptsARealMeRegionAndRejectsPlaceholders()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(10))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            if (report.Family != IntelEngineFirmwareFamily.ManagementEngine || report.Modules.Count == 0) continue;
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            IntelEngineVerification verification =
                IntelEngineRegionVerifier.Verify(source.AsSpan((int)region.Offset, (int)region.Length));
            Assert.IsTrue(verification.Valid, string.Join("; ", verification.Issues));
            Assert.IsTrue(verification.Report.PartitionCount > 0);
            byte[] placeholder = new byte[region.Length];
            Array.Fill(placeholder, byte.MaxValue);
            IntelEngineVerification rejected = IntelEngineRegionVerifier.Verify(placeholder);
            Assert.IsFalse(rejected.Valid);
            Assert.IsTrue(rejected.Issues.Count > 0);
            return;
        }
        Assert.Inconclusive("no ME image found in the dataset sample");
    }

    [TestMethod]
    public void WritePlannerPreparesACleanedRegion()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(10))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            if (report.Family != IntelEngineFirmwareFamily.ManagementEngine || report.Modules.Count == 0) continue;
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            byte[] current = source.AsSpan((int)region.Offset, (int)region.Length).ToArray();
            IntelEngineWritePlan cleaned = IntelEngineWritePlanner.PlanCleaned(current);
            Assert.IsTrue(cleaned.CanWrite, string.Join("; ", cleaned.Issues));
            Assert.AreEqual(current.Length, cleaned.Target.Length);
            Assert.IsFalse(IntelEngineWritePlanner.Plan(current, new byte[current.Length]).CanWrite);
            return;
        }
        Assert.Inconclusive("no ME image found in the dataset sample");
    }

    [TestMethod]
    public void EngineUpdateSourceAcceptsBareRegionOrFullImage()
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        BiosImage bios = BiosImageLoader.Analyze(source);
        FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
        byte[] expected = source.AsSpan((int)region.Offset, (int)region.Length).ToArray();

        CollectionAssert.AreEqual(expected, IntelEngineUpdateSource.Resolve(source, (int)region.Length));
        CollectionAssert.AreEqual(expected, IntelEngineUpdateSource.Resolve(expected, (int)region.Length));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            IntelEngineUpdateSource.Resolve(source, (int)region.Length + 0x1000));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            IntelEngineUpdateSource.Resolve(source, 0));
    }

    [TestMethod]
    public void WritePlannerAcceptsADifferentValidEngineAsUpdate()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        var first = new Dictionary<IntelEngineFirmwareFamily, byte[]>();
        var second = new Dictionary<IntelEngineFirmwareFamily, byte[]>();
        foreach (string file in Directory.GetFiles(dataset, "*.bin"))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            IntelEngineFirmwareFamily family = report.Family;
            if (family is not (IntelEngineFirmwareFamily.ManagementEngine or
                IntelEngineFirmwareFamily.ServerPlatformServices) || report.Modules.Count == 0) continue;
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            byte[] bytes = source.AsSpan((int)region.Offset, (int)region.Length).ToArray();
            if (!first.TryGetValue(family, out byte[]? current))
            {
                first[family] = bytes;
            }
            else if (bytes.Length == current.Length &&
                     !bytes.AsSpan().SequenceEqual(current) &&
                     !second.ContainsKey(family))
            {
                second[family] = bytes;
            }
            if (second.Count == 2) break;
        }
        if (second.Count != 2) Assert.Inconclusive("no two distinct Engine images per family in the dataset");
        foreach ((IntelEngineFirmwareFamily family, byte[] target) in second)
        {
            IntelEngineWritePlan plan = IntelEngineWritePlanner.Plan(first[family], target);
            Assert.IsTrue(plan.CanWrite, $"{family}: {string.Join("; ", plan.Issues)}");
            CollectionAssert.AreEqual(target, plan.Target);
        }
    }

    [TestMethod]
    public void WritePlannerPreparesACleanedSpsRegion()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        foreach (string file in Directory.GetFiles(dataset, "*.bin"))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            if (report.Family != IntelEngineFirmwareFamily.ServerPlatformServices || report.Modules.Count == 0) continue;
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            byte[] current = source.AsSpan((int)region.Offset, (int)region.Length).ToArray();
            IntelEngineWritePlan cleaned = IntelEngineWritePlanner.PlanCleaned(current);
            Assert.IsTrue(cleaned.CanWrite, string.Join("; ", cleaned.Issues));
            Assert.AreEqual(current.Length, cleaned.Target.Length);
            CollectionAssert.AreEqual(SpsCleaner.Clean(current, new HashSet<string> { "NM" }), cleaned.Target);
            // Cleaning an already cleaned region is idempotent.
            IntelEngineWritePlan again = IntelEngineWritePlanner.PlanCleaned(cleaned.Target);
            Assert.IsTrue(again.CanWrite, string.Join("; ", again.Issues));
            CollectionAssert.AreEqual(cleaned.Target, again.Target);
            // Unknown removal sets are refused for SPS.
            Assert.IsFalse(IntelEngineWritePlanner.PlanCleaned(current,
                new HashSet<string> { "KERNEL" }).CanWrite);
            return;
        }
        Assert.Inconclusive("no SPS image found in the dataset sample");
    }

    [TestMethod]
    public void WritePlannerRejectsATargetFromAnotherEngineFamily()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        byte[]? me = null;
        byte[]? sps = null;
        foreach (string file in Directory.GetFiles(dataset, "*.bin"))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            if (report.Family is not (IntelEngineFirmwareFamily.ManagementEngine or
                IntelEngineFirmwareFamily.ServerPlatformServices) || report.Modules.Count == 0) continue;
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            byte[] regionBytes = source.AsSpan((int)region.Offset, (int)region.Length).ToArray();
            if (report.Family == IntelEngineFirmwareFamily.ManagementEngine) me ??= regionBytes;
            else sps ??= regionBytes;
            if (me is not null && sps is not null) break;
        }
        if (me is null || sps is null) Assert.Inconclusive("no ME and SPS pair found in the dataset sample");
        IntelEngineWritePlan crossed = IntelEngineWritePlanner.Plan(me, sps);
        Assert.IsFalse(crossed.CanWrite);
        Assert.IsTrue(crossed.Issues.Any(issue => issue.Contains("Engine family", StringComparison.Ordinal)),
            string.Join("; ", crossed.Issues));
    }

    [TestMethod]
    public void CleanRejectsACorruptedHuffmanChunkRange()
    {
        const string dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";
        if (!Directory.Exists(dataset)) Assert.Inconclusive("dataset not available");
        foreach (string file in Directory.GetFiles(dataset, "*.bin").Take(10))
        {
            byte[] source = File.ReadAllBytes(file);
            BiosImage bios = BiosImageLoader.Analyze(source);
            IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.Inspect(source, bios.Regions);
            if (report.Family != IntelEngineFirmwareFamily.ManagementEngine || report.Modules.Count == 0) continue;
            FlashRegion region = bios.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
            byte[] original = source.AsSpan((int)region.Offset, (int)region.Length).ToArray();
            IntelEngineModule? huffman = report.Modules.FirstOrDefault(module => module.Compression == 1);
            if (huffman is null) { return; }
            int llut = (int)huffman.Offset;
            byte[] corrupted = original.ToArray();
            // A bogus address base pushes the essential module ranges out of bounds.
            corrupted.AsSpan(llut + 8, 4).Clear();
            Assert.ThrowsExactly<InvalidDataException>(() => IntelEngineCleaner.Clean(corrupted));
            // A corrupted chunk size would collapse every range to chunk 0.
            corrupted = original.ToArray();
            corrupted.AsSpan(llut + 0x30, 4).Fill(0xFF);
            Assert.ThrowsExactly<InvalidDataException>(() => IntelEngineCleaner.Clean(corrupted));
            // A plausible but wrong power of two is rejected by the geometry check.
            corrupted = original.ToArray();
            BitConverter.GetBytes(0x400000u).CopyTo(corrupted, llut + 0x30);
            Assert.ThrowsExactly<InvalidDataException>(() => IntelEngineCleaner.Clean(corrupted));
            return;
        }
        Assert.Inconclusive("no ME image found in the dataset sample");
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(1)]
    public void CleanRejectsHuffmanAddressBaseShiftedByOneChunk(int shift)
    {
        byte[] engine = SyntheticIntelEngine(0x10, 2);
        AddSyntheticMe9Modules(engine);
        const int llut = 0x500;
        const uint chunkSize = 0x400;
        const uint encodedAddressBase = 0x10010000;
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(llut + 4), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(llut + 8), encodedAddressBase);
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(llut + 0x0C), 0x440);
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(llut + 0x10), 0x40);
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(llut + 0x14), 0x700);
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(llut + 0x30), chunkSize);
        // ROMP occupies chunks 8-11, with empty chunks on either side.
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(0x390 + 0x34), encodedAddressBase + 0x10000000 + 0x2000);
        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(0x390 + 0x3C), 0x1000);
        for (int index = 8; index < 12; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(llut + 0x40 + index * 4),
                (uint)(0x700 + (index - 8) * 0x10));
        }
        engine.AsSpan(0x700, 0x40).Fill(0x5A);
        byte[] cleaned = IntelEngineCleaner.Clean(engine);
        Assert.IsTrue(engine.AsSpan(0x700, 0x40).SequenceEqual(cleaned.AsSpan(0x700, 0x40)));

        BinaryPrimitives.WriteUInt32LittleEndian(engine.AsSpan(llut + 8),
            (uint)(encodedAddressBase + shift * (long)chunkSize));
        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() => IntelEngineCleaner.Clean(engine));
        StringAssert.Contains(error.Message, "LLUT address base");
        Assert.IsFalse(IntelEngineWritePlanner.PlanCleaned(engine).CanWrite);
    }

    [TestMethod]
    public void UnallocatedPartitionSlotsAreRecognized()
    {
        byte[] allocated = new byte[0x20];
        BitConverter.GetBytes(0x1000u).CopyTo(allocated, 8);
        Assert.IsFalse(IntelEngineFirmwareInspector.IsUnallocatedPartition(allocated));
        byte[] empty = new byte[0x20];
        BitConverter.GetBytes(uint.MaxValue).CopyTo(empty, 8);
        Assert.IsTrue(IntelEngineFirmwareInspector.IsUnallocatedPartition(empty));
        byte[] erased = new byte[0x20];
        Array.Fill(erased, byte.MaxValue);
        Assert.IsTrue(IntelEngineFirmwareInspector.IsUnallocatedPartition(erased));
    }

    [TestMethod]
    public void SpsModulesAreClassifiedConservatively()
    {
        Assert.AreEqual(SpsModuleClass.Essential, SpsModuleClassifier.Classify("BUP"));
        Assert.AreEqual(SpsModuleClass.Essential, SpsModuleClassifier.Classify("KERNEL"));
        Assert.AreEqual(SpsModuleClass.CandidateRemovable, SpsModuleClassifier.Classify("NM"));
        Assert.AreEqual(SpsModuleClass.CandidateRemovable, SpsModuleClassifier.Classify("PTASCUPS"));
        Assert.AreEqual(SpsModuleClass.CandidateRemovable, SpsModuleClassifier.Classify("MCTP"));
        // An unknown module must be kept.
        Assert.AreEqual(SpsModuleClass.Essential, SpsModuleClassifier.Classify("SOMETHING_NEW"));
    }

    [TestMethod]
    public void EngineIdentityCaptureRestoreRoundTrip()
    {
        // A synthetic live Engine region: erased (FF) filler, a board MAC in the FLR "Gbe"
        // area (0x30) and an ASCII serial in the PSV area (0x1000).
        byte[] live = new byte[0x2000];
        for (int i = 0; i < live.Length; i++) live[i] = 0xFF;
        byte[] mac = [0xB0, 0x00, 0x11, 0x22, 0x33, 0x44];
        mac.CopyTo(live, 0x30);
        byte[] serial = Encoding.ASCII.GetBytes("F8D2696V3");
        serial.CopyTo(live, 0x1000);
        live[0x1000 + serial.Length] = 0;

        IntelEngineIdentity? identity = IntelEngineIdentityInspector.Capture(live);
        Assert.IsNotNull(identity);
        Assert.AreEqual("B0:00:11:22:33:44", identity!.MacAddress);
        Assert.AreEqual(0x30, identity.MacOffset);
        Assert.AreEqual("F8D2696V3", identity.SerialNumber);
        Assert.AreEqual(0x1000, identity.SerialOffset);
        Assert.IsTrue(identity.HasIdentity);

        // A donor region with its own (different) identity; Restore patches the board's back.
        byte[] donor = new byte[0x2000];
        for (int i = 0; i < donor.Length; i++) donor[i] = 0xFF;
        byte[] donorMac = [0xB0, 0x00, 0x99, 0x88, 0x77, 0x66];
        donorMac.CopyTo(donor, 0x30);
        byte[] donorSerial = Encoding.ASCII.GetBytes("DONOR0001");
        donorSerial.CopyTo(donor, 0x1000);

        IntelEngineIdentityInspector.Restore(donor, identity);

        CollectionAssert.AreEqual(mac, donor.AsSpan(0x30, 6).ToArray());
        Assert.AreEqual("F8D2696V3", Encoding.ASCII.GetString(donor.AsSpan(0x1000, serial.Length)));
    }

    [TestMethod]
    public void EngineIdentityCaptureFailsClosedOnErasedOrEmptyRegion()
    {
        byte[] erased = new byte[0x2000];
        for (int i = 0; i < erased.Length; i++) erased[i] = 0xFF;
        Assert.IsNull(IntelEngineIdentityInspector.Capture(erased));
        Assert.IsNull(IntelEngineIdentityInspector.Capture([]));
    }
}
