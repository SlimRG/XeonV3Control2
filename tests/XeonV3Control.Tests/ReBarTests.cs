using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class ReBarTests
{
    [DataRow("ReBarUEFI0.1.ffs", ReBarModule.ReBarUefi, "0.1")]
    [DataRow("ReBarUEFI0.2.ffs", ReBarModule.ReBarUefi, "0.2")]
    [DataRow("NvStrapsReBarv0.2.ffs", ReBarModule.NvStrapsReBar, "v0.2")]
    [DataRow("NvStrapsReBarv0.3.ffs", ReBarModule.NvStrapsReBar, "v0.3")]
    [TestMethod]
    public void ReleasedDriversAreIdentifiedAndUpdated(string fixture, ReBarModule module, string version)
    {
        byte[] driver = OldDriver(fixture);
        byte[] source = Image(driver);
        driver[AmiSecureBootSpecification.FfsStateOffset] ^= byte.MaxValue;
        Assert.AreEqual(version, ReBarCatalog.Version(module, Convert.ToHexString(SHA256.HashData(driver))));
        BiosImage original = BiosImageLoader.Analyze(source);
        ReBarReport report = ReBarImageUpdater.Inspect(original);
        Assert.AreEqual(module, report.Modules.Single().Package?.Module);
        Assert.AreEqual(version, report.Modules.Single().Version);
        Assert.IsTrue(report.CanApply(module));
        byte[] before = (byte[])source.Clone();
        byte[] updated = ReBarImageUpdater.Apply(source, module);
        CollectionAssert.AreEqual(before, source);
        AssertCurrent(BiosImageLoader.Analyze(updated), module);
        InvalidDataException current = Assert.ThrowsExactly<InvalidDataException>(() => ReBarImageUpdater.Apply(updated, module));
        Assert.AreEqual("ReBarCurrent", current.Message);
    }

    [TestMethod]
    public void InvertedVolumeUpdateRoundTrips()
    {
        // Erase polarity 0xFF stores the FFS state inverted; the update must adapt it.
        byte[] source = InvertedImage(OldDriver("ReBarUEFI0.2.ffs"));
        ReBarReport report = ReBarImageUpdater.Inspect(BiosImageLoader.Analyze(source));
        Assert.AreEqual("0.2", report.Modules.Single().Version);
        Assert.IsTrue(report.CanApply(ReBarModule.ReBarUefi));
        byte[] updated = ReBarImageUpdater.Apply(source, ReBarModule.ReBarUefi);
        AssertCurrent(BiosImageLoader.Analyze(updated), ReBarModule.ReBarUefi);
    }

    [DataRow("tests/8DPV11.bin", ReBarModule.ReBarUefi, ReBarModule.NvStrapsReBar)]
    [DataRow("tests/ReferenceBios/X10X9916DV10_DONOR.bin", ReBarModule.NvStrapsReBar, ReBarModule.ReBarUefi)]
    [DataRow("tests/ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin", ReBarModule.ReBarUefi, ReBarModule.NvStrapsReBar)]
    [TestMethod]
    public void ReplacementPreservesOtherDriversAndVolume(string fixture, ReBarModule first, ReBarModule second)
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find(fixture.Split('/')));
        BiosImage original = BiosImageLoader.Analyze(source);
        Assert.AreEqual(0, ReBarImageUpdater.Inspect(original).Modules.Count);
        byte[] installed = ReBarImageUpdater.Apply(source, first);
        ReBarInstallation previous = AssertCurrent(BiosImageLoader.Analyze(installed), first);
        byte[] replaced = ReBarImageUpdater.Apply(installed, second);
        BiosImage result = BiosImageLoader.Analyze(replaced);
        ReBarInstallation current = AssertCurrent(result, second);
        Assert.AreEqual(previous.Driver.VolumeOffset, current.Driver.VolumeOffset);
        Assert.AreEqual(source.Length, replaced.Length);
        CollectionAssert.AreEquivalent(EmbeddedTurboDriver.AllDrivers(original).Select(d => d.Sha256).ToArray(),
            EmbeddedTurboDriver.AllDrivers(result).Where(d => d.FileGuid != current.Driver.FileGuid)
                .Select(d => d.Sha256).ToArray());
    }

    [TestMethod]
    public void UnknownBuildsAndConflictsCannotBeOverwritten()
    {
        byte[] original = OldDriver("ReBarUEFI0.2.ffs");
        byte[] changed = original.ToArray();
        changed[^6] ^= 1;
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(changed, AmiSecureBootSpecification.FfsFileHeaderBytes));
        AssertBlocked(Image(changed), "ReBarUnknown");
        byte[] renamed = original.ToArray();
        renamed[0] ^= 1;
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(renamed, AmiSecureBootSpecification.FfsFileHeaderBytes));
        AssertBlocked(Image(renamed), "ReBarUnknown");
        AssertBlocked(Image(original, OldDriver("NvStrapsReBarv0.2.ffs")), "ReBarConflict");
        AssertBlocked(Image(original, original), "ReBarConflict");
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ReBarImageUpdater.Apply(FirmwareTests.Image(), ReBarModule.ReBarUefi));
    }

    [TestMethod]
    public void UninspectedFirmwareVolumeContainerBlocksUpdates()
    {
        byte[] container = new byte[24 + 64];
        new Guid("11223344-5566-7788-99aa-bbccddeeff00").TryWriteBytes(container);
        container[AmiSecureBootSpecification.FfsTypeOffset] = 0x0B;
        container[AmiSecureBootSpecification.FfsSizeOffset] = (byte)container.Length;
        container[AmiSecureBootSpecification.FfsSizeOffset + 1] = (byte)(container.Length >> 8);
        container[AmiSecureBootSpecification.FfsStateOffset] = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(container, AmiSecureBootSpecification.FfsFileHeaderBytes));
        byte[] source = Image(container);
        Assert.AreEqual(1, BiosImageLoader.Analyze(source).UefiDrivers.UninspectedContainers);
        AssertBlocked(source, "ReBarIncomplete");
    }

    [TestMethod]
    public async Task FailedReplacementDoesNotPublishTheIntermediateImage()
    {
        // No x64 DXE anchor: the old module is removed, then the target is rejected.
        byte[] source = UnanchoredImage(OldDriver("ReBarUEFI0.2.ffs"));
        DirectoryInfo directory = Directory.CreateTempSubdirectory("rebar-fail-");
        try
        {
            string input = Path.Combine(directory.FullName, "source.bin");
            string output = Path.Combine(directory.FullName, "output.bin");
            await File.WriteAllBytesAsync(input, source);
            string hash = BiosImageLoader.Analyze(source).Sha256;
            InvalidDataException error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                ReBarImageUpdater.ApplyFileAsync(input, output, hash, ReBarModule.NvStrapsReBar));
            Assert.AreEqual("ReBarNoSpace", error.Message);
            Assert.IsFalse(File.Exists(output), "The remove/add intermediate image must never be published");
            CollectionAssert.AreEqual(source, await File.ReadAllBytesAsync(input));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void MixedKnownAndUnknownReBarModulesBlockUpdates()
    {
        byte[] unknown = OldDriver("NvStrapsReBarv0.3.ffs");
        unknown[0] ^= 1; // Same UI name, different GUID: possible ReBAR, not catalog-verified.
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(unknown, AmiSecureBootSpecification.FfsFileHeaderBytes));
        byte[] source = Image(OldDriver("ReBarUEFI0.2.ffs"), unknown);
        ReBarReport report = ReBarImageUpdater.Inspect(BiosImageLoader.Analyze(source));
        Assert.AreEqual(2, report.Modules.Count);
        Assert.IsNull(report.Modules.Single(item => item.Package is null).Version);
        AssertBlocked(source, "ReBarConflict");
    }

    [TestMethod]
    public async Task FileUpdatesDoNotPublishStaleOrCancelledWork()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("rebar-test-");
        try
        {
            string input = Path.Combine(directory.FullName, "source.bin");
            string output = Path.Combine(directory.FullName, "output.bin");
            byte[] source = Image(OldDriver("ReBarUEFI0.1.ffs"));
            await File.WriteAllBytesAsync(input, source);
            string hash = BiosImageLoader.Analyze(source).Sha256;
            const ReBarModule target = ReBarModule.NvStrapsReBar;
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                ReBarImageUpdater.ApplyFileAsync(input, output, new string('0', hash.Length), target));
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                ReBarImageUpdater.ApplyFileAsync(input, output, hash, target, new CancellationToken(true)));
            Assert.AreEqual(1, directory.GetFiles().Length);
            BiosImage updated = await ReBarImageUpdater.ApplyFileAsync(input, output, hash, target);
            Assert.AreEqual(updated.Sha256, BiosImageLoader.Analyze(await File.ReadAllBytesAsync(output)).Sha256);
            CollectionAssert.AreEqual(source, await File.ReadAllBytesAsync(input));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void AssertBlocked(byte[] input, string reason)
    {
        byte[] before = (byte[])input.Clone();
        ReBarReport report = ReBarImageUpdater.Inspect(BiosImageLoader.Analyze(input));
        Assert.AreEqual(reason, report.BlockReason);
        foreach (ReBarPackage package in ReBarCatalog.Packages)
        {
            Assert.IsFalse(report.CanApply(package.Module));
            Assert.ThrowsExactly<InvalidDataException>(() => ReBarImageUpdater.Apply(input, package.Module));
        }
        CollectionAssert.AreEqual(before, input, "A rejected update must not modify its input");
    }

    private static ReBarInstallation AssertCurrent(BiosImage output, ReBarModule module)
    {
        ReBarReport report = ReBarImageUpdater.Inspect(output);
        ReBarInstallation item = report.Modules.Single();
        Assert.AreEqual(module, item.Package?.Module);
        Assert.IsTrue(item.IsCurrent);
        Assert.IsFalse(report.CanApply(module));
        return item;
    }

    private static byte[] OldDriver(string file) =>
        File.ReadAllBytes(RepositoryTestFiles.Find("tests", "DriverUpdates", "ReBar", file));

    private static byte[] Image(params byte[][] drivers) => Build(inverted: false, withAnchor: true, drivers);

    private static byte[] InvertedImage(params byte[][] drivers) => Build(inverted: true, withAnchor: true, drivers);

    private static byte[] UnanchoredImage(params byte[][] drivers) => Build(inverted: false, withAnchor: false, drivers);

    private static byte[] Build(bool inverted, bool withAnchor, byte[][] drivers)
    {
        byte[] source = FirmwareTests.Image(inverted: inverted);
        FirmwareVolume volume = BiosImageLoader.Analyze(source).Volumes.Single();
        Assert.IsTrue(UefiFfsVolumeScanner.TryGetLayout(source, volume, out var layout));
        byte[] anchor = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "DriverUpdates", "intel-rst-13.2.0.2134.ffs"));
        int offset = layout.FirstFileOffset;
        foreach (byte[] file in withAnchor ? drivers.Prepend(anchor) : drivers)
        {
            byte[] driver = (byte[])file.Clone();
            driver[AmiSecureBootSpecification.FfsStateOffset] = inverted
                ? unchecked((byte)~AmiSecureBootSpecification.FfsDataValidPrerequisiteMask)
                : AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
            Assert.IsTrue(UefiFfsChecksum.TryRecalculate(driver, AmiSecureBootSpecification.FfsFileHeaderBytes));
            driver.CopyTo(source, offset);
            offset = UefiFfsVolumeScanner.Align(layout.Start, offset + driver.Length, AmiSecureBootSpecification.FfsAlignmentBytes);
        }
        return source;
    }
}
