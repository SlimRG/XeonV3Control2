using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TurboS3ResumeImageUpdaterTests
{
    [TestMethod]
    public async Task DiagnosesWhyTheS3ModuleIsUnavailable()
    {
        byte[] data = await File.ReadAllBytesAsync(
            RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin"));
        BiosImage image = BiosImageLoader.Analyze(data);
        // Stock image: no Unlock profile, so the profile check comes first.
        Assert.AreEqual(TurboS3ResumeBlock.MissingProfile, TurboS3ResumeImageUpdater.Diagnose(data, image));
        Assert.AreEqual(TurboS3ResumeBlock.SizeMismatch,
            TurboS3ResumeImageUpdater.Diagnose(data.AsSpan(0, 8 * 1024 * 1024).ToArray(), image));
    }

    [TestMethod]
    public async Task PreviousDxeAndS3PeimUpgradeTogetherOnlyWithinErasedPad()
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin"));
        byte[] image = TurboBoostSetupImageUpdater.Apply(source,
            TurboBoostSetupImageUpdater.Plan(source, BiosImageLoader.Analyze(source)));
        var profile = UndervoltProfile.Create([new UndervoltPackage(0, -40, -30, -15)]);
        byte[] dxe = UndervoltFfsProfile.Customize(
            File.ReadAllBytes(RepositoryTestFiles.Find("tests", "TurboUnlock", "PreviousPower", "Unlock.ffs")),
            profile, default);
        var driver = new EmbeddedTurboDriver(TurboBoostUnlockImageUpdater.FileGuid, dxe, TurboCheckDriverImageUpdater.FileGuid);
        var plan = driver.Plan(image, BiosImageLoader.Analyze(image), TurboCheckDriverRequest.EnsureCurrent, default);
        dxe.CopyTo(image, checked((int)plan.FileOffset!.Value));
        byte[] pei = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "TurboUnlock", "PreviousPower", "S3Pei.ffs"));
        profile.ToBytes().CopyTo(pei, pei.AsSpan().IndexOf("SLIMRG_S3_UV01\0\0"u8) + 16);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(pei, 24));
        const int start = 0xEB3990, offset = 0xEF0000 - 112, end = 0xFFDEB8;
        TurboS3ResumeImageUpdater.PadHeader(offset - start).CopyTo(image, start);
        pei.CopyTo(image, offset);
        TurboS3ResumeImageUpdater.PadHeader(end - offset - pei.Length).CopyTo(image, offset + pei.Length);
        int firstPadByte = offset + pei.Length + 24;
        image[firstPadByte] = 0;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            // A historical PEIM is recognized for removal even when the growth
            // area is not erased; upgrading into it must fail before publication.
            var constrained = BiosImageLoader.Analyze(image);
            Assert.AreEqual(TurboS3ResumeState.Installed, constrained.TurboS3Resume);
            string constrainedPath = Path.Combine(directory.FullName, "constrained.bin");
            await File.WriteAllBytesAsync(constrainedPath, image);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostUnlockImageUpdater.InstallFileAsync(constrainedPath,
                    Path.Combine(directory.FullName, "must-not-exist.bin"), constrained.Sha256));
            var removed = await TurboS3ResumeImageUpdater.SetEnabledFileAsync(constrainedPath,
                Path.Combine(directory.FullName, "removed.bin"), constrained.Sha256, false);
            Assert.IsTrue(removed.TurboS3Resume is TurboS3ResumeState.Available or TurboS3ResumeState.Unsupported);

            image[firstPadByte] = 0xff;
            var previous = BiosImageLoader.Analyze(image);
            Assert.AreEqual(TurboS3ResumeState.Installed, previous.TurboS3Resume);
            string input = Path.Combine(directory.FullName, "before.bin");
            await File.WriteAllBytesAsync(input, image);
            var updated = await TurboBoostUnlockImageUpdater.InstallFileAsync(input,
                Path.Combine(directory.FullName, "after.bin"), previous.Sha256);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.IsInstalled(updated));
            Assert.AreEqual(profile, TurboBoostUnlockImageUpdater.InstalledUndervolt(updated));
            Assert.AreEqual(TurboS3ResumeState.Installed, updated.TurboS3Resume);

            var changed = UndervoltProfile.Create([new UndervoltPackage(0, 0, 0, -20)]);
            var withBugFivr = await TurboBoostUnlockImageUpdater.InstallFileAsync(updated.FilePath,
                Path.Combine(directory.FullName, "sa-only.bin"), updated.Sha256, changed,
                powerCut: true, vccin: UndervoltVccin.ManualSetpoint);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.InstalledBugFivrConfigured(withBugFivr));
            Assert.AreEqual(changed, TurboBoostUnlockImageUpdater.InstalledUndervolt(withBugFivr));
            Assert.AreEqual(TurboS3ResumeState.Installed, withBugFivr.TurboS3Resume);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void PreviousPowerTemplatesRequireExactCodeAndMatchingOffsets()
    {
        byte[] driver = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "TurboUnlock", "PreviousPower", "Unlock.ffs"));
        Assert.IsTrue(UndervoltFfsProfile.TryRecognizePreviousFingerprint(driver, default, out var stock));
        Assert.AreEqual(UndervoltProfile.Disabled, stock);
        driver[24] ^= 1;
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(driver, 24));
        Assert.IsFalse(UndervoltFfsProfile.TryRecognizePreviousFingerprint(driver, default, out _));

        var profile = UndervoltProfile.Create([new UndervoltPackage(0, -40, -30, -15)]);
        byte[] pei = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "TurboUnlock", "PreviousPower", "S3Pei.ffs"));
        int marker = pei.AsSpan().IndexOf("SLIMRG_S3_UV01\0\0"u8);
        Assert.IsTrue(marker > 0);
        profile.ToBytes().CopyTo(pei, marker + 16);
        Assert.IsFalse(TurboS3ResumeImageUpdater.MatchesPreviousPeim(pei, profile));
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(pei, 24));
        Assert.IsTrue(TurboS3ResumeImageUpdater.MatchesPreviousPeim(pei, profile));
        Assert.IsFalse(TurboS3ResumeImageUpdater.MatchesPreviousPeim(pei,
            UndervoltProfile.Create([new UndervoltPackage(0, -40, -30)])));
        pei[180] ^= 1;
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(pei, 24));
        Assert.IsFalse(TurboS3ResumeImageUpdater.MatchesPreviousPeim(pei, profile));
    }

    [TestMethod]
    public void ApplyFailureAfterWritesLeavesCallerBufferUnchanged()
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        byte[] original = (byte[])source.Clone();
        // The stock image cannot re-identify as this layout, so validation fails after the writes.
        var layout = new TurboS3ResumeImageUpdater.Layout(0xEB1140, new string('0', 64), 0xDA0000, 0xFFDEB8);
        UndervoltProfile profile = UndervoltProfile.Create([new UndervoltPackage(0, -40, -30)]);

        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() =>
            TurboS3ResumeImageUpdater.Apply(source, layout, profile));

        Assert.AreEqual(OperationError.S3LayoutUnstable, error.Message);
        CollectionAssert.AreEqual(original, source);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(16)]
    [DataRow(23)]
    [DataRow(0xFFFFFF)]
    [DataRow(0x1000000)]
    [DataRow(0x1000008)]
    public void PadHeaderRejectsLengthOutsideTheAlignedU24Range(int length)
    {
        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() =>
            TurboS3ResumeImageUpdater.PadHeader(length));

        Assert.AreEqual(TurboCheckDriverReason.OutputInvalid, error.Message);
    }

    [TestMethod]
    public void PadHeaderSerializesSizeAsLittleEndianU24BeforeTheStateByte()
    {
        byte[] header = TurboS3ResumeImageUpdater.PadHeader(0x14CD78);

        Assert.AreEqual(AmiSecureBootSpecification.FfsFileHeaderBytes, header.Length);
        Assert.AreEqual(UefiPiCode.FfsPad, header[AmiSecureBootSpecification.FfsTypeOffset]);
        Assert.AreEqual(0x78, header[AmiSecureBootSpecification.FfsSizeOffset]);
        Assert.AreEqual(0xCD, header[AmiSecureBootSpecification.FfsSizeOffset + 1]);
        Assert.AreEqual(0x14, header[AmiSecureBootSpecification.FfsSizeOffset + 2]);
        Assert.AreEqual(0xF8, header[AmiSecureBootSpecification.FfsStateOffset]);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(header, AmiSecureBootSpecification.FfsFileHeaderBytes));
    }

    [TestMethod]
    [DataRow("XeonV3TurboS3Pei.6480.ffs", false)]
    [DataRow("XeonV3TurboS3PeiReloc.6504.ffs", true)]
    public void RecognizesPreviousHeadS3PeimTemplatesAfterRebuild(string file, bool relocated)
    {
        byte[] template = File.ReadAllBytes(RepositoryTestFiles.Find(
            "tests", "TurboUnlock", "PreviousS3", file));
        var profile = UndervoltProfile.Create([new UndervoltPackage(0, -40, -30, -15)]);
        byte[] customized = template.ToArray();
        int marker = customized.AsSpan().IndexOf("SLIMRG_S3_UV01\0\0"u8);
        Assert.IsTrue(marker > 0);
        profile.ToBytes().CopyTo(customized, marker + 16);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(customized, 24));
        Assert.AreEqual(relocated,
            TurboS3ResumeImageUpdater.MatchesPreviousRelocatedPeim(customized, profile));
        Assert.AreEqual(!relocated,
            TurboS3ResumeImageUpdater.MatchesPreviousPeim(customized, profile));
        Assert.IsFalse(TurboS3ResumeImageUpdater.MatchesPreviousPeim(customized,
            UndervoltProfile.Create([new UndervoltPackage(0, -30, -20)])));
        Assert.IsFalse(TurboS3ResumeImageUpdater.MatchesPreviousRelocatedPeim(customized,
            UndervoltProfile.Create([new UndervoltPackage(0, -30, -20)])));
    }

    [TestMethod]
    [DataRow("XeonV3TurboS3Pei.ffs", false)]
    [DataRow("XeonV3TurboS3PeiReloc.ffs", true)]
    public void RecognizesPrevious053S3PeimTemplatesAfterRebuild(string file, bool relocated)
    {
        byte[] template = File.ReadAllBytes(RepositoryTestFiles.Find(
            "tests", "TurboUnlock", "PreviousUnlock053", file));
        var profile = UndervoltProfile.Create([new UndervoltPackage(0, -40, -30, 15)]);
        byte[] customized = template.ToArray();
        int marker = customized.AsSpan().IndexOf("SLIMRG_S3_UV01\0\0"u8);
        Assert.IsTrue(marker > 0);
        profile.ToBytes().CopyTo(customized, marker + 16);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(customized, 24));
        Assert.AreEqual(relocated,
            TurboS3ResumeImageUpdater.MatchesPreviousRelocatedPeim(customized, profile));
        Assert.AreEqual(!relocated,
            TurboS3ResumeImageUpdater.MatchesPreviousPeim(customized, profile));
    }

    [TestMethod]
    public void RecognizesPreviousHeadUnlockDxeFingerprint()
    {
        byte[] unlock = File.ReadAllBytes(RepositoryTestFiles.Find(
            "tests", "TurboUnlock", "PreviousS3", "XeonV3TurboUnlock.33622.ffs"));
        Assert.IsTrue(UndervoltFfsProfile.TryRecognizePreviousFingerprint(unlock, default, out UndervoltProfile profile));
        Assert.AreEqual(UndervoltProfile.Disabled, profile);
        Assert.IsNotNull(TurboBoostUnlockImageUpdater.RecognizeProfile(unlock, default));
    }

    [TestMethod]
    [DataRow("PreviousS3", "XeonV3TurboUnlock.33622.ffs", "XeonV3TurboS3Pei.6480.ffs", false, false)]
    [DataRow("PreviousS3", "XeonV3TurboUnlock.33622.ffs", "XeonV3TurboS3PeiReloc.6504.ffs", true, false)]
    [DataRow("PowerLimits052", "XeonV3TurboUnlock.ffs", "XeonV3TurboS3Pei.ffs", false, true)]
    [DataRow("PowerLimits052", "XeonV3TurboUnlock.ffs", "XeonV3TurboS3PeiReloc.ffs", true, true)]
    [DataRow("PreviousUnlock053", "XeonV3TurboUnlock.ffs", "XeonV3TurboS3Pei.ffs", false, true)]
    [DataRow("PreviousUnlock053", "XeonV3TurboUnlock.ffs", "XeonV3TurboS3PeiReloc.ffs", true, true)]
    public async Task PreviousHeadDxeAndS3PeimUpgradeTogether(
        string fixture, string dxeFile, string peiFile, bool relocated, bool editPower)
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find(
            "tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin"));
        byte[] image = TurboBoostSetupImageUpdater.Apply(source,
            TurboBoostSetupImageUpdater.Plan(source, BiosImageLoader.Analyze(source)));
        var profile = UndervoltProfile.Create([new UndervoltPackage(0, -40, -30, -15)]);
        byte[] dxe = UndervoltFfsProfile.Customize(File.ReadAllBytes(RepositoryTestFiles.Find(
            "tests", "TurboUnlock", fixture, dxeFile)), profile, default);
        var driver = new EmbeddedTurboDriver(
            TurboBoostUnlockImageUpdater.FileGuid, dxe, TurboCheckDriverImageUpdater.FileGuid);
        var plan = driver.Plan(image, BiosImageLoader.Analyze(image), TurboCheckDriverRequest.EnsureCurrent, default);
        dxe.CopyTo(image, checked((int)plan.FileOffset!.Value));
        byte[] pei = File.ReadAllBytes(RepositoryTestFiles.Find(
            "tests", "TurboUnlock", fixture, peiFile));
        int marker = pei.AsSpan().IndexOf("SLIMRG_S3_UV01\0\0"u8);
        Assert.IsTrue(marker > 0);
        profile.ToBytes().CopyTo(pei, marker + 16);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(pei, 24));
        const int start = 0xEB3990, end = 0xFFDEB8;
        int offset = relocated ? (end - pei.Length - 24) & ~7 : 0xEF0000 - 112;
        TurboS3ResumeImageUpdater.PadHeader(offset - start).CopyTo(image, start);
        pei.CopyTo(image, offset);
        TurboS3ResumeImageUpdater.PadHeader(end - offset - pei.Length).CopyTo(image, offset + pei.Length);
        var previous = BiosImageLoader.Analyze(image);
        Assert.AreEqual(TurboS3ResumeState.Installed, previous.TurboS3Resume);

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string input = Path.Combine(directory.FullName, "before.bin");
            await File.WriteAllBytesAsync(input, image);
            string output = Path.Combine(directory.FullName, "after.bin");
            var updated = editPower
                ? await TurboBoostSetupImageUpdater.ApplyPowerLimitsFileAsync(input, output, previous.Sha256, new(160, 195))
                : await TurboBoostUnlockImageUpdater.InstallFileAsync(input, output, previous.Sha256);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.IsInstalled(updated));
            Assert.AreEqual(profile, TurboBoostUnlockImageUpdater.InstalledUndervolt(updated));
            Assert.AreEqual(TurboS3ResumeState.Installed, updated.TurboS3Resume);
            if (editPower)
            {
                await AssertPowerLimitsInBothModulesAsync(updated, new(160, 195));
                var second = await TurboBoostSetupImageUpdater.ApplyPowerLimitsFileAsync(updated.FilePath,
                    Path.Combine(directory.FullName, "second.bin"), updated.Sha256, new(0, 210));
                Assert.AreEqual(profile, TurboBoostUnlockImageUpdater.InstalledUndervolt(second));
                Assert.AreEqual(TurboS3ResumeState.Installed, second.TurboS3Resume);
                await AssertPowerLimitsInBothModulesAsync(second, new(160, 210));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task AssertPowerLimitsInBothModulesAsync(BiosImage image, TurboPowerLimits expected)
    {
        Assert.AreEqual(expected, image.SetupPowerLimits);
        Assert.AreEqual(expected, TurboBoostUnlockImageUpdater.InstalledPowerLimits(image));
        byte[] bytes = await BiosImageLoader.ReadVerifiedBytesAsync(image);
        Assert.IsTrue(TurboPowerLimitsProfile.TryRead(bytes, out _, out TurboPowerLimits pei));
        Assert.AreEqual(expected, pei);
    }

    [TestMethod]
    public async Task RelocatedTemplateInstallsIntoErasedPadAndRestoresCleanly()
    {
        byte[] source = await File.ReadAllBytesAsync(
            RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin"));
        byte[] prepared = TurboBoostSetupImageUpdater.Apply(source,
            TurboBoostSetupImageUpdater.Plan(source, BiosImageLoader.Analyze(source)));
        var profile = UndervoltProfile.Create([new UndervoltPackage(0, -40, -30, -15)]);
        string preparedHash = BiosImageLoader.Analyze(prepared).Sha256;
        DirectoryInfo directory = Directory.CreateTempSubdirectory("s3-reloc-test-");
        try
        {
            string input = Path.Combine(directory.FullName, "prepared.bin");
            await File.WriteAllBytesAsync(input, prepared);
            string unlockedPath = Path.Combine(directory.FullName, "unlocked.bin");
            BiosImage unlocked = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                input, unlockedPath, preparedHash, profile);
            Assert.AreEqual(TurboS3ResumeState.Available, unlocked.TurboS3Resume);

            string installedPath = Path.Combine(directory.FullName, "installed.bin");
            BiosImage installed = await TurboS3ResumeImageUpdater.SetEnabledFileAsync(
                unlockedPath, installedPath, unlocked.Sha256, true, default, preferRelocated: true);
            Assert.AreEqual(TurboS3ResumeState.Installed, installed.TurboS3Resume);
            Assert.AreEqual(TurboS3ResumeBlock.Installed, TurboS3ResumeImageUpdater.Diagnose(
                await File.ReadAllBytesAsync(installedPath), installed, preferRelocated: true));

            string removedPath = Path.Combine(directory.FullName, "removed.bin");
            BiosImage removed = await TurboS3ResumeImageUpdater.SetEnabledFileAsync(
                installedPath, removedPath, installed.Sha256, false, default, preferRelocated: true);
            Assert.AreEqual(TurboS3ResumeState.Available, removed.TurboS3Resume);
            Assert.AreEqual(unlocked.Sha256, removed.Sha256);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void PadHeaderAcceptsLargestAlignedU24Length()
    {
        byte[] header = TurboS3ResumeImageUpdater.PadHeader(0xFFFFF8);

        Assert.AreEqual(0xF8, header[AmiSecureBootSpecification.FfsSizeOffset]);
        Assert.AreEqual(0xFF, header[AmiSecureBootSpecification.FfsSizeOffset + 1]);
        Assert.AreEqual(0xFF, header[AmiSecureBootSpecification.FfsSizeOffset + 2]);
        Assert.AreEqual(0xF8, header[AmiSecureBootSpecification.FfsStateOffset]);
    }
}
