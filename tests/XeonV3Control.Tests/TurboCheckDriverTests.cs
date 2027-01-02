using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TurboCheckDriverTests
{
    [TestMethod]
    public void TurboCheckBlocksInstallationInAnEmptyVolumeAndCanRemoveAnExistingCopy()
    {
        byte[] source = FirmwareTests.Image();
        BiosImage image = BiosImageLoader.Analyze(source);
        BiosImageLoader.EnsureValidBiosImage(image);

        TurboCheckDriverPlan plan = TurboCheckDriverImageUpdater.Plan(
            source, image, TurboCheckDriverRequest.EnsureCurrent);

        Assert.IsFalse(plan.CanExecute);
        Assert.AreEqual(TurboCheckDriverReason.NoSpace, plan.Reason);
        Assert.IsNull(plan.VolumeOffset);

        Assert.IsTrue(UefiFfsVolumeScanner.TryGetLayout(source, image.Volumes.Single(), out UefiFfsVolumeLayout layout));
        byte[] legacy = new EmbeddedTurboDriver(TurboCheckDriverImageUpdater.FileGuid,
            "Firmware.TurboCheck", "XeonV3TurboCheck.ffs").TemplateBytes;
        legacy[AmiSecureBootSpecification.FfsStateOffset] = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(legacy, AmiSecureBootSpecification.FfsFileHeaderBytes));
        legacy.CopyTo(source, layout.FirstFileOffset);
        image = BiosImageLoader.Analyze(source);

        Assert.AreEqual(1, TurboCheckDriverImageUpdater.InstalledCopies(image));
        Assert.IsFalse(TurboCheckDriverImageUpdater.IsCurrentInstallation(source, image));
        Assert.AreEqual(TurboCheckDriverReason.NoSpace, TurboCheckDriverImageUpdater.Plan(
            source, image, TurboCheckDriverRequest.EnsureCurrent).Reason);
        TurboCheckDriverPlan remove = TurboCheckDriverImageUpdater.Plan(source, image, TurboCheckDriverRequest.Remove);
        Assert.IsTrue(remove.CanExecute);
        Assert.AreEqual(0, TurboCheckDriverImageUpdater.InstalledCopies(
            BiosImageLoader.Analyze(TurboCheckDriverImageUpdater.Apply(source, remove))));
    }

    [TestMethod]
    public async Task EmbeddedDriverCommitValidatesBeforePublishing()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("firmware-commit-test-");
        try
        {
            string destination = Path.Combine(directory.FullName, "output.bin");
            byte[] sentinel = [1, 2, 3];
            await File.WriteAllBytesAsync(destination, sentinel);

            InvalidDataException error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                EmbeddedTurboDriver.CommitAsync(destination, [0], CancellationToken.None));
            Assert.AreEqual(FirmwareValidationError.ImageSize, error.Message);
            CollectionAssert.AreEqual(sentinel, await File.ReadAllBytesAsync(destination));
            Assert.AreEqual(1, directory.GetFileSystemInfos().Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [DataRow("tests/8DPV11.bin", "tests/TurboUnlock/SlimRG-v01.ffs")]
    [DataRow("tests/ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin",
        "src/XeonV3Control.Core/Firmware/TurboUnlock/XeonV3TurboUnlockS3_1C.v13.ffs")]
    [DataRow("tests/ReferenceBios/X10X9916DV10_DONOR.bin",
        "src/XeonV3Control.Core/Firmware/TurboUnlock/XeonV3TurboUnlock.v13.ffs")]
    [TestMethod]
    public async Task UnlockAddsOnlyItsOwnFfsToThePreparedImage(string fixture, string previousFixture)
    {
        string path = RepositoryTestFiles.Find(fixture.Split('/'));
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage stock = BiosImageLoader.Analyze(source);
        byte[] prepared = TurboBoostSetupImageUpdater.Apply(source, TurboBoostSetupImageUpdater.Plan(source, stock));
        DirectoryInfo directory = Directory.CreateTempSubdirectory("turbo-unlock-test-");
        try
        {
            string input = Path.Combine(directory.FullName, "prepared.bin");
            string output = Path.Combine(directory.FullName, "unlocked.bin");

            InvalidDataException notPrepared = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostUnlockImageUpdater.InstallFileAsync(path, output, stock.Sha256));
            Assert.AreEqual(TurboBoostUnlockImageUpdater.PreparationRequired, notPrepared.Message);
            Assert.IsFalse(File.Exists(output));

            await File.WriteAllBytesAsync(input, prepared);
            InvalidDataException changed = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostUnlockImageUpdater.InstallFileAsync(input, output, stock.Sha256));
            Assert.AreEqual(TurboCheckDriverReason.SourceChanged, changed.Message);
            Assert.IsFalse(File.Exists(output));

            BiosImage unlocked = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                input, output, BiosImageLoader.Analyze(prepared).Sha256);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.IsInstalled(unlocked));
            Assert.IsFalse(TurboBoostUnlockImageUpdater.HasModuleConflict(unlocked));
            Assert.IsTrue(TurboBoostSetupImageUpdater.IsPrepared(unlocked));
            Assert.AreEqual(1, unlocked.TurboBoostUnlock.RetainedUnlockModules.Count(module =>
                module.FileGuid == TurboBoostUnlockImageUpdater.FileGuid));
            UefiDriverInfo module = unlocked.UefiDrivers.Drivers.Single(driver =>
                driver.FileGuid == TurboBoostUnlockImageUpdater.FileGuid);
            Assert.AreEqual(UnlockResourceSha256("XeonV3TurboUnlock.ffs"), module.Sha256);
            Assert.AreEqual("SlimRG TurboBoost Unlock", module.Name);
            Assert.AreEqual("0.56", module.Version);
            UefiDriverInfo check = unlocked.UefiDrivers.Drivers.Single(driver =>
                driver.FileGuid == TurboCheckDriverImageUpdater.FileGuid);
            Assert.AreEqual(check.VolumeOffset, module.VolumeOffset);
            AssertOnlyRangeChanged(prepared, await File.ReadAllBytesAsync(output), module.FileOffset, module.FileSize);
            CollectionAssert.AreEqual(prepared, await File.ReadAllBytesAsync(input));

            string removed = Path.Combine(directory.FullName, "removed.bin");
            BiosImage restored = await TurboBoostUnlockImageUpdater.RemoveFileAsync(output, removed, unlocked.Sha256);
            Assert.IsFalse(TurboBoostUnlockImageUpdater.IsInstalled(restored));
            Assert.IsTrue(TurboBoostSetupImageUpdater.IsPrepared(restored));
            Assert.AreEqual(BiosImageLoader.Analyze(prepared).Sha256, restored.Sha256);
            Assert.AreEqual(0, restored.UefiDrivers.Drivers.Count(driver =>
                driver.FileGuid == TurboBoostUnlockImageUpdater.FileGuid));

            InvalidDataException alreadyInstalled = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostUnlockImageUpdater.InstallFileAsync(output, input, unlocked.Sha256));
            Assert.AreEqual(TurboCheckDriverReason.AlreadyCurrent, alreadyInstalled.Message);
            CollectionAssert.AreEqual(prepared, await File.ReadAllBytesAsync(input));

            string previousPath = Path.Combine(directory.FullName, "previous.bin");
            string upgradedPath = Path.Combine(directory.FullName, "upgraded.bin");
            byte[] previous = (byte[])prepared.Clone();
            byte[] previousModule = await File.ReadAllBytesAsync(RepositoryTestFiles.Find(previousFixture.Split('/')));
            var previousDriver = new EmbeddedTurboDriver(TurboBoostUnlockImageUpdater.FileGuid, previousModule,
                TurboCheckDriverImageUpdater.FileGuid);
            TurboCheckDriverPlan previousPlan = previousDriver.Plan(previous, BiosImageLoader.Analyze(previous),
                TurboCheckDriverRequest.EnsureCurrent, default);
            previousModule.CopyTo(previous, checked((int)previousPlan.FileOffset!.Value));
            await File.WriteAllBytesAsync(previousPath, previous);

            BiosImage previousImage = BiosImageLoader.Analyze(previous);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.CanUpdate(previousImage));
            BiosImage upgraded = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                previousPath, upgradedPath, previousImage.Sha256);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.IsInstalled(upgraded));
            Assert.AreEqual(unlocked.Sha256, upgraded.Sha256);
            CollectionAssert.AreEqual(previous, await File.ReadAllBytesAsync(previousPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    [DataRow("v09", true, true)]
    [DataRow("v10", false, true)]
    [DataRow("v09", true, false)]
    [DataRow("v10", false, false)]
    [DataRow("v11", false, true)]
    [DataRow("v12", false, true)]
    [DataRow("v13", false, true)]
    [DataRow("v14", false, true)]
    [DataRow("v15", false, true)]
    [DataRow("v16", false, true)]
    public async Task UnlockUpdatePreservesSupportedSettingsAndNeighborWithLegacyCopies(
        string version, bool experimentalReplay, bool hasCoreAndCacheOffsets)
    {
        byte[] stock = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        BiosImage stockImage = BiosImageLoader.Analyze(stock);
        byte[] source = TurboBoostSetupImageUpdater.Apply(stock, TurboBoostSetupImageUpdater.Plan(stock, stockImage));
        BiosImage prepared = BiosImageLoader.Analyze(source);
        TurboCheckDriverPlan install = TurboBoostUnlockImageUpdater.Driver.Plan(
            source, prepared, TurboCheckDriverRequest.EnsureCurrent, default);
        int offset = checked((int)install.FileOffset!.Value);
        FirmwareVolume volume = prepared.Volumes.Single(item => item.Offset == install.VolumeOffset);
        Assert.IsTrue(UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout));

        string previousResource = version is "v14" or "v15" or "v16"
            ? $"XeonV3TurboUnlock.{version}.ffs"
            : $"XeonV3TurboUnlockS3_1B.{version}.ffs";
        byte[] previous = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Firmware",
            "TurboUnlock", previousResource));
        UndervoltProfile profile = UndervoltProfile.Create([new(0, hasCoreAndCacheOffsets ? -40 : 0, hasCoreAndCacheOffsets ? -30 : 0)]);
        UndervoltProfile expectedProfile = hasCoreAndCacheOffsets ? profile : UndervoltProfile.Disabled;
        if (hasCoreAndCacheOffsets && version is "v09" or "v10")
            expectedProfile = expectedProfile.WithOffset(0, 2, -10); // the legacy fourth field is SA now
        byte[] customized = UndervoltFfsProfile.Customize(previous, profile, default);
        if (version is "v09" or "v10")
        {
            Assert.IsTrue(AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(customized, default, out byte[] expanded,
                out _, out _, out _));
            ReadOnlySpan<byte> magic = "SLIMRG_UV_CFG03\0"u8;
            int marker = expanded.AsSpan().IndexOf(magic);
            Assert.IsTrue(marker >= 0);
            int config = marker + magic.Length;
            BinaryPrimitives.WriteInt32LittleEndian(expanded.AsSpan(config + 16), -10);
            if (experimentalReplay)
                BinaryPrimitives.WriteUInt32LittleEndian(expanded.AsSpan(config + UndervoltProfile.ByteSize), 2);
            customized = AmiLzmaFfsEditor.RepackFinalGuidedSection(customized, expanded, default);
        }
        Assert.AreEqual((byte)0xFF, layout.EraseByte);
        int neighborOffset = UefiFfsVolumeScanner.Align(layout.Start, offset + customized.Length, 8);
        UefiDriverInfo check = prepared.UefiDrivers.Drivers.Single(item => item.FileGuid == TurboCheckDriverImageUpdater.FileGuid);
        byte[] neighbor = source.AsSpan(checked((int)check.FileOffset), check.FileSize).ToArray();
        Guid neighborGuid = new("db77a252-62e1-4c94-a139-0ab64cc34b22");
        Assert.IsTrue(neighborGuid.TryWriteBytes(neighbor));
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(neighbor, AmiSecureBootSpecification.FfsFileHeaderBytes));
        customized.CopyTo(source, offset);
        neighbor.CopyTo(source, neighborOffset);

        DirectoryInfo directory = Directory.CreateTempSubdirectory("turbo-unlock-profile-");
        try
        {
            string input = Path.Combine(directory.FullName, "legacy.bin");
            string output = Path.Combine(directory.FullName, "updated.bin");
            await File.WriteAllBytesAsync(input, source);
            BiosImage legacy = BiosImageLoader.Analyze(source);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.CanUpdate(legacy));
            Assert.IsTrue(TurboBoostUnlockImageUpdater.InstalledDriverSupportsS3(legacy) == true);
            Assert.AreEqual(expectedProfile, TurboBoostUnlockImageUpdater.InstalledUndervolt(legacy));
            BiosImage updated = await TurboBoostUnlockImageUpdater.InstallFileAsync(input, output, legacy.Sha256);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.IsInstalled(updated));
            Assert.AreEqual(expectedProfile, TurboBoostUnlockImageUpdater.InstalledUndervolt(updated));
            UefiDriverInfo module = updated.UefiDrivers.Drivers.Single(item => item.FileGuid == TurboBoostUnlockImageUpdater.FileGuid);
            int currentOffset = checked((int)module.FileOffset);
            Assert.IsTrue(currentOffset + module.FileSize <= neighborOffset || currentOffset >= neighborOffset + neighbor.Length);
            byte[] bytes = await File.ReadAllBytesAsync(output);
            Assert.IsTrue(bytes.AsSpan(neighborOffset, neighbor.Length).SequenceEqual(neighbor));
            byte[] current = TurboBoostUnlockImageUpdater.Driver.TemplateBytes;
            Assert.IsTrue(UndervoltFfsProfile.TryRecognize(bytes.AsSpan(checked((int)module.FileOffset), module.FileSize), current,
                default, out UndervoltProfile actual));
            Assert.AreEqual(expectedProfile, actual);

            int secondOffset = UefiFfsVolumeScanner.Align(layout.Start, neighborOffset + neighbor.Length, 8);
            customized.CopyTo(source, secondOffset);
            BiosImage identicalCopies = BiosImageLoader.Analyze(source);
            Assert.AreEqual(2, TurboBoostUnlockImageUpdater.InstalledUnlockCopies(identicalCopies));
            Assert.IsTrue(TurboBoostUnlockImageUpdater.CanUpdate(identicalCopies));
            string duplicateInput = Path.Combine(directory.FullName, "identical-copies.bin");
            string consolidatedOutput = Path.Combine(directory.FullName, "consolidated.bin");
            await File.WriteAllBytesAsync(duplicateInput, source);
            BiosImage consolidated = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                duplicateInput, consolidatedOutput, identicalCopies.Sha256);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.IsInstalled(consolidated));
            Assert.AreEqual(1, TurboBoostUnlockImageUpdater.InstalledUnlockCopies(consolidated));
            Assert.AreEqual(updated.Sha256, consolidated.Sha256);
            Assert.AreEqual(identicalCopies.Sha256, (await BiosImageLoader.LoadValidatedAsync(duplicateInput)).Sha256);

            int duplicateOffset = currentOffset == offset ? secondOffset : offset;
            customized.CopyTo(bytes, duplicateOffset);
            string duplicate = Path.Combine(directory.FullName, "duplicate.bin");
            string removed = Path.Combine(directory.FullName, "removed.bin");
            if (version == "v12")
            {
                await File.WriteAllBytesAsync(duplicate, bytes);
                BiosImage mixed = BiosImageLoader.Analyze(bytes);
                Assert.AreEqual(2, TurboBoostUnlockImageUpdater.InstalledUnlockCopies(mixed));
                Assert.IsTrue(TurboBoostUnlockImageUpdater.CanUpdate(mixed));
                BiosImage mixedUpdated = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                    duplicate, Path.Combine(directory.FullName, "mixed-updated.bin"), mixed.Sha256);
                Assert.AreEqual(updated.Sha256, mixedUpdated.Sha256);
            }

            if (version == "v10" && !hasCoreAndCacheOffsets)
            {
                byte[] previousS3 = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("tests", "TurboUnlock",
                    "v07", "XeonV3TurboUnlockS3_1B.ffs"));
                previousS3[AmiSecureBootSpecification.FfsStateOffset] = 0xF8;
                Assert.IsTrue(UefiFfsChecksum.TryRecalculate(previousS3, AmiSecureBootSpecification.FfsFileHeaderBytes));
                byte[] mixed = (byte[])bytes.Clone();
                mixed.AsSpan(currentOffset, module.FileSize).Fill(layout.EraseByte);
                previousS3.CopyTo(mixed, currentOffset);
                await File.WriteAllBytesAsync(duplicate, mixed);
                BiosImage mixedImage = BiosImageLoader.Analyze(mixed);
                Assert.AreEqual(2, TurboBoostUnlockImageUpdater.InstalledUnlockCopies(mixedImage));
                Assert.IsTrue(TurboBoostUnlockImageUpdater.CanRemove(mixedImage));
                Assert.IsTrue(TurboBoostUnlockImageUpdater.CanUpdate(mixedImage));
                BiosImage mixedUpdated = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                    duplicate, Path.Combine(directory.FullName, "mixed-v07-updated.bin"), mixedImage.Sha256);
                Assert.AreEqual(updated.Sha256, mixedUpdated.Sha256);
            }

            if (version == "v13")
            {
                byte[] previousBoot = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("src", "XeonV3Control.Core",
                    "Firmware", "TurboUnlock", "XeonV3TurboUnlock.v13.ffs"));
                byte[] customizedBoot = UndervoltFfsProfile.Customize(previousBoot, profile, default);
                byte[] mixed = (byte[])bytes.Clone();
                mixed.AsSpan(currentOffset, module.FileSize).Fill(layout.EraseByte);
                customizedBoot.CopyTo(mixed, currentOffset);
                await File.WriteAllBytesAsync(duplicate, mixed);
                BiosImage mixedImage = BiosImageLoader.Analyze(mixed);
                Assert.AreEqual(2, TurboBoostUnlockImageUpdater.InstalledUnlockCopies(mixedImage));
                Assert.IsTrue(TurboBoostUnlockImageUpdater.CanUpdate(mixedImage));
                BiosImage mixedUpdated = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                    duplicate, Path.Combine(directory.FullName, "mixed-v13-updated.bin"), mixedImage.Sha256);
                Assert.AreEqual(updated.Sha256, mixedUpdated.Sha256);
            }
            bytes.AsSpan(currentOffset, module.FileSize).Fill(layout.EraseByte);
            UndervoltProfile differentProfile = UndervoltProfile.Create([new(0, -50, -30)]);
            byte[] differentSettings = UndervoltFfsProfile.Customize(current, differentProfile, default);
            differentSettings.CopyTo(bytes, currentOffset);
            await File.WriteAllBytesAsync(duplicate, bytes);
            BiosImage conflicted = BiosImageLoader.Analyze(bytes);
            Assert.AreEqual(2, TurboBoostUnlockImageUpdater.InstalledUnlockCopies(conflicted));
            Assert.IsTrue(TurboBoostUnlockImageUpdater.HasModuleConflict(conflicted));
            Assert.IsFalse(TurboBoostUnlockImageUpdater.CanUpdate(conflicted));
            InvalidDataException blocked = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostUnlockImageUpdater.InstallFileAsync(duplicate, removed, conflicted.Sha256));
            Assert.AreEqual(TurboBoostUnlockImageUpdater.ModuleConflict, blocked.Message);
            Assert.IsFalse(File.Exists(removed));
            Assert.IsTrue(TurboBoostUnlockImageUpdater.CanRemove(conflicted));
            BiosImage clean = await TurboBoostUnlockImageUpdater.RemoveFileAsync(duplicate, removed, conflicted.Sha256);
            Assert.AreEqual(0, TurboBoostUnlockImageUpdater.InstalledUnlockCopies(clean));
            Assert.AreEqual(neighborOffset, clean.UefiDrivers.Drivers.Single(item => item.FileGuid == neighborGuid).FileOffset);
            Assert.IsTrue((await File.ReadAllBytesAsync(removed)).AsSpan(neighborOffset, neighbor.Length).SequenceEqual(neighbor));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task UnlockUpdatesAndRemovesARepackedVersionWithoutVoltageSettings()
    {
        byte[] stock = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        byte[] prepared = TurboBoostSetupImageUpdater.Apply(stock,
            TurboBoostSetupImageUpdater.Plan(stock, BiosImageLoader.Analyze(stock)));
        byte[] source = (byte[])prepared.Clone();
        BiosImage preparedImage = BiosImageLoader.Analyze(prepared);
        EmbeddedTurboDriver driver = TurboBoostUnlockImageUpdater.Driver;
        TurboCheckDriverPlan plan = driver.Plan(prepared, preparedImage, TurboCheckDriverRequest.EnsureCurrent, default);
        byte[] previous = File.ReadAllBytes(RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Firmware", "TurboUnlock",
            "XeonV3TurboUnlockS3_1B.v11.ffs"));
        Assert.IsTrue(AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(previous, default, out byte[] expanded,
            out _, out _, out _));
        byte[] repacked = AmiLzmaFfsEditor.RepackFinalGuidedSection(previous, expanded, default);
        Assert.IsFalse(repacked.AsSpan().SequenceEqual(previous));
        repacked.CopyTo(source, checked((int)plan.FileOffset!.Value));
        BiosImage legacy = BiosImageLoader.Analyze(source);
        Assert.IsTrue(TurboBoostUnlockImageUpdater.CanUpdate(legacy));
        Assert.IsTrue(TurboBoostUnlockImageUpdater.CanRemove(legacy));
        Assert.AreEqual(UndervoltProfile.Disabled, TurboBoostUnlockImageUpdater.InstalledUndervolt(legacy));

        DirectoryInfo directory = Directory.CreateTempSubdirectory("turbo-unlock-repacked-");
        try
        {
            string input = Path.Combine(directory.FullName, "legacy.bin");
            string output = Path.Combine(directory.FullName, "updated.bin");
            string restored = Path.Combine(directory.FullName, "restored.bin");
            await File.WriteAllBytesAsync(input, source);
            BiosImage updated = await TurboBoostUnlockImageUpdater.InstallFileAsync(input, output, legacy.Sha256);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.IsInstalled(updated));
            Assert.AreEqual(1, TurboBoostUnlockImageUpdater.InstalledUnlockCopies(updated));
            Assert.AreEqual(UndervoltProfile.Disabled, TurboBoostUnlockImageUpdater.InstalledUndervolt(updated));
            BiosImage removed = await TurboBoostUnlockImageUpdater.RemoveFileAsync(output, restored, updated.Sha256);
            Assert.AreEqual(preparedImage.Sha256, removed.Sha256);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void UnlockGuidAndLabelDoNotAuthorizeAnAlteredExecutable()
    {
        byte[] stock = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        byte[] source = TurboBoostSetupImageUpdater.Apply(stock,
            TurboBoostSetupImageUpdater.Plan(stock, BiosImageLoader.Analyze(stock)));
        BiosImage prepared = BiosImageLoader.Analyze(source);
        EmbeddedTurboDriver driver = TurboBoostUnlockImageUpdater.Driver;
        TurboCheckDriverPlan plan = driver.Plan(source, prepared, TurboCheckDriverRequest.EnsureCurrent, default);
        byte[] template = driver.TemplateBytes;
        Assert.IsTrue(AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(template, default, out byte[] expanded,
            out _, out _, out _));
        // Change a PE byte outside the customizable profile, leaving the FFS metadata intact.
        expanded[^1] ^= 1;
        byte[] altered = AmiLzmaFfsEditor.RepackFinalGuidedSection(template, expanded, default);
        altered.CopyTo(source, checked((int)plan.FileOffset!.Value));

        BiosImage image = BiosImageLoader.Analyze(source);
        UefiDriverInfo module = image.UefiDrivers.Drivers.Single(item =>
            item.FileGuid == TurboBoostUnlockImageUpdater.FileGuid);
        Assert.AreEqual("SlimRG TurboBoost Unlock", module.Name);
        Assert.IsFalse(string.IsNullOrWhiteSpace(module.Version));
        Assert.IsFalse(TurboBoostUnlockImageUpdater.IsInstalled(image));
        Assert.IsTrue(TurboBoostUnlockImageUpdater.HasModuleConflict(image));
        Assert.IsFalse(TurboBoostUnlockImageUpdater.CanRemove(image));
        Assert.IsFalse(TurboBoostUnlockImageUpdater.CanUpdate(image));
    }

    [TestMethod]
    public async Task UnrecognizedUnlockVersionRequiresACleanImage()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage stock = BiosImageLoader.Analyze(source);
        byte[] prepared = TurboBoostSetupImageUpdater.Apply(source, TurboBoostSetupImageUpdater.Plan(source, stock));
        DirectoryInfo directory = Directory.CreateTempSubdirectory("turbo-own-version-");
        try
        {
            string preparedPath = Path.Combine(directory.FullName, "prepared.bin");
            string unlockedPath = Path.Combine(directory.FullName, "unlocked.bin");
            await File.WriteAllBytesAsync(preparedPath, prepared);
            UndervoltProfile profile = UndervoltProfile.Create(
                [new UndervoltPackage(0, -60, -60), new UndervoltPackage(1, -60, -60)]);
            BiosImage unlocked = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                preparedPath, unlockedPath, BiosImageLoader.Analyze(prepared).Sha256, profile);
            UefiDriverInfo module = unlocked.UefiDrivers.Drivers.Single(driver =>
                driver.FileGuid == TurboBoostUnlockImageUpdater.FileGuid);
            Assert.IsNotNull(module.Version);
            byte[] bytes = await File.ReadAllBytesAsync(unlockedPath);
            byte[] version = System.Text.Encoding.Unicode.GetBytes(module.Version);
            int at = bytes.AsSpan((int)module.FileOffset, module.FileSize).IndexOf(version);
            Assert.IsTrue(at >= 0, "UI version string not found in the installed FFS");
            // Keep the FFS GUID and name while changing the version to an unknown value.
            version[0] = (byte)'9';
            version.CopyTo(bytes, (int)module.FileOffset + at);
            string modifiedPath = Path.Combine(directory.FullName, "modified.bin");
            await File.WriteAllBytesAsync(modifiedPath, bytes);
            BiosImage modified = BiosImageLoader.Analyze(bytes);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.HasModuleConflict(modified));
            const string conflict = TurboBoostUnlockImageUpdater.ModuleConflict;

            string removedPath = Path.Combine(directory.FullName, "removed.bin");
            InvalidDataException removeFailure = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostUnlockImageUpdater.RemoveFileAsync(modifiedPath, removedPath, modified.Sha256));
            Assert.AreEqual(conflict, removeFailure.Message);
            Assert.IsFalse(File.Exists(removedPath));

            string updatedPath = Path.Combine(directory.FullName, "updated.bin");
            InvalidDataException updateFailure = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostUnlockImageUpdater.InstallFileAsync(modifiedPath, updatedPath, modified.Sha256));
            Assert.AreEqual(conflict, updateFailure.Message);
            Assert.IsFalse(File.Exists(updatedPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [DataRow("XeonV3TurboUnlockS3_1C.ffs")]
    [DataRow("XeonV3TurboUnlockS3_1B.ffs")]
    [DataRow("XeonV3TurboUnlockS3_11.ffs")]
    [TestMethod]
    public void PreviousV05S3DriverIsRecognizedInBothErasePolarities(string resource)
    {
        byte[] previous = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "TurboUnlock", "v05", resource));
        foreach (byte state in new byte[] { 0xF8, 0x07 })
        {
            previous[AmiSecureBootSpecification.FfsStateOffset] = state;
            Assert.IsTrue(UefiFfsChecksum.TryRecalculate(previous, AmiSecureBootSpecification.FfsFileHeaderBytes));
            string hash = Convert.ToHexString(SHA256.HashData(previous));
            Assert.IsTrue(TurboBoostUnlockImageUpdater.MatchesTemplate(TurboBoostUnlockImageUpdater.FileGuid, hash));
            Assert.AreNotEqual(UnlockResourceSha256("XeonV3TurboUnlock.ffs"), hash);
        }
    }

    [DataRow("XeonV3TurboUnlock.ffs")]
    [DataRow("XeonV3TurboUnlockS3_1C.ffs")]
    [DataRow("XeonV3TurboUnlockS3_1B.ffs")]
    [DataRow("XeonV3TurboUnlockS3_11.ffs")]
    [TestMethod]
    public void PreviousPatchV000005DriverIsRecognizedInBothErasePolarities(string resource)
    {
        byte[] previous = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "TurboUnlock", "v07", resource));
        foreach (byte state in new byte[] { 0xF8, 0x07 })
        {
            previous[AmiSecureBootSpecification.FfsStateOffset] = state;
            Assert.IsTrue(UefiFfsChecksum.TryRecalculate(previous, AmiSecureBootSpecification.FfsFileHeaderBytes));
            string hash = Convert.ToHexString(SHA256.HashData(previous));
            Assert.IsTrue(TurboBoostUnlockImageUpdater.MatchesTemplate(TurboBoostUnlockImageUpdater.FileGuid, hash));
            Assert.AreNotEqual(UnlockResourceSha256("XeonV3TurboUnlock.ffs"), hash);
        }
    }

    [DataRow("tests/ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin")]
    [DataRow("tests/TurboUnlock/ForeignCleanup/jg_x99m_gaming_d4_stock.bin")]
    [DataRow("tests/8DPV11.bin")]
    [DataRow("tests/ReferenceBios/X10X9916DV10_DONOR.bin")]
    [TestMethod]
    public async Task UnlockS3EvidenceRequiresTheAmiProducerConsumerAndPcdProvider(string fixture)
    {
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(RepositoryTestFiles.Find(fixture.Split('/')));
        Assert.IsTrue(TurboBoostUnlockImageUpdater.HasS3ResumeProfile(image));

        BiosImage incomplete = image with { UefiDrivers = image.UefiDrivers with { Incomplete = true } };
        Assert.IsFalse(TurboBoostUnlockImageUpdater.HasS3ResumeProfile(incomplete));

        Guid[] required = [new("40beab40-cece-4909-b133-20a413ae19e9"),
            new("a3ff0ef5-0c28-42f5-b544-8c7de1e80014"), new("80cf7257-87ab-47f9-a3fe-d50b76d89541")];
        foreach (Guid guid in required)
        {
            UefiDriverInfo module = image.UefiDrivers.Drivers.Single(driver => driver.FileGuid == guid);
            BiosImage WithoutOrWithExtraCopy(bool extra) => image with
            {
                UefiDrivers = image.UefiDrivers with
                {
                    Drivers = extra ? [..image.UefiDrivers.Drivers, module] :
                        image.UefiDrivers.Drivers.Where(driver => driver.FileGuid != guid).ToArray()
                }
            };
            Assert.IsFalse(TurboBoostUnlockImageUpdater.HasS3ResumeProfile(WithoutOrWithExtraCopy(false)));
            Assert.IsFalse(TurboBoostUnlockImageUpdater.HasS3ResumeProfile(WithoutOrWithExtraCopy(true)));
        }
    }

    private static string UnlockResourceSha256(string fileName) => Convert.ToHexString(SHA256.HashData(
        File.ReadAllBytes(RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Firmware", "TurboUnlock", fileName))));

    [TestMethod]
    public async Task TurboBoostSetupRemovesCpuPatchAndInstallsCurrentDriverAtomically()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);

        Assert.IsTrue(sourceImage.TurboBoostUnlock.HasXeonE5V3CpuPatch);
        Assert.AreEqual(
            sourceImage.TurboBoostUnlock.XeonE5V3CpuPatches.Count,
            sourceImage.TurboBoostUnlock.RemovableXeonE5V3CpuPatchCount);
        Assert.AreEqual(0, TurboCheckDriverImageUpdater.InstalledCopies(sourceImage));
        Assert.IsFalse(TurboBoostSetupImageUpdater.IsPrepared(sourceImage));

        TurboBoostSetupPlan plan = TurboBoostSetupImageUpdater.Plan(source, sourceImage);
        Assert.IsTrue(plan.CanExecute);
        Assert.IsTrue(plan.RemovesCpuPatch);
        Assert.IsTrue(plan.UpdatesCStates);
        Assert.AreEqual(2048, plan.IccMax);
        Assert.AreEqual(true, plan.TStatesDisabled);
        Assert.AreEqual("Custom", plan.PowerTechnology);
        Assert.AreEqual(TurboCheckDriverMutation.Install, plan.DriverPlan.Mutation);

        byte[] updatedBytes = TurboBoostSetupImageUpdater.Apply(source, plan);
        BiosImage updated = BiosImageLoader.Analyze(updatedBytes);
        BiosImageLoader.EnsureValidBiosImage(updated);

        Assert.AreEqual(source.Length, updatedBytes.Length);
        Assert.IsFalse(updated.TurboBoostUnlock.HasXeonE5V3CpuPatch);
        Assert.AreEqual(0, updated.TurboBoostUnlock.XeonE5V3CpuPatches.Count);
        Assert.AreEqual(1, TurboCheckDriverImageUpdater.InstalledCopies(updated));
        Assert.IsTrue(TurboCheckDriverImageUpdater.IsCurrentInstallation(updatedBytes, updated));
        Assert.IsTrue(TurboBoostSetupImageUpdater.IsPrepared(updated));
        Assert.AreEqual(TurboBoostCStateDefaults.Configured, updated.CStateDefaults);

        TurboBoostSetupPlan current = TurboBoostSetupImageUpdater.Plan(updatedBytes, updated);
        Assert.IsFalse(current.CanExecute);
        Assert.AreEqual(TurboCheckDriverReason.AlreadyCurrent, current.Reason);

        const int packageDefault = 0x8002EE;
        updatedBytes[packageDefault] = 3;
        BiosImage previousDefaults = BiosImageLoader.Analyze(updatedBytes);
        TurboBoostSetupPlan defaultsOnly = TurboBoostSetupImageUpdater.Plan(updatedBytes, previousDefaults);
        Assert.IsTrue(defaultsOnly.CanExecute);
        Assert.IsTrue(defaultsOnly.UpdatesCStates);
        Assert.IsFalse(defaultsOnly.RemovesCpuPatch);
        Assert.AreEqual(TurboCheckDriverMutation.None, defaultsOnly.DriverPlan.Mutation);
        byte[] corrected = TurboBoostSetupImageUpdater.Apply(updatedBytes, defaultsOnly);
        updatedBytes[packageDefault] = 1;
        CollectionAssert.AreEqual(updatedBytes, corrected);
    }

    [TestMethod]
    public void PreparationReportsOnlyTheEstablishedManagedSettings()
    {
        CollectionAssert.AreEquivalent(new[]
        {
            "Package C State limit", "Package C State Support",
            "CPU C3 report", "CPU C3 State Support",
            "CPU C6 report", "CPU C6 State Support",
            "Pkg Clmp Lim1", "Pkg Clmp Lim2", "Current Config",
            "Turbo Pwr Limit Lock", "Long Pwr Limit Ovrd", "Short Dur Pwr Limit En",
            "Package Clamping Limit1", "Package Clamping Limit2", "Turbo Power Limit Lock",
            "Long Power Limit Override", "Short Duration Power Limit Enable",
            "Current Limitation", "ACPI T-States", "Power Technology",
            "APIC Physical Mode", "xHCI Mode", "Port 60/64 Emulation",
            "USB Precondition", "MemTest", "PERF_P_LIMIT_EN",
            "Long Dur Pwr Limit", "Long Dur Time Window", "Short Dur Pwr Limit",
            "Current limitation in 1/8 A increments",
            "FAST_RAPL_NSTRIKE_PL2_DUTY_CYCLE"
        }, TurboBoostSetupImageUpdater.ManagedSettings.ToArray());
    }

    [DataRow("tests/8DPV11.bin", 0x8002EE, 0x03, 0x00, 0x01)]
    [DataRow("tests/ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin", 0x800304, 0x00, 0x01, 0x00)]
    [DataRow("tests/ReferenceBios/X10X9916DV10_DONOR.bin", 0x8005B9, 0x01, 0x00, 0x00)]
    [DataRow("tests/TurboUnlock/ForeignCleanup/jg_x99m_gaming_d4_stock.bin", 0x8002EF, 0x00, 0x01, 0x00)]
    [TestMethod]
    public async Task CStateDefaultsMatchTheFixtureStoreAndPreserveUnrelatedDefaults(
        string fixture, int offset, int package, int c3, int c6)
    {
        string path = RepositoryTestFiles.Find(fixture.Split('/'));
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage bios = BiosImageLoader.Analyze(source);
        Assert.AreEqual(TurboBoostCStateDefaults.NeedsUpdate, bios.CStateDefaults);
        CollectionAssert.AreEqual(new[] { (byte)package, (byte)c3, (byte)c6 }, source[offset..(offset + 3)]);

        byte[] prepared = AmiCStateDefaultsEditor.Apply(source, bios, default);
        Assert.AreEqual(source.Length, prepared.Length);
        CollectionAssert.AreEqual(new byte[] { 1, 1, 0 }, prepared[offset..(offset + 3)]);

        // This fixture range covers the entire standard defaults store and its adjacent space.
        const int storeStart = 0x800060;
        const int storeEnd = 0x840000;
        List<(int Start, int Length)> ranges = IntelSetupRanges(source, bios);
        Assert.IsTrue(ranges.Count > 0, "IntelSetup records not found");
        for (int i = storeStart; i < storeEnd; i++)
        {
            if (i >= offset && i < offset + 3)
            {
                continue; // the C-state tuple asserted above
            }
            if (source[i] == prepared[i])
            {
                continue;
            }
            Assert.IsTrue(ranges.Any(range => i >= range.Start && i < range.Start + range.Length),
                $"change outside IntelSetup at 0x{i:X}");
            CollectionAssert.Contains(new byte[] { 0, 3, 56, 64, 250, 0x2C, 1 }, prepared[i],
                $"unexpected value at 0x{i:X}");
        }
        Assert.AreEqual(TurboBoostCStateDefaults.Configured, BiosImageLoader.Analyze(prepared).CStateDefaults);
    }

    private static readonly Guid NvarStoreFile = new("cef5b9a3-476d-497f-9fdc-e98143e0422c");
    private static readonly Guid AmiDefaults = new("4599d26f-1a11-49b8-b91f-858745cff824");
    private static readonly Guid IntelSetupGuid = new("EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9");

    [TestMethod]
    public async Task PowerLimitsEditPreparedImageAndPreserveTheOtherLimitAndFirmware()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage image = BiosImageLoader.Analyze(source);
        byte[] prepared = TurboBoostSetupImageUpdater.Apply(source, TurboBoostSetupImageUpdater.Plan(source, image));
        BiosImage preparedImage = BiosImageLoader.Analyze(prepared);
        Assert.AreEqual(new TurboPowerLimits(250, 300), preparedImage.SetupPowerLimits);

        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string input = Path.Combine(directory, "prepared.bin");
            string output = Path.Combine(directory, "limits.bin");
            await File.WriteAllBytesAsync(input, prepared);
            var invalid = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostSetupImageUpdater.ApplyPowerLimitsFileAsync(input, output, preparedImage.Sha256, new(320, 0)));
            Assert.AreEqual(OperationError.TurboPowerLimitsInvalid, invalid.Message);
            Assert.IsFalse(File.Exists(output));

            BiosImage result = await TurboBoostSetupImageUpdater.ApplyPowerLimitsFileAsync(
                input, output, preparedImage.Sha256, new(120, 0));
            Assert.AreEqual(new TurboPowerLimits(120, 300), result.SetupPowerLimits);
            Assert.AreEqual(preparedImage.CStateDefaults, result.CStateDefaults);
            CollectionAssert.AreEqual(prepared, await File.ReadAllBytesAsync(input));
            byte[] updated = await File.ReadAllBytesAsync(output);
            Assert.AreEqual(prepared.Length, updated.Length);
            var stores = IntelSetupRanges(prepared, preparedImage);
            Assert.IsTrue(stores.Count > 0);
            for (int offset = 0; offset < updated.Length; offset++)
            {
                if (prepared[offset] != updated[offset])
                    Assert.IsTrue(stores.Any(store => offset >= store.Start && offset < store.Start + store.Length),
                        $"Change outside IntelSetup at 0x{offset:X}.");
            }
            var installed = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                output, Path.Combine(directory, "unlock.bin"), result.Sha256);
            Assert.AreEqual(new TurboPowerLimits(120, 300), TurboBoostUnlockImageUpdater.InstalledPowerLimits(installed));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static List<(int Start, int Length)> IntelSetupRanges(ReadOnlySpan<byte> image, BiosImage bios)
    {
        var ranges = new List<(int Start, int Length)>();
        foreach (FirmwareVolume volume in bios.Volumes)
        {
            if (!volume.HeaderChecksumValid ||
                !UefiFfsVolumeScanner.TryReadFiles(image, volume, default, out _, out var files))
            {
                continue;
            }
            foreach (UefiFfsFileLocation file in files)
            {
                if (file.Guid != NvarStoreFile || file.State != FfsFileState.DataValid)
                {
                    continue;
                }
                ReadOnlySpan<byte> raw = image.Slice(file.Offset + file.HeaderSize, file.Size - file.HeaderSize);
                if (AmiCStateDefaultsEditor.TryFindNvar(raw, "IntelSetup", IntelSetupGuid, out int at, out int size))
                {
                    ranges.Add((file.Offset + file.HeaderSize + at, size));
                }
                if (AmiCStateDefaultsEditor.TryFindNvar(raw, "StdDefaults", AmiDefaults, out int defaults, out int ds))
                {
                    if (AmiCStateDefaultsEditor.TryFindNvar(raw.Slice(defaults, ds), "IntelSetup", IntelSetupGuid,
                            out int nested, out int ns))
                    {
                        ranges.Add((file.Offset + file.HeaderSize + defaults + nested, ns));
                    }
                }            }
        }
        return ranges;
    }

    [TestMethod]
    public async Task NestedDxeSupportsPreparationAndUnlockRoundTripAndRejectsAuthenticatedContainers()
    {
        byte[] stock = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        BiosImage stockImage = BiosImageLoader.Analyze(stock);
        var platformGuid = new Guid("abbce13d-e25a-4d9f-a1f9-2f7710786892");
        Assert.IsTrue(AmiLzmaFfsEditor.TryLocateUniqueFile(stock, stockImage, platformGuid, default, out var platform));
        var storeGuid = new Guid("cef5b9a3-476d-497f-9fdc-e98143e0422c");
        Assert.IsTrue(AmiLzmaFfsEditor.TryLocateUniqueFile(stock, stockImage, storeGuid, default, out var store));
        var originalPlatform = stock.AsSpan(platform.File.Offset, platform.File.Size);
        Assert.IsTrue(AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
            originalPlatform, default, out byte[] forms, out _, out _, out _));

        byte[] uncompressed = new byte[5 + forms.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(uncompressed, (uint)forms.Length);
        forms.CopyTo(uncompressed.AsSpan(5));
        byte[] section = AmiLzmaFfsEditor.BuildNormalSection(UefiPiCode.SectionCompression, uncompressed);
        int headerSize = platform.File.HeaderSize;
        int platformLength = headerSize + section.Length;
        byte[] inner = FirmwareTests.Image(BiosImageLoader.MinBiosImageBytes);
        int innerStart = BinaryPrimitives.ReadUInt16LittleEndian(inner.AsSpan(UefiFirmwareSpecification.FirmwareVolumeHeaderLengthOffset));
        var nestedPlatform = inner.AsSpan(innerStart, platformLength);
        originalPlatform[..headerSize].CopyTo(nestedPlatform);
        var size = nestedPlatform[AmiSecureBootSpecification.FfsSizeOffset..];
        size[0] = (byte)platformLength;
        size[1] = (byte)(platformLength >> 8);
        size[2] = (byte)(platformLength >> 16);
        nestedPlatform[AmiSecureBootSpecification.FfsStateOffset] = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        section.CopyTo(nestedPlatform[headerSize..]);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(nestedPlatform, headerSize));

        int padStart = UefiFfsVolumeScanner.Align(0, innerStart + platformLength, AmiSecureBootSpecification.FfsAlignmentBytes);
        // The unlock FFS is ~33 KiB; the real target volume has ~1.8 MiB free, so the
        // synthetic PAD only needs to be larger than the driver plus its alignment.
        const int padSize = 40 * 1024;
        Span<byte> pad = inner.AsSpan(padStart, padSize);
        pad[AmiSecureBootSpecification.FfsTypeOffset] = UefiPiCode.FfsPad;
        pad[AmiSecureBootSpecification.FfsSizeOffset + 1] = padSize >> 8;
        pad[AmiSecureBootSpecification.FfsStateOffset] = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(pad, AmiSecureBootSpecification.FfsFileHeaderBytes));
        // Keep a following FFS at its original offset after shrinking and then restoring the PAD.
        int neighborOffset = padStart + padSize;
        Span<byte> neighbor = inner.AsSpan(neighborOffset, AmiSecureBootSpecification.FfsFileHeaderBytes);
        Guid neighborGuid = new("c4a8ea8b-7789-4904-b612-f6a21e7a5b45");
        neighborGuid.TryWriteBytes(neighbor);
        neighbor[AmiSecureBootSpecification.FfsTypeOffset] = 0x01;
        neighbor[AmiSecureBootSpecification.FfsSizeOffset] = (byte)neighbor.Length;
        neighbor[AmiSecureBootSpecification.FfsStateOffset] = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(neighbor, neighbor.Length));

        byte[] nestedSection = AmiLzmaFfsEditor.BuildNormalSection(UefiPiCode.SectionFirmwareVolumeImage, inner);
        byte[] template = TurboBoostUnlockImageUpdater.Driver.TemplateBytes;
        byte[] container = AmiLzmaFfsEditor.RepackFinalGuidedSection(template, nestedSection, default);
        Assert.IsTrue(AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
            container, default, out _, out int guidedOffset, out _, out int guidedDataOffset));
        var containerGuid = new Guid("9e21fd93-9c72-4c15-8c4b-e77f1db2d792");
        containerGuid.TryWriteBytes(container);
        container[AmiSecureBootSpecification.FfsTypeOffset] = UefiPiCode.FfsFirmwareVolumeImage;
        container[AmiSecureBootSpecification.FfsStateOffset] = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        int attributesOffset = guidedOffset + guidedDataOffset - UefiPiCode.GuidedAttributesBytes;
        BinaryPrimitives.WriteUInt16LittleEndian(container.AsSpan(attributesOffset), UefiPiCode.GuidedProcessingRequired);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(container, AmiSecureBootSpecification.FfsFileHeaderBytes));

        byte[] source = FirmwareTests.Image();
        int storeOffset = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(UefiFirmwareSpecification.FirmwareVolumeHeaderLengthOffset));
        var outsideStore = source.AsSpan(storeOffset, store.File.Size);
        stock.AsSpan(store.File.Offset, store.File.Size).CopyTo(outsideStore);
        outsideStore[AmiSecureBootSpecification.FfsStateOffset] = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        int containerOffset = UefiFfsVolumeScanner.Align(0, storeOffset + store.File.Size, AmiSecureBootSpecification.FfsAlignmentBytes);
        container.CopyTo(source, containerOffset);

        BiosImage sourceImage = BiosImageLoader.Analyze(source);
        Assert.AreEqual(TurboBoostCStateDefaults.NeedsUpdate, sourceImage.CStateDefaults);
        byte[] updated = AmiCStateDefaultsEditor.Apply(source, sourceImage, default);
        BiosImage updatedImage = BiosImageLoader.Analyze(updated);
        Assert.AreEqual(TurboBoostCStateDefaults.Configured, updatedImage.CStateDefaults);
        CollectionAssert.AreEqual(updated, AmiCStateDefaultsEditor.Apply(updated, updatedImage, default));
        int packageDefault = storeOffset + (0x8002EE - store.File.Offset);
        CollectionAssert.AreEqual(new byte[] { 1, 1, 0 }, updated[packageDefault..(packageDefault + 3)]);
        Assert.IsTrue(source.AsSpan(0, packageDefault).SequenceEqual(updated.AsSpan(0, packageDefault)));
        int[] other = Enumerable.Range(packageDefault + 3, containerOffset - packageDefault - 3)
            .Where(index => source[index] != updated[index]).ToArray();
        // Only the managed RAPL and platform switch writes may differ outside the triplet.
        Assert.IsTrue(other.Length <= 10);
        for (int at = 0; at < other.Length;)
        {
            int index = other[at];
            int width = at + 1 < other.Length && other[at + 1] == index + 1 ? 2 : 1;
            int value = updated[index] | (width == 2 ? updated[index + 1] << 8 : 0);
            Assert.IsTrue(value is 250 or 300 or 56 or 3 or 1 or 0, $"unexpected managed byte 0x{value:X}");
            at += width;
        }

        TurboBoostSetupPlan setupPlan = TurboBoostSetupImageUpdater.Plan(source, sourceImage);
        Assert.IsTrue(setupPlan.CanExecute, setupPlan.Reason);
        Assert.IsTrue(setupPlan.DriverPlan.IsNested);
        Assert.IsFalse(TurboCheckDriverImageUpdater.Plan(source, sourceImage,
            TurboCheckDriverRequest.EnsureCurrent, default, preferNested: false).IsNested,
            "Explicit outer selection must not be hijacked by the nested volume");
        byte[] prepared = TurboBoostSetupImageUpdater.Apply(source, setupPlan);
        BiosImage preparedImage = BiosImageLoader.Analyze(prepared);
        Assert.IsTrue(TurboBoostSetupImageUpdater.IsPrepared(preparedImage));
        Assert.AreEqual(0, preparedImage.UefiDrivers.Drivers.Count);
        Assert.IsTrue(LzmaFirmwareVolume.TryOpen(prepared, preparedImage, default, out var expanded));
        Assert.IsTrue(expanded.Expanded.AsSpan(neighborOffset + UefiPiCode.CommonSectionHeaderBytes,
            AmiSecureBootSpecification.FfsFileHeaderBytes).SequenceEqual(inner.AsSpan(neighborOffset,
            AmiSecureBootSpecification.FfsFileHeaderBytes)));

        DirectoryInfo directory = Directory.CreateTempSubdirectory("nested-dxe-test-");
        try
        {
            string input = Path.Combine(directory.FullName, "prepared.bin");
            string installed = Path.Combine(directory.FullName, "installed.bin");
            string customized = Path.Combine(directory.FullName, "customized.bin");
            string removed = Path.Combine(directory.FullName, "removed.bin");
            await File.WriteAllBytesAsync(input, prepared);
            BiosImage installedImage = await TurboBoostUnlockImageUpdater.InstallFileAsync(input, installed, preparedImage.Sha256);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.IsInstalled(installedImage));
            Assert.IsFalse(TurboCheckDriverImageUpdater.CanRemove(installedImage));
            UndervoltProfile profile = UndervoltProfile.Create([new(0, -40, -30)]);
            BiosImage customizedImage = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                installed, customized, installedImage.Sha256, profile);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.IsInstalled(customizedImage));
            Assert.AreEqual(profile, TurboBoostUnlockImageUpdater.InstalledUndervolt(customizedImage));
            BiosImage restored = await TurboBoostUnlockImageUpdater.RemoveFileAsync(customized, removed, customizedImage.Sha256);
            Assert.AreEqual(preparedImage.Sha256, restored.Sha256);
            Assert.IsTrue(TurboCheckDriverImageUpdater.CanRemove(restored));

            byte[] customizedBytes = await File.ReadAllBytesAsync(customized);
            Assert.IsTrue(LzmaFirmwareVolume.TryOpen(customizedBytes, customizedImage, default, out var nested));
            Assert.IsTrue(UefiFfsVolumeScanner.TryReadFiles(nested.Expanded, nested.Volume, default,
                out var nestedLayout, out var nestedFiles));
            UefiFfsFileLocation unlock = nestedFiles.Single(file => file.Guid == TurboBoostUnlockImageUpdater.FileGuid);
            int pendingOffset = nestedFiles[^1].NextOffset;
            byte[] pendingInner = nested.Expanded.ToArray();
            Span<byte> pendingFile = pendingInner.AsSpan(pendingOffset, unlock.Size);
            Assert.AreEqual(-1, pendingFile.IndexOfAnyExcept(nestedLayout.EraseByte));
            Assert.AreEqual((byte)0, nestedLayout.EraseByte);
            pendingInner.AsSpan(unlock.Offset, unlock.Size).CopyTo(pendingFile);
            pendingFile[AmiSecureBootSpecification.FfsStateOffset] |= AmiSecureBootSpecification.FfsFileMarkedForUpdateState;
            byte[] pendingBytes = customizedBytes.ToArray();
            nested.Rewrite(customizedBytes, pendingBytes, pendingInner, default);
            BiosImage pendingImage = BiosImageLoader.Analyze(pendingBytes);
            Assert.AreEqual(1, TurboBoostUnlockImageUpdater.InstalledUnlockCopies(pendingImage));

            string pendingInput = Path.Combine(directory.FullName, "pending.bin");
            string blockedOutput = Path.Combine(directory.FullName, "blocked.bin");
            await File.WriteAllBytesAsync(pendingInput, pendingBytes);
            InvalidDataException blockedRemoval = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostUnlockImageUpdater.RemoveFileAsync(pendingInput, blockedOutput, pendingImage.Sha256));
            Assert.AreEqual(TurboCheckDriverReason.Incomplete, blockedRemoval.Message);
            InvalidDataException blockedUpdate = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostUnlockImageUpdater.InstallFileAsync(pendingInput, blockedOutput, pendingImage.Sha256,
                    UndervoltProfile.Create([new(0, -20, -10)])));
            Assert.AreEqual(TurboCheckDriverReason.Incomplete, blockedUpdate.Message);
            Assert.IsFalse(File.Exists(blockedOutput));
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        BinaryPrimitives.WriteUInt16LittleEndian(container.AsSpan(attributesOffset),
            UefiPiCode.GuidedProcessingRequired | UefiPiCode.GuidedAuthenticationStatusValid);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(container, AmiSecureBootSpecification.FfsFileHeaderBytes));
        container.CopyTo(source, containerOffset);
        BiosImage authenticated = BiosImageLoader.Analyze(source);
        Assert.AreEqual(TurboBoostCStateDefaults.Unsupported, authenticated.CStateDefaults);
        Assert.ThrowsExactly<InvalidDataException>(() => AmiCStateDefaultsEditor.Apply(source, authenticated, default));
    }

    [TestMethod]
    public async Task PreparationRejectsAStoredDefaultOutsideTheQuestionOptions()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        source[0x8002EE] = byte.MaxValue - 1;
        BiosImage bios = BiosImageLoader.Analyze(source);
        Assert.AreEqual(TurboBoostCStateDefaults.Unsupported, bios.CStateDefaults);
        TurboBoostSetupPlan plan = TurboBoostSetupImageUpdater.Plan(source, bios);
        Assert.IsFalse(plan.CanExecute);
        Assert.AreEqual(OperationError.TurboBoostCStateUnsupported, plan.Reason);
    }

    [TestMethod]
    public async Task PreparationUpdatesBothStandardDefaultsCopiesAndKeepsLiveVariables()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        const int primary = 0x800000;
        const int backup = 0x840000;
        const int volumeSize = backup - primary;
        const int packageDefault = 0x2EE;
        const int firstLiveRecord = 0x1AF2;
        source.AsSpan(primary, volumeSize).CopyTo(source.AsSpan(backup, volumeSize));
        source[backup + packageDefault] = 0;
        // Valid indexed NVAR with a different name after StdDefaults.
        byte[] live = [.. "NVAR"u8, 0x10, 0x00, 0xff, 0xff, 0xff, 0x82, 0x00, .. "Test\0"u8];
        live.CopyTo(source.AsSpan(backup + firstLiveRecord));
        BiosImage bios = BiosImageLoader.Analyze(source);
        Assert.AreEqual(TurboBoostCStateDefaults.NeedsUpdate, bios.CStateDefaults, $"actual={bios.CStateDefaults}");

        byte[] prepared = AmiCStateDefaultsEditor.Apply(source, bios, default);
        CollectionAssert.AreEqual(new byte[] { 1, 1, 0 },
            prepared.AsSpan(primary + packageDefault, 3).ToArray());
        CollectionAssert.AreEqual(new byte[] { 1, 1, 0 },
            prepared.AsSpan(backup + packageDefault, 3).ToArray());
        Assert.IsTrue(prepared.AsSpan(backup + firstLiveRecord, live.Length).SequenceEqual(live));
    }

    [TestMethod]
    public async Task InstallUpdateAndRemoveAreDeterministicAndPreserveUnrelatedAnalysis()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        int baselineModules = sourceImage.TurboBoostUnlock.Modules.Count;
        int baselineFindings = sourceImage.TurboBoostUnlock.Findings.Count;

        Assert.AreEqual(0, TurboCheckDriverImageUpdater.InstalledCopies(sourceImage));
        TurboCheckDriverPlan install = TurboCheckDriverImageUpdater.Plan(
            source, sourceImage, TurboCheckDriverRequest.EnsureCurrent);
        Assert.IsTrue(install.CanExecute);
        Assert.AreEqual(TurboCheckDriverMutation.Install, install.Mutation);

        byte[] installedBytes = TurboCheckDriverImageUpdater.Apply(source, install);
        BiosImage installed = BiosImageLoader.Analyze(installedBytes);
        BiosImageLoader.EnsureValidBiosImage(installed);
        Assert.AreEqual(1, TurboCheckDriverImageUpdater.InstalledCopies(installed));
        Assert.IsTrue(TurboCheckDriverImageUpdater.IsCurrentInstallation(installedBytes, installed));
        Assert.IsFalse(TurboBoostSetupImageUpdater.IsPrepared(installed));
        Assert.AreEqual(baselineModules, installed.TurboBoostUnlock.Modules.Count,
            "The current TurboBoost driver stage must not be classified as a completed Turbo unlock module.");
        Assert.AreEqual(baselineFindings, installed.TurboBoostUnlock.Findings.Count);
        Assert.IsFalse(installed.TurboBoostUnlock.Modules.Any(module =>
            module.FileGuid == TurboCheckDriverImageUpdater.FileGuid));
        AssertOnlyRangeChanged(source, installedBytes, install.FileOffset!.Value, install.DriverSize);

        TurboCheckDriverPlan current = TurboCheckDriverImageUpdater.Plan(
            installedBytes, installed, TurboCheckDriverRequest.EnsureCurrent);
        Assert.IsFalse(current.CanExecute);
        Assert.AreEqual(TurboCheckDriverMutation.None, current.Mutation);
        Assert.AreEqual(TurboCheckDriverReason.AlreadyCurrent, current.Reason);

        byte[] outdatedBytes = installedBytes.ToArray();
        outdatedBytes[checked((int)install.FileOffset.Value + install.DriverSize - 1)] ^= 0x01;
        BiosImage outdated = BiosImageLoader.Analyze(outdatedBytes);
        BiosImageLoader.EnsureValidBiosImage(outdated);
        Assert.IsFalse(TurboCheckDriverImageUpdater.IsCurrentInstallation(outdatedBytes, outdated));

        TurboCheckDriverPlan update = TurboCheckDriverImageUpdater.Plan(
            outdatedBytes, outdated, TurboCheckDriverRequest.EnsureCurrent);
        Assert.IsTrue(update.CanExecute);
        Assert.AreEqual(TurboCheckDriverMutation.Update, update.Mutation);
        byte[] updatedBytes = TurboCheckDriverImageUpdater.Apply(outdatedBytes, update);
        BiosImage updated = BiosImageLoader.Analyze(updatedBytes);
        BiosImageLoader.EnsureValidBiosImage(updated);
        Assert.IsTrue(TurboCheckDriverImageUpdater.IsCurrentInstallation(updatedBytes, updated));
        CollectionAssert.AreEqual(installedBytes, updatedBytes,
            "Updating a byte-different owned FFS must restore the current embedded driver exactly.");

        TurboCheckDriverPlan remove = TurboCheckDriverImageUpdater.Plan(
            updatedBytes, updated, TurboCheckDriverRequest.Remove);
        Assert.IsTrue(remove.CanExecute);
        Assert.AreEqual(TurboCheckDriverMutation.Remove, remove.Mutation);
        byte[] removedBytes = TurboCheckDriverImageUpdater.Apply(updatedBytes, remove);
        BiosImage removed = BiosImageLoader.Analyze(removedBytes);
        BiosImageLoader.EnsureValidBiosImage(removed);
        Assert.AreEqual(0, TurboCheckDriverImageUpdater.InstalledCopies(removed));

        TurboCheckDriverPlan reinstall = TurboCheckDriverImageUpdater.Plan(
            removedBytes, removed, TurboCheckDriverRequest.EnsureCurrent);
        byte[] reinstalledBytes = TurboCheckDriverImageUpdater.Apply(removedBytes, reinstall);
        BiosImage reinstalled = BiosImageLoader.Analyze(reinstalledBytes);
        BiosImageLoader.EnsureValidBiosImage(reinstalled);
        // Removal is a PI state transition, so the space is not reclaimed and a reinstall cannot
        // be byte-identical. The driver must be current again and no other driver may change.
        Assert.AreEqual(1, TurboCheckDriverImageUpdater.InstalledCopies(reinstalled));
        Assert.IsTrue(TurboCheckDriverImageUpdater.IsCurrentInstallation(reinstalledBytes, reinstalled));
        CollectionAssert.AreEqual(
            installed.UefiDrivers.Drivers.Where(d => d.FileGuid != TurboCheckDriverImageUpdater.FileGuid)
                .Select(d => d.Sha256).Order(StringComparer.Ordinal).ToArray(),
            reinstalled.UefiDrivers.Drivers.Where(d => d.FileGuid != TurboCheckDriverImageUpdater.FileGuid)
                .Select(d => d.Sha256).Order(StringComparer.Ordinal).ToArray());

        TurboCheckDriverPlan absentRemove = TurboCheckDriverImageUpdater.Plan(
            source, sourceImage, TurboCheckDriverRequest.Remove);
        Assert.IsFalse(absentRemove.CanExecute);
        Assert.AreEqual(TurboCheckDriverReason.NotInstalled, absentRemove.Reason);
    }

    private static void AssertOnlyRangeChanged(byte[] before, byte[] after, long offset, int length)
    {
        Assert.AreEqual(before.Length, after.Length);
        int start = checked((int)offset);
        int end = checked(start + length);
        bool changed = false;
        for (int index = 0; index < before.Length; index++)
        {
            if (before[index] == after[index]) continue;
            changed = true;
            Assert.IsTrue(index >= start && index < end,
                $"Unexpected firmware change at 0x{index:X}; expected only [0x{start:X}, 0x{end:X}).");
        }
        Assert.IsTrue(changed);
    }
}
