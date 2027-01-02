using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class NvmeDriverTests
{
    private const int VolumeLength = 0x100000;
    private const int FvHeaderBytes =
        UefiFirmwareSpecification.FirmwareVolumeBlockMapOffset +
        2 * UefiFirmwareSpecification.FirmwareVolumeBlockMapEntryBytes;
    private static readonly Guid Ffs2FileSystem =
        UefiFirmwareSpecification.StandardFirmwareFileSystems[1];
    private static readonly Guid DummyDriverGuid = new("b5c7c0de-5a11-4d55-9a42-1f0e6a7b8c9d");

    [TestMethod]
    public void PinnedDriverResourceMatchesGuideAndHasValidFfsStructure()
    {
        byte[] template = NvmeCatalog.LoadTemplate();
        Assert.AreEqual(17984, template.Length);
        Assert.AreEqual("33454439907BC0CD2E9A57FE716C41A3E492481EAD63279D95F44FFFC2A8BC8E",
            Convert.ToHexString(SHA256.HashData(template)));
        Assert.AreEqual(NvmeCatalog.ExpectedSha256, Convert.ToHexString(SHA256.HashData(template)));
        Assert.AreEqual(new Guid("5be3bdf4-53cf-46a3-a6a9-73c34a6e5ee3"), NvmeCatalog.FileGuid);
        Assert.IsTrue(UefiFfsFileParser.TryRead(template, 0, template.Length, byte.MaxValue, out FfsFileHeaderInfo header));
        Assert.AreEqual(NvmeCatalog.FileGuid, header.Guid);
        Assert.AreEqual(0x07, header.Type);
        Assert.AreEqual(0x40, header.Attributes);
        Assert.AreEqual(24, header.HeaderSize);
        Assert.AreEqual(template.Length, header.Size);
        Assert.AreEqual(FfsFileState.DataValid, header.State);

        Assert.IsTrue(UefiDriverInspector.TryInspectFfs(template, byte.MaxValue, 0, Ffs2FileSystem, 0,
            CancellationToken.None, out UefiDriverInfo driver));
        Assert.AreEqual("NvmExpressDxe_5", driver.Name);
        Assert.AreEqual(UefiDriverKind.Dxe, driver.Kind);
        Assert.AreEqual(0, driver.Issues.Count);
        UefiExecutableInfo executable = driver.Executables.Single();
        Assert.AreEqual(UefiMachine.X64, executable.Machine);
        Assert.AreEqual(UefiExecutableSubsystem.EfiBootServiceDriver, executable.Subsystem);
        Assert.IsTrue(executable.StructurallyValid);

        byte[] high = NvmeCatalog.CreateTemplate(byte.MaxValue);
        CollectionAssert.AreEqual(template, high, "Erase-0xFF template must equal the pinned guide file.");
        Assert.IsTrue(NvmeCatalog.MatchesTemplate(template, byte.MaxValue));
        Assert.IsTrue(NvmeCatalog.MatchesTemplateHash(NvmeCatalog.ExpectedSha256));

        byte[] low = NvmeCatalog.CreateTemplate(byte.MinValue);
        Assert.AreEqual(template.Length, low.Length);
        Assert.IsTrue(UefiFfsFileParser.TryRead(low, 0, low.Length, byte.MinValue, out FfsFileHeaderInfo lowHeader));
        Assert.AreEqual(FfsFileState.DataValid, lowHeader.State);
        Assert.AreEqual(NvmeCatalog.FileGuid, lowHeader.Guid);
        Assert.AreEqual(NvmeCatalog.ExpectedSize, lowHeader.Size);
        Assert.IsTrue(NvmeCatalog.MatchesTemplate(low, byte.MinValue));
        Assert.IsFalse(NvmeCatalog.MatchesTemplate(template, byte.MinValue));
        Assert.IsTrue(NvmeCatalog.MatchesTemplateHash(Convert.ToHexString(SHA256.HashData(low))));

        string license = NvmeCatalog.LicenseText();
        StringAssert.Contains(license, "NvmExpressDxe_5.ffs");
        StringAssert.Contains(license, NvmeCatalog.ExpectedSha256);
        StringAssert.Contains(license, "5BE3BDF4-53CF-46A3-A6A9-73C34A6E5EE3");
        StringAssert.Contains(license, "BSD-2-Clause-Patent");
        StringAssert.Contains(license, "winraid.level1techs.com");
        StringAssert.Contains(license, "NvmExpressDxe_Small");
    }

    [TestMethod]
    [DataRow("tests/8DPV11.bin")]
    [DataRow("tests/ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin")]
    public async Task ReferenceImagesReportNativeNvmeAndBlockDefaultInsertion(string fixture)
    {
        string path = RepositoryTestFiles.Find(fixture.Split('/'));
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage image = BiosImageLoader.Analyze(source);

        NvmeReport report = NvmeImageUpdater.Inspect(source, image);
        Assert.IsTrue(report.AnalysisComplete);
        Assert.IsNull(report.HardBlockReason);
        Assert.IsNull(report.TargetBlockReason);
        Assert.AreEqual(8978432L, report.TargetVolumeOffset);
        Assert.AreEqual(NvmeTargetSource.DxeFallback, report.TargetVolumeSource);
        Assert.IsTrue(report.SpaceKnown);
        Assert.IsTrue(report.FreeSpaceBytes > NvmeCatalog.ExpectedSize);
        Assert.IsNotNull(report.DestinationOffset);
        Assert.AreEqual(NvmeCatalog.ExpectedSize, report.DriverSize);
        Assert.IsFalse(report.HasOurDriver);
        Assert.IsFalse(report.HasSameGuidVariant);
        Assert.IsTrue(report.HasNativeNvme);
        Assert.AreEqual(4, report.Modules.Count);
        CollectionAssert.AreEquivalent(
            new[] { "Nvme", "NvmeInt13", "NvmeDynamicSetup", "NvmeSmm" },
            report.Modules.Select(module => module.Driver.Name).ToArray());
        Assert.IsTrue(report.Modules.All(module => module.Kind == NvmeModuleKind.Native && !module.IsNested));
        Assert.AreEqual(NvmeReason.NativeStackPresent, report.InstallBlockReason);
        Assert.IsFalse(report.CanInstall);
        Assert.IsNull(report.InstallAlongsideNativeBlockReason);
        Assert.IsTrue(report.CanInstallAlongsideNative);
        Assert.AreEqual(NvmeReason.NotInstalled, report.RemoveBlockReason);
        Assert.IsFalse(report.CanRemove);

        NvmeReport inventoryOnly = NvmeImageUpdater.Inspect(image);
        Assert.IsTrue(inventoryOnly.AnalysisComplete);
        Assert.AreEqual(8978432L, inventoryOnly.TargetVolumeOffset);
        Assert.AreEqual(NvmeTargetSource.DxeFallback, inventoryOnly.TargetVolumeSource);
        Assert.IsFalse(inventoryOnly.SpaceKnown);
        Assert.IsNull(inventoryOnly.DestinationOffset);
        Assert.AreEqual(NvmeReason.NativeStackPresent, inventoryOnly.InstallBlockReason);
        Assert.IsFalse(inventoryOnly.CanInstall);
        Assert.IsTrue(inventoryOnly.HasNativeNvme);

        byte[] snapshot = source.ToArray();
        InvalidDataException blocked = Assert.ThrowsExactly<InvalidDataException>(() =>
            NvmeImageUpdater.Install(source, allowAlongsideNative: false));
        Assert.AreEqual(NvmeReason.NativeStackPresent, blocked.Message);
        CollectionAssert.AreEqual(snapshot, source);
        InvalidDataException notInstalled = Assert.ThrowsExactly<InvalidDataException>(() =>
            NvmeImageUpdater.Remove(source));
        Assert.AreEqual(NvmeReason.NotInstalled, notInstalled.Message);
        CollectionAssert.AreEqual(snapshot, source);
    }

    [TestMethod]
    [DataRow("tests/8DPV11.bin")]
    [DataRow("tests/ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin")]
    public async Task ExplicitAlongsideInstallAddsOnlyPinnedDriverAndRemovalRestoresBytes(string fixture)
    {
        string path = RepositoryTestFiles.Find(fixture.Split('/'));
        byte[] source = await File.ReadAllBytesAsync(path);
        byte[] snapshot = source.ToArray();
        BiosImage sourceImage = BiosImageLoader.Analyze(source);
        NvmeReport before = NvmeImageUpdater.Inspect(source, sourceImage);
        Assert.IsTrue(before.CanInstallAlongsideNative);
        long destination = before.DestinationOffset!.Value;

        byte[] installed = NvmeImageUpdater.Install(source, allowAlongsideNative: true);
        CollectionAssert.AreEqual(snapshot, source, "Install must never mutate its input buffer.");
        Assert.AreEqual(sourceImage.Size, installed.Length);
        Assert.IsTrue(source.AsSpan(0, checked((int)destination)).SequenceEqual(installed.AsSpan(0, checked((int)destination))));
        int end = checked((int)destination + NvmeCatalog.ExpectedSize);
        Assert.IsTrue(installed.AsSpan(checked((int)destination), NvmeCatalog.ExpectedSize)
            .SequenceEqual(NvmeCatalog.CreateTemplate(byte.MaxValue)));
        Assert.IsTrue(source.AsSpan(end).SequenceEqual(installed.AsSpan(end)));

        BiosImage installedImage = BiosImageLoader.Analyze(installed);
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData(installed)), installedImage.Sha256);
        Assert.AreEqual(0, installedImage.Issues.Count);
        NvmeReport after = NvmeImageUpdater.Inspect(installed, installedImage);
        Assert.IsTrue(after.AnalysisComplete);
        Assert.IsNull(after.HardBlockReason);
        Assert.IsTrue(after.HasOurDriver);
        Assert.IsTrue(after.HasNativeNvme);
        Assert.IsFalse(after.HasSameGuidVariant);
        Assert.AreEqual(before.Modules.Count + 1, after.Modules.Count);
        NvmeModule ours = after.Modules.Single(module => module.Kind == NvmeModuleKind.OurDriver);
        Assert.AreEqual(NvmeCatalog.FileGuid, ours.Driver.FileGuid);
        Assert.AreEqual("NvmExpressDxe_5", ours.Driver.Name);
        Assert.AreEqual(0x07, ours.Driver.FfsType);
        Assert.AreEqual(0x40, ours.Driver.FfsAttributes);
        Assert.AreEqual(8978432L, ours.Driver.VolumeOffset);
        Assert.AreEqual(destination, ours.Driver.FileOffset);
        Assert.AreEqual(NvmeCatalog.ExpectedSize, ours.Driver.FileSize);
        Assert.AreEqual(NvmeCatalog.ExpectedSha256, ours.Driver.Sha256);
        Assert.AreEqual(0, ours.Driver.Issues.Count);
        Assert.IsFalse(after.CanInstall);
        Assert.IsFalse(after.CanInstallAlongsideNative);
        Assert.AreEqual(NvmeReason.AlreadyInstalled, after.InstallBlockReason);
        Assert.IsNull(after.RemoveBlockReason);
        Assert.IsTrue(after.CanRemove);

        string[] nativeBefore = before.Modules.Select(ModuleIdentity).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        string[] nativeAfter = after.Modules.Where(module => module.Kind == NvmeModuleKind.Native)
            .Select(ModuleIdentity).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEqual(nativeBefore, nativeAfter);
        CollectionAssert.AreEqual(sourceImage.Volumes.ToArray(), installedImage.Volumes.ToArray());
        CollectionAssert.AreEqual(sourceImage.Regions.ToArray(), installedImage.Regions.ToArray());

        InvalidDataException repeated = Assert.ThrowsExactly<InvalidDataException>(() =>
            NvmeImageUpdater.Install(installed, allowAlongsideNative: true));
        Assert.AreEqual(NvmeReason.AlreadyInstalled, repeated.Message);

        byte[] removed = NvmeImageUpdater.Remove(installed);
        CollectionAssert.AreEqual(source, removed, "Removing the trailing driver must restore the original bytes.");
        Assert.AreEqual(sourceImage.Sha256, BiosImageLoader.Analyze(removed).Sha256);
        BiosImage removedImage = BiosImageLoader.Analyze(removed);
        NvmeReport restored = NvmeImageUpdater.Inspect(removed, removedImage);
        Assert.IsFalse(restored.HasOurDriver);
        Assert.IsTrue(restored.HasNativeNvme);
        Assert.AreEqual(before.Modules.Count, restored.Modules.Count);
        Assert.AreEqual(NvmeReason.NotInstalled, restored.RemoveBlockReason);
        Assert.IsFalse(restored.CanRemove);
        Assert.IsTrue(restored.CanInstallAlongsideNative);
    }

    [TestMethod]
    public void CsmCoreVolumeIsPreferredAndDefaultInstallRoundTrips()
    {
        byte[] csmCore = BuildDriverFfs(new Guid("0a1b2c3d-4e5f-4671-8899-aabbccddeeff"), "CSMCORE", includePe: false,
            inverted: false);
        byte[] x64Driver = BuildDriverFfs(new Guid("11111111-2222-4333-8444-555555555555"), "SyntheticX64Driver",
            includePe: true, inverted: false);

        // Volume 0 has CSMCORE, volume 1 has the x64 drivers. The guide rule must pick volume 0.
        byte[] source = new byte[2 * VolumeLength];
        WriteVolume(source, 0, VolumeLength, inverted: false, csmCore);
        WriteVolume(source, VolumeLength, VolumeLength, inverted: false, x64Driver, x64Driver);
        BiosImage image = BiosImageLoader.Analyze(source);
        Assert.IsFalse(image.UefiDrivers.Incomplete);
        NvmeReport report = NvmeImageUpdater.Inspect(source, image);
        Assert.IsTrue(report.AnalysisComplete);
        Assert.IsNull(report.HardBlockReason);
        Assert.IsNull(report.TargetBlockReason);
        Assert.AreEqual(0L, report.TargetVolumeOffset);
        Assert.AreEqual(VolumeLength, report.TargetVolumeLength);
        Assert.AreEqual(NvmeTargetSource.CsmCore, report.TargetVolumeSource);
        Assert.IsTrue(report.SpaceKnown);
        int expectedDestination = Align8(FvHeaderBytes + csmCore.Length);
        Assert.AreEqual(expectedDestination, report.DestinationOffset);
        Assert.AreEqual(VolumeLength - expectedDestination, report.FreeSpaceBytes);
        Assert.AreEqual(NvmeCatalog.ExpectedSize, report.DriverSize);
        Assert.IsFalse(report.HasNativeNvme);
        Assert.IsFalse(report.HasOurDriver);
        Assert.IsNull(report.InstallBlockReason);
        Assert.IsTrue(report.CanInstall);
        Assert.IsFalse(report.CanInstallAlongsideNative);
        Assert.AreEqual(NvmeReason.NotInstalled, report.RemoveBlockReason);

        byte[] installed = NvmeImageUpdater.Install(source);
        Assert.IsTrue(source.AsSpan(0, expectedDestination).SequenceEqual(installed.AsSpan(0, expectedDestination)));
        int end = expectedDestination + NvmeCatalog.ExpectedSize;
        Assert.IsTrue(installed.AsSpan(expectedDestination, NvmeCatalog.ExpectedSize)
            .SequenceEqual(NvmeCatalog.CreateTemplate(byte.MinValue)));
        Assert.IsTrue(source.AsSpan(end).SequenceEqual(installed.AsSpan(end)));
        BiosImage installedImage = BiosImageLoader.Analyze(installed);
        NvmeReport after = NvmeImageUpdater.Inspect(installed, installedImage);
        Assert.IsTrue(after.HasOurDriver);
        Assert.IsFalse(after.HasNativeNvme);
        Assert.AreEqual(NvmeModuleKind.OurDriver, after.Modules.Single().Kind);
        Assert.AreEqual(expectedDestination, after.Modules.Single().Driver.FileOffset);
        Assert.AreEqual(0L, after.Modules.Single().Driver.VolumeOffset);
        Assert.AreEqual(NvmeReason.AlreadyInstalled, after.InstallBlockReason);
        Assert.IsTrue(after.CanRemove);
        string expectedHash = Convert.ToHexString(SHA256.HashData(NvmeCatalog.CreateTemplate(byte.MinValue)));
        Assert.AreEqual(expectedHash, after.Modules.Single().Driver.Sha256);
        Assert.AreEqual(0, after.Modules.Single().Driver.Issues.Count);

        byte[] removed = NvmeImageUpdater.Remove(installed);
        CollectionAssert.AreEqual(source, removed);
        Assert.IsFalse(NvmeImageUpdater.Inspect(removed, BiosImageLoader.Analyze(removed)).HasOurDriver);
    }

    [TestMethod]
    public void FallbackPicksOnlyTheDominantX64DxeVolumeAndRejectsAmbiguity()
    {
        byte[] driverA = BuildDriverFfs(new Guid("21111111-2222-4333-8444-555555555555"), "SyntheticX64DriverA",
            includePe: true, inverted: false);
        byte[] driverB = BuildDriverFfs(new Guid("31111111-2222-4333-8444-555555555555"), "SyntheticX64DriverB",
            includePe: true, inverted: false);
        byte[] driverC = BuildDriverFfs(new Guid("41111111-2222-4333-8444-555555555555"), "SyntheticX64DriverC",
            includePe: true, inverted: false);

        byte[] dominant = new byte[2 * VolumeLength];
        WriteVolume(dominant, 0, VolumeLength, inverted: false, driverA);
        WriteVolume(dominant, VolumeLength, VolumeLength, inverted: false, driverB, driverC);
        BiosImage dominantImage = BiosImageLoader.Analyze(dominant);
        NvmeReport report = NvmeImageUpdater.Inspect(dominant, dominantImage);
        Assert.IsTrue(report.AnalysisComplete);
        Assert.AreEqual((long)VolumeLength, report.TargetVolumeOffset);
        Assert.AreEqual(NvmeTargetSource.DxeFallback, report.TargetVolumeSource);
        Assert.IsTrue(report.CanInstall);
        int firstNext = Align8(FvHeaderBytes + driverB.Length);
        int expectedDestination = VolumeLength + Align8(firstNext + driverC.Length);
        Assert.AreEqual((long)expectedDestination, report.DestinationOffset);
        byte[] installed = NvmeImageUpdater.Install(dominant);
        NvmeReport after = NvmeImageUpdater.Inspect(installed, BiosImageLoader.Analyze(installed));
        Assert.IsTrue(after.HasOurDriver);
        Assert.AreEqual((long)VolumeLength, after.Modules.Single(module => module.Kind == NvmeModuleKind.OurDriver).Driver.VolumeOffset);
        Assert.AreEqual((long)expectedDestination,
            after.Modules.Single(module => module.Kind == NvmeModuleKind.OurDriver).Driver.FileOffset);
        CollectionAssert.AreEqual(dominant, NvmeImageUpdater.Remove(installed));

        byte[] ambiguous = new byte[2 * VolumeLength];
        WriteVolume(ambiguous, 0, VolumeLength, inverted: false, driverA);
        WriteVolume(ambiguous, VolumeLength, VolumeLength, inverted: false, driverB);
        BiosImage ambiguousImage = BiosImageLoader.Analyze(ambiguous);
        NvmeReport blocked = NvmeImageUpdater.Inspect(ambiguous, ambiguousImage);
        Assert.IsTrue(blocked.AnalysisComplete);
        Assert.IsNull(blocked.HardBlockReason);
        Assert.IsNull(blocked.TargetVolumeOffset);
        Assert.IsNull(blocked.TargetVolumeSource);
        Assert.AreEqual(NvmeReason.TargetAmbiguous, blocked.TargetBlockReason);
        Assert.AreEqual(NvmeReason.TargetAmbiguous, blocked.InstallBlockReason);
        Assert.IsFalse(blocked.CanInstall);
        Assert.IsFalse(blocked.CanInstallAlongsideNative);
        byte[] snapshot = ambiguous.ToArray();
        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() => NvmeImageUpdater.Install(ambiguous));
        Assert.AreEqual(NvmeReason.TargetAmbiguous, error.Message);
        CollectionAssert.AreEqual(snapshot, ambiguous);

        // Two CSMCORE modules are just as ambiguous as two equally strong fallback volumes.
        byte[] csm = BuildDriverFfs(new Guid("51111111-2222-4333-8444-555555555555"), "CSMCORE", includePe: false,
            inverted: false);
        byte[] doubleCsm = new byte[2 * VolumeLength];
        WriteVolume(doubleCsm, 0, VolumeLength, inverted: false, csm);
        WriteVolume(doubleCsm, VolumeLength, VolumeLength, inverted: false, csm);
        NvmeReport csmBlocked = NvmeImageUpdater.Inspect(doubleCsm, BiosImageLoader.Analyze(doubleCsm));
        Assert.AreEqual(NvmeReason.TargetAmbiguous, csmBlocked.TargetBlockReason);
        Assert.IsFalse(csmBlocked.CanInstall);
    }

    [TestMethod]
    public void MissingTargetAndInsufficientSpaceAreRejectedWithoutChanges()
    {
        byte[] empty = FirmwareTests.Image(VolumeLength);
        BiosImage emptyImage = BiosImageLoader.Analyze(empty);
        NvmeReport noTarget = NvmeImageUpdater.Inspect(empty, emptyImage);
        Assert.IsTrue(noTarget.AnalysisComplete);
        Assert.AreEqual(NvmeReason.TargetNotFound, noTarget.TargetBlockReason);
        Assert.AreEqual(NvmeReason.TargetNotFound, noTarget.InstallBlockReason);
        Assert.IsFalse(noTarget.CanInstall);
        Assert.AreEqual(NvmeReason.TargetNotFound,
            Assert.ThrowsExactly<InvalidDataException>(() => NvmeImageUpdater.Install(empty)).Message);

        byte[] csmCore = BuildDriverFfs(new Guid("0a1b2c3d-4e5f-4671-8899-aabbccddeeff"), "CSMCORE", includePe: false,
            inverted: false);
        const int tail = 12000;
        int padSize = VolumeLength - Align8(FvHeaderBytes + csmCore.Length) - tail;
        byte[] pad = BuildPadFfs(padSize, inverted: false);
        byte[] tight = new byte[VolumeLength];
        WriteVolume(tight, 0, VolumeLength, inverted: false, csmCore, pad);
        byte[] snapshot = tight.ToArray();
        BiosImage tightImage = BiosImageLoader.Analyze(tight);
        NvmeReport noSpace = NvmeImageUpdater.Inspect(tight, tightImage);
        Assert.IsTrue(noSpace.AnalysisComplete);
        Assert.IsNull(noSpace.HardBlockReason);
        Assert.AreEqual(0L, noSpace.TargetVolumeOffset);
        Assert.AreEqual(NvmeTargetSource.CsmCore, noSpace.TargetVolumeSource);
        Assert.IsTrue(noSpace.SpaceKnown);
        Assert.AreEqual((long)tail, noSpace.FreeSpaceBytes);
        Assert.IsNull(noSpace.DestinationOffset);
        Assert.AreEqual(NvmeReason.NoSpace, noSpace.TargetBlockReason);
        Assert.AreEqual(NvmeReason.NoSpace, noSpace.InstallBlockReason);
        Assert.AreEqual(NvmeReason.NoSpace, noSpace.InstallAlongsideNativeBlockReason);
        Assert.IsFalse(noSpace.CanInstall);
        Assert.IsFalse(noSpace.CanInstallAlongsideNative);
        Assert.AreEqual(NvmeReason.NoSpace,
            Assert.ThrowsExactly<InvalidDataException>(() => NvmeImageUpdater.Install(tight)).Message);
        Assert.AreEqual(NvmeReason.NoSpace,
            Assert.ThrowsExactly<InvalidDataException>(() => NvmeImageUpdater.Install(tight, allowAlongsideNative: true)).Message);
        CollectionAssert.AreEqual(snapshot, tight);
    }

    [TestMethod]
    public void ForeignVariantDuplicateAndTransitionalFilesAreRejected()
    {
        byte[] template = NvmeCatalog.CreateTemplate(byte.MaxValue);

        // Same GUID, different contents: a valid FFS whose UI name differs from NvmExpressDxe_5.
        byte[] variant = template.ToArray();
        variant[^4] ^= 1;
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(variant, AmiSecureBootSpecification.FfsFileHeaderBytes));
        Assert.IsTrue(UefiFfsFileParser.TryRead(variant, 0, variant.Length, byte.MaxValue, out _));
        byte[] foreignImage = new byte[VolumeLength];
        WriteVolume(foreignImage, 0, VolumeLength, inverted: true, variant);
        BiosImage foreign = BiosImageLoader.Analyze(foreignImage);
        Assert.IsFalse(foreign.UefiDrivers.Incomplete);
        NvmeReport foreignReport = NvmeImageUpdater.Inspect(foreignImage, foreign);
        Assert.IsTrue(foreignReport.AnalysisComplete);
        Assert.IsNull(foreignReport.TargetBlockReason);
        Assert.AreEqual(NvmeReason.ForeignModule, foreignReport.HardBlockReason);
        Assert.IsTrue(foreignReport.HasSameGuidVariant);
        Assert.IsFalse(foreignReport.HasOurDriver);
        Assert.AreEqual(NvmeReason.ForeignModule, foreignReport.InstallBlockReason);
        Assert.AreEqual(NvmeReason.ForeignModule, foreignReport.InstallAlongsideNativeBlockReason);
        Assert.AreEqual(NvmeReason.ForeignModule, foreignReport.RemoveBlockReason);
        Assert.IsFalse(foreignReport.CanInstall);
        Assert.IsFalse(foreignReport.CanInstallAlongsideNative);
        Assert.IsFalse(foreignReport.CanRemove);
        Assert.AreEqual(NvmeReason.ForeignModule,
            Assert.ThrowsExactly<InvalidDataException>(() => NvmeImageUpdater.Install(foreignImage, true)).Message);
        Assert.AreEqual(NvmeReason.ForeignModule,
            Assert.ThrowsExactly<InvalidDataException>(() => NvmeImageUpdater.Remove(foreignImage)).Message);
        Assert.AreEqual(NvmeReason.ForeignModule,
            NvmeImageUpdater.Inspect(foreign).HardBlockReason, "Inventory-only inspection must also flag the variant.");
        byte[] foreignSnapshot = foreignImage.ToArray();
        CollectionAssert.AreEqual(foreignSnapshot, foreignImage);

        // Two exact copies of the pinned module in one volume.
        byte[] duplicateImage = new byte[VolumeLength];
        WriteVolume(duplicateImage, 0, VolumeLength, inverted: true, template, template);
        BiosImage duplicate = BiosImageLoader.Analyze(duplicateImage);
        Assert.IsFalse(duplicate.UefiDrivers.Incomplete);
        NvmeReport duplicateReport = NvmeImageUpdater.Inspect(duplicateImage, duplicate);
        Assert.AreEqual(NvmeReason.Duplicate, duplicateReport.HardBlockReason);
        Assert.IsTrue(duplicateReport.HasOurDriver);
        Assert.AreEqual(2, duplicateReport.Modules.Count(module => module.Kind == NvmeModuleKind.OurDriver));
        Assert.AreEqual(NvmeReason.Duplicate, duplicateReport.InstallBlockReason);
        Assert.AreEqual(NvmeReason.Duplicate, duplicateReport.RemoveBlockReason);
        Assert.IsFalse(duplicateReport.CanRemove);
        Assert.AreEqual(NvmeReason.Duplicate,
            Assert.ThrowsExactly<InvalidDataException>(() => NvmeImageUpdater.Remove(duplicateImage)).Message);

        // A transitional (MarkedForUpdate) copy in the CSMCORE volume blocks insertion fail-closed.
        byte[] csmCore = BuildDriverFfs(new Guid("0a1b2c3d-4e5f-4671-8899-aabbccddeeff"), "CSMCORE", includePe: false,
            inverted: true);
        byte[] stale = NvmeCatalog.CreateTemplate(byte.MaxValue);
        stale[AmiSecureBootSpecification.FfsStateOffset] = unchecked((byte)~0x0F);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(stale, AmiSecureBootSpecification.FfsFileHeaderBytes));
        Assert.IsTrue(UefiFfsFileParser.TryRead(stale, 0, stale.Length, byte.MaxValue, out FfsFileHeaderInfo staleHeader));
        Assert.AreEqual(FfsFileState.MarkedForUpdate, staleHeader.State);
        byte[] transitionalImage = new byte[VolumeLength];
        WriteVolume(transitionalImage, 0, VolumeLength, inverted: true, csmCore, stale);
        BiosImage transitional = BiosImageLoader.Analyze(transitionalImage);
        NvmeReport transitionalReport = NvmeImageUpdater.Inspect(transitionalImage, transitional);
        Assert.IsTrue(transitionalReport.AnalysisComplete);
        Assert.IsNull(transitionalReport.HardBlockReason);
        Assert.IsFalse(transitionalReport.HasOurDriver);
        Assert.AreEqual(0L, transitionalReport.TargetVolumeOffset);
        Assert.IsFalse(transitionalReport.SpaceKnown);
        Assert.AreEqual(NvmeReason.UnsupportedLayout, transitionalReport.TargetBlockReason);
        Assert.AreEqual(NvmeReason.UnsupportedLayout, transitionalReport.InstallBlockReason);
        Assert.AreEqual(NvmeReason.UnsupportedLayout, transitionalReport.InstallAlongsideNativeBlockReason);
        Assert.IsFalse(transitionalReport.CanInstall);
        Assert.AreEqual(NvmeReason.UnsupportedLayout,
            Assert.ThrowsExactly<InvalidDataException>(() => NvmeImageUpdater.Install(transitionalImage)).Message);
    }

    [TestMethod]
    public void RemovalMarksOurModuleDeletedWhenAnotherFileFollows()
    {
        byte[] csmCore = BuildDriverFfs(new Guid("0a1b2c3d-4e5f-4671-8899-aabbccddeeff"), "CSMCORE", includePe: false,
            inverted: false);
        byte[] source = new byte[VolumeLength];
        WriteVolume(source, 0, VolumeLength, inverted: false, csmCore);
        byte[] installed = NvmeImageUpdater.Install(source);
        byte[] pad = BuildPadFfs(4096, inverted: false);
        // Append a PAD after our driver: the volume tail now holds a following file.
        int driverOffset = Align8(FvHeaderBytes + csmCore.Length);
        int driverEnd = Align8(driverOffset + NvmeCatalog.ExpectedSize);
        int padOffset = driverEnd;
        pad.CopyTo(installed.AsSpan(padOffset));
        Assert.IsTrue(installed.AsSpan(padOffset + pad.Length).IndexOfAnyExcept((byte)0) < 0);

        BiosImage image = BiosImageLoader.Analyze(installed);
        NvmeReport report = NvmeImageUpdater.Inspect(installed, image);
        Assert.IsTrue(report.HasOurDriver);
        Assert.IsTrue(report.CanRemove);
        Assert.AreEqual((long)driverOffset, report.Modules.Single(m => m.Kind == NvmeModuleKind.OurDriver).Driver.FileOffset);
        Assert.IsNull(report.DestinationOffset);
        Assert.IsTrue(report.FreeSpaceBytes > 0);

        byte[] removed = NvmeImageUpdater.Remove(installed);
        int stateOffset = driverOffset + AmiSecureBootSpecification.FfsStateOffset;
        Assert.IsTrue(installed.AsSpan(0, stateOffset).SequenceEqual(removed.AsSpan(0, stateOffset)));
        Assert.IsTrue(installed.AsSpan(stateOffset + 1).SequenceEqual(removed.AsSpan(stateOffset + 1)));
        Assert.AreNotEqual(installed[stateOffset], removed[stateOffset]);
        Assert.IsTrue(UefiFfsFileParser.TryRead(removed, driverOffset, driverOffset + NvmeCatalog.ExpectedSize,
            byte.MinValue, out FfsFileHeaderInfo deletedHeader));
        Assert.AreEqual(FfsFileState.Deleted, deletedHeader.State);
        Assert.AreEqual(NvmeCatalog.FileGuid, deletedHeader.Guid);
        Assert.IsTrue(removed.AsSpan(padOffset, pad.Length).SequenceEqual(installed.AsSpan(padOffset, pad.Length)));
        BiosImage removedImage = BiosImageLoader.Analyze(removed);
        NvmeReport after = NvmeImageUpdater.Inspect(removed, removedImage);
        Assert.IsFalse(after.HasOurDriver);
        Assert.IsFalse(after.HasSameGuidVariant);
        Assert.AreEqual(NvmeReason.NotInstalled, after.RemoveBlockReason);
        Assert.IsFalse(after.CanRemove);

        // A deleted copy of our GUID is still a transitional file: insertion stays fail-closed.
        Assert.AreEqual(NvmeReason.UnsupportedLayout, after.TargetBlockReason);
        Assert.IsFalse(after.CanInstall);
    }

    [TestMethod]
    public async Task FileOperationsPreserveSourceAndRejectStaleOrCancelledRequests()
    {
        string sourcePath = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] originalBytes = await File.ReadAllBytesAsync(sourcePath);
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(sourcePath);
        DirectoryInfo directory = Directory.CreateTempSubdirectory("nvme-driver-test-");
        try
        {
            string installedPath = Path.Combine(directory.FullName, "installed.bin");
            string removedPath = Path.Combine(directory.FullName, "removed.bin");
            string blockedPath = Path.Combine(directory.FullName, "blocked.bin");

            InvalidDataException blocked = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                NvmeImageUpdater.InstallFileAsync(sourcePath, blockedPath, image.Sha256));
            Assert.AreEqual(NvmeReason.NativeStackPresent, blocked.Message);
            Assert.IsFalse(File.Exists(blockedPath));

            InvalidDataException stale = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                NvmeImageUpdater.InstallFileAsync(sourcePath, installedPath, new string('0', 64), true));
            Assert.AreEqual(OperationError.UefiDriverUpdateSourceChanged, stale.Message);
            Assert.IsFalse(File.Exists(installedPath));

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                NvmeImageUpdater.InstallFileAsync(sourcePath, installedPath, image.Sha256, true, new CancellationToken(true)));
            Assert.IsFalse(File.Exists(installedPath));

            BiosImage installed = await NvmeImageUpdater.InstallFileAsync(sourcePath, installedPath, image.Sha256, true);
            Assert.AreEqual(Path.GetFullPath(installedPath), installed.FilePath);
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(sourcePath), "Source image must stay untouched.");
            Assert.AreEqual(1, directory.GetFiles().Length);
            NvmeReport installedReport = NvmeImageUpdater.Inspect(installed);
            Assert.IsTrue(installedReport.HasOurDriver);
            Assert.IsTrue(installedReport.HasNativeNvme);
            Assert.IsTrue(installedReport.CanRemove);
            Assert.AreEqual(NvmeCatalog.ExpectedSha256,
                installedReport.Modules.Single(m => m.Kind == NvmeModuleKind.OurDriver).Driver.Sha256);

            InvalidDataException removeStale = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                NvmeImageUpdater.RemoveFileAsync(installedPath, removedPath, new string('0', 64)));
            Assert.AreEqual(OperationError.UefiDriverUpdateSourceChanged, removeStale.Message);
            Assert.IsFalse(File.Exists(removedPath));

            BiosImage restored = await NvmeImageUpdater.RemoveFileAsync(installedPath, removedPath, installed.Sha256);
            Assert.AreEqual(Path.GetFullPath(removedPath), restored.FilePath);
            Assert.AreEqual(image.Sha256, restored.Sha256);
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(removedPath));
            Assert.IsFalse(NvmeImageUpdater.Inspect(restored).HasOurDriver);
            Assert.IsFalse(NvmeImageUpdater.Inspect(restored).CanRemove);

            InvalidDataException removeMissing = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                NvmeImageUpdater.RemoveFileAsync(removedPath, Path.Combine(directory.FullName, "missing.bin"), restored.Sha256));
            Assert.AreEqual(NvmeReason.NotInstalled, removeMissing.Message);
            Assert.AreEqual(0, NvmeImageUpdater.Inspect(image).Modules.Count(module => module.Kind == NvmeModuleKind.OurDriver));
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(sourcePath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string ModuleIdentity(NvmeModule module) =>
        $"{module.Driver.FileGuid:D}|{module.Driver.VolumeOffset:X}|{module.Driver.FileOffset:X}|" +
        $"{module.Driver.FfsType:X2}|{module.Driver.Sha256}";

    private static byte[] BuildDriverFfs(Guid guid, string uiName, bool includePe, bool inverted)
    {
        using var sections = new MemoryStream();
        if (includePe)
        {
            WriteSection(sections, UefiPiCode.SectionPe32, BuildMinimalX64Pe());
        }
        byte[] namePayload = Encoding.Unicode.GetBytes(uiName + "\0");
        if (namePayload.Length % 4 != 0)
        {
            Array.Resize(ref namePayload, namePayload.Length + (4 - namePayload.Length % 4));
        }
        WriteSection(sections, UefiPiCode.SectionUserInterface, namePayload);
        return BuildFfs(guid, UefiPiCode.FfsDriver, sections.ToArray(), inverted, logicalState: 0x07);
    }

    private static void WriteSection(Stream stream, byte type, byte[] payload)
    {
        int size = 4 + payload.Length;
        Assert.AreEqual(0, size % 4, "Synthetic section size must be 4-byte aligned.");
        byte[] header = new byte[4];
        WriteU24(header, 0, size);
        header[3] = type;
        stream.Write(header);
        stream.Write(payload);
    }

    private static byte[] BuildFfs(Guid guid, byte type, byte[] sections, bool inverted, byte logicalState)
    {
        int size = AmiSecureBootSpecification.FfsFileHeaderBytes + sections.Length;
        byte[] file = new byte[size];
        file.AsSpan().Fill(inverted ? byte.MaxValue : byte.MinValue);
        file.AsSpan(0, AmiSecureBootSpecification.FfsFileHeaderBytes).Clear();
        sections.CopyTo(file.AsSpan(AmiSecureBootSpecification.FfsFileHeaderBytes));
        guid.TryWriteBytes(file);
        file[AmiSecureBootSpecification.FfsTypeOffset] = type;
        file[AmiSecureBootSpecification.FfsAttributesOffset] = 0;
        WriteU24(file, AmiSecureBootSpecification.FfsSizeOffset, size);
        file[AmiSecureBootSpecification.FfsStateOffset] = inverted
            ? unchecked((byte)~logicalState)
            : logicalState;
        if (!UefiFfsChecksum.TryRecalculate(file, AmiSecureBootSpecification.FfsFileHeaderBytes))
        {
            throw new InvalidDataException("Synthetic FFS checksum recalculation failed.");
        }
        return file;
    }

    private static byte[] BuildPadFfs(int size, bool inverted)
    {
        Assert.IsTrue(size >= 24);
        Assert.AreEqual(0, size % 8);
        byte[] pad = new byte[size];
        pad.AsSpan().Fill(inverted ? byte.MaxValue : byte.MinValue);
        pad.AsSpan(0, 16).Fill(byte.MaxValue);
        pad[AmiSecureBootSpecification.FfsTypeOffset] = UefiPiCode.FfsPad;
        pad[AmiSecureBootSpecification.FfsAttributesOffset] = 0;
        WriteU24(pad, AmiSecureBootSpecification.FfsSizeOffset, size);
        pad[AmiSecureBootSpecification.FfsStateOffset] = inverted
            ? unchecked((byte)~AmiSecureBootSpecification.FfsDataValidPrerequisiteMask)
            : AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        if (!UefiFfsChecksum.TryRecalculate(pad, AmiSecureBootSpecification.FfsFileHeaderBytes))
        {
            throw new InvalidDataException("Synthetic PAD checksum recalculation failed.");
        }
        return pad;
    }

    private static byte[] BuildMinimalX64Pe()
    {
        byte[] pe = new byte[0x180];
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0), 0x5A4D);
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C), 0x40);
        pe[0x40] = (byte)'P';
        pe[0x41] = (byte)'E';
        const int coff = 0x44;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff), 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff + 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff + 16), 0x00F0);
        const int optional = coff + 20;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(optional), 0x020B);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(optional + 68), 11);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(optional + 70), 0x0160);
        int section = optional + 0x00F0;
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(section + 36), 0x60000020);
        return pe;
    }

    private static void WriteVolume(byte[] destination, int offset, int length, bool inverted, params byte[][] files)
    {
        Span<byte> volume = destination.AsSpan(offset, length);
        volume.Fill(inverted ? byte.MaxValue : byte.MinValue);
        volume[..FvHeaderBytes].Clear();
        Ffs2FileSystem.TryWriteBytes(volume[UefiFirmwareSpecification.FirmwareVolumeFileSystemOffset..]);
        BinaryPrimitives.WriteUInt64LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeLengthOffset..], checked((ulong)length));
        UefiFirmwareSpecification.FirmwareVolumeSignature.CopyTo(
            volume[UefiFirmwareSpecification.FirmwareVolumeSignatureOffset..]);
        BinaryPrimitives.WriteUInt16LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeHeaderLengthOffset..], FvHeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeAttributesOffset..],
            inverted ? UefiFirmwareSpecification.FirmwareVolumeErasePolarityMask : 0u);
        volume[UefiFirmwareSpecification.FirmwareVolumeReservedOffset] = 0;
        volume[UefiFirmwareSpecification.FirmwareVolumeRevisionOffset] =
            UefiFirmwareSpecification.FirmwareVolumeRevision2;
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
            volume[UefiFirmwareSpecification.FirmwareVolumeChecksumOffset..], 0);
        uint sum = 0;
        for (int index = 0; index < FvHeaderBytes; index += sizeof(ushort))
        {
            sum += BinaryPrimitives.ReadUInt16LittleEndian(volume[index..]);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(
            volume[UefiFirmwareSpecification.FirmwareVolumeChecksumOffset..], unchecked((ushort)-sum));
    }

    private static int Align8(int value) => checked((value + 7) & ~7);

    private static void WriteU24(Span<byte> data, int offset, int value)
    {
        data[offset] = (byte)value;
        data[offset + 1] = (byte)(value >> 8);
        data[offset + 2] = (byte)(value >> 16);
    }
}

