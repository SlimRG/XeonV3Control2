using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class ResidentConfigTests
{
    [TestMethod]
    public void ConfigRecordRoundTripsAndRejectsTampering()
    {
        byte[] bytes = ResidentConfigCodec.Build(ResidentConfigPayload.Default);
        Assert.AreEqual(ResidentConfigConstants.ConfigHeaderBytes + ResidentConfigConstants.ConfigPayloadBytes, bytes.Length);
        Assert.IsTrue(ResidentConfigCodec.TryParse(bytes, out ResidentConfigPayload parsed));
        Assert.AreEqual(ResidentConfigPayload.Default, parsed);

        byte[] tampered = bytes.ToArray();
        tampered[^1] ^= 0x01;
        Assert.IsFalse(ResidentConfigCodec.TryParse(tampered, out _));

        Assert.ThrowsExactly<InvalidDataException>(() =>
            ResidentConfigCodec.Build(new ResidentConfigPayload(2, 1)));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ResidentConfigCodec.Build(new ResidentConfigPayload(1, 2)));
    }

    [TestMethod]
    public void ArmAndStatusPayloadsUseFixedLayout()
    {
        byte[] identity = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        byte[] digest = SHA256.HashData([1, 2, 3]);
        byte[] arm = ResidentConfigCodec.BuildArmPayload(identity, digest);
        Assert.AreEqual(ResidentConfigConstants.ArmPayloadSize, arm.Length);
        Assert.IsTrue(ResidentConfigCodec.TryParseArmPayload(arm, out byte[] readIdentity, out byte[] readDigest));
        CollectionAssert.AreEqual(identity, readIdentity);
        CollectionAssert.AreEqual(digest, readDigest);
        arm[0] ^= 1;
        Assert.IsFalse(ResidentConfigCodec.TryParseArmPayload(arm, out _, out _));

        byte[] status = ResidentConfigCodec.BuildStatus(ResidentConfigStatus.Applied, digest, 1);
        Assert.IsTrue(ResidentConfigCodec.TryParseStatus(status, out ResidentConfigStatusReport report));
        Assert.AreEqual(ResidentConfigStatus.Applied, report.Code);
        Assert.AreEqual(1u, report.FailCount);
        CollectionAssert.AreEqual(digest, report.Digest);
    }

    [TestMethod]
    public void FreeExtentsUseOnlyUnallocatedSpaceAndKeepSystemFlag()
    {
        var disk = new StorageDiskInfo(1, "Test disk", 512L * 1024 * 1024, "GPT", false, false, 512,
        [
            new StoragePartitionInfo(1024 * 1024, 100L * 1024 * 1024, "C")
        ]);
        IReadOnlyList<StorageFreeExtent> extents = ResidentSystemService.ComputeFreeExtents([disk]);
        Assert.AreEqual(1, extents.Count);
        Assert.IsTrue(extents[0].OffsetBytes > 100L * 1024 * 1024);
        Assert.IsTrue(extents[0].SizeBytes >= ResidentSystemService.MinimumConfigPartitionBytes);
        Assert.IsFalse(extents[0].IsSystemDisk);

        var systemDisk = disk with { IsSystem = true };
        Assert.IsTrue(ResidentSystemService.ComputeFreeExtents([systemDisk]).All(extent => extent.IsSystemDisk));
    }

    [TestMethod]
    public async Task NvUnlockDriverInstallsAndRemovesFromReferenceImage()
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        BiosImage original = BiosImageLoader.Analyze(source);
        Assert.IsFalse(NvUnlockImageUpdater.Inspect(original).Installed);

        byte[] installed = NvUnlockImageUpdater.Install(source);
        BiosImage afterInstall = BiosImageLoader.Analyze(installed);
        NvUnlockReport report = NvUnlockImageUpdater.Inspect(afterInstall);
        Assert.IsTrue(report.Installed);
        Assert.IsTrue(report.IsCurrent);
        Assert.IsTrue(report.CanRemove);
        Assert.ThrowsExactly<InvalidDataException>(() => NvUnlockImageUpdater.Install(installed));

        DirectoryInfo directory = Directory.CreateTempSubdirectory("nvunlock-test-");
        try
        {
            string input = Path.Combine(directory.FullName, "source.bin");
            string output = Path.Combine(directory.FullName, "removed.bin");
            await File.WriteAllBytesAsync(input, installed);
            BiosImage removed = await NvUnlockImageUpdater.RemoveFileAsync(input, output, afterInstall.Sha256);
            _ = removed;
            Assert.IsFalse(NvUnlockImageUpdater.Inspect(BiosImageLoader.Analyze(await File.ReadAllBytesAsync(output))).Installed);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void ReBarSystemConfiguratorRequiresDumpAndWritesUefiVariable()
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        byte[] withReBar = ReBarImageUpdater.Apply(source, ReBarModule.ReBarUefi);
        BiosImage image = BiosImageLoader.Analyze(withReBar);

        ReBarSystemReport fileReport = ReBarSystemConfigurator.Inspect(image, liveDump: false,
            (_, _) => throw new AssertFailedException("A file image must not query the host firmware."));
        Assert.IsFalse(fileReport.CanConfigure);
        Assert.IsFalse(fileReport.State.Present);
        Assert.AreEqual("ReBarSystemNeedsDump", fileReport.Reason);

        ReBarSystemReport report = ReBarSystemConfigurator.Inspect(image, liveDump: true, (name, _) =>
            name == ReBarSystemConfigurator.ReBarStateVariable ? [10] : null);
        Assert.IsTrue(report.CanConfigure);
        Assert.AreEqual(ReBarModule.ReBarUefi, report.Module);
        Assert.IsTrue(report.State.Enabled);
        Assert.AreEqual(10, report.State.ReBarState);

        ReBarVariableWrite write = ReBarSystemConfigurator.BuildWrite(ReBarModule.ReBarUefi, 32);
        Assert.AreEqual(ReBarSystemConfigurator.ReBarStateVariable, write.Name);
        CollectionAssert.AreEqual(new byte[] { 32 }, write.Data);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ReBarSystemConfigurator.BuildWrite(ReBarModule.ReBarUefi, 7));
    }

    [TestMethod]
    public void Nvux2FingerprintMatchesPolicyShapeAndChangesWithControls()
    {
        Assert.AreEqual(32, NvUnlockNvux2.ConfigPaths.Count);
        Assert.AreEqual(@"\dxe-manifest.txt", NvUnlockNvux2.ConfigPaths[^1]);
        var snapshot = Enumerable.Repeat<byte[]?>(null, NvUnlockNvux2.ConfigPaths.Count).ToList();
        byte[] baseline = NvUnlockNvux2.ComputeFingerprint(snapshot);
        Assert.AreEqual(32, baseline.Length);
        snapshot[0] = [];
        byte[] emptyPresent = NvUnlockNvux2.ComputeFingerprint(snapshot);
        Assert.IsFalse(baseline.AsSpan().SequenceEqual(emptyPresent));
        snapshot[0] = "5"u8.ToArray();
        Assert.IsFalse(emptyPresent.AsSpan().SequenceEqual(NvUnlockNvux2.ComputeFingerprint(snapshot)));

        byte[] arm = NvUnlockNvux2.BuildArmPayload(Enumerable.Range(0, 16).Select(i => (byte)i).ToArray(),
            baseline);
        Assert.AreEqual(53, arm.Length);
        Assert.AreEqual("NVUX2", System.Text.Encoding.ASCII.GetString(arm, 0, 5));
        Assert.IsTrue(NvUnlockNvux2.TryParseArmPayload(arm, out byte[] identity, out byte[] fingerprint));
        CollectionAssert.AreEqual(baseline, fingerprint);
        Assert.AreEqual(15, identity[15]);
    }

    [TestMethod]
    public void Nvux2AssetsManifestAndSnapshotAreBuiltFromVolumeFiles()
    {
        DirectoryInfo volume = Directory.CreateTempSubdirectory("nvux2-volume-");
        DirectoryInfo assets = Directory.CreateTempSubdirectory("nvux2-assets-");
        try
        {
            File.WriteAllBytes(Path.Combine(assets.FullName, "booter_load_ad102.bin"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(assets.FullName, "gsp_boot_ad102.bin"), [4, 5, 6]);
            IReadOnlyList<string> names = NvUnlockNvux2.InstallAssets(volume.FullName, assets.FullName);
            CollectionAssert.AreEquivalent(new[] { "booter_load_ad102.bin", "gsp_boot_ad102.bin" }, names.ToArray());
            string manifest = NvUnlockNvux2.BuildManifest(names, volume.FullName);
            File.WriteAllText(Path.Combine(volume.FullName, NvUnlockNvux2.ManifestFile), manifest);
            File.WriteAllText(Path.Combine(volume.FullName, NvUnlockNvux2.ArmMarker), "5");
            File.WriteAllBytes(Path.Combine(volume.FullName, NvUnlockNvux2.NoConfirmMarker), []);
            Assert.IsTrue(manifest.Contains("\\booter_load_ad102.bin", StringComparison.Ordinal));
            List<byte[]?> snapshot = NvUnlockNvux2.ReadSnapshot(volume.FullName);
            Assert.IsNotNull(snapshot[0]);
            Assert.IsNotNull(snapshot[1]);
            Assert.IsNotNull(snapshot[^1]);
            Assert.AreEqual(32, snapshot.Count);
            Assert.AreEqual(32, NvUnlockNvux2.ComputeFingerprint(snapshot).Length);
        }
        finally
        {
            volume.Delete(recursive: true);
            assets.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void Nvux2FailedFinalWriteDisarmsTheUnverifiedAuthorization()
    {
        var volume = new NvUnlockProvisionedVolume("volume",
            new ConfigVolumeIdentity("GPT", new byte[16], null, 0, 0), new byte[32], new byte[53], []);
        var events = new List<string>();
        IOException error = Assert.Throws<IOException>(() => NvUnlockNvux2.Authorize(volume, variable =>
        {
            events.Add(variable.Name);
            return variable.Name == NvUnlockNvux2.ArmVariable ? "readback" : null;
        }, (name, _) =>
        {
            events.Add("delete " + name);
            return "access denied";
        }, default));
        CollectionAssert.AreEqual(new[] { NvUnlockNvux2.FailVariable, NvUnlockNvux2.ArmVariable,
            "delete " + NvUnlockNvux2.ArmVariable }, events);
        Assert.AreEqual("readback", error.Data[NvUnlockNvux2.ArmVariable]);
        Assert.AreEqual("access denied", error.Data["NvUnlock disarm"]);
    }

    [TestMethod]
    public void Nvux2CancellationAfterCounterWriteDoesNotArmTheDriver()
    {
        var volume = new NvUnlockProvisionedVolume("volume",
            new ConfigVolumeIdentity("GPT", new byte[16], null, 0, 0), new byte[32], new byte[53], []);
        using var cancellation = new CancellationTokenSource();
        var events = new List<string>();
        Assert.Throws<OperationCanceledException>(() => NvUnlockNvux2.Authorize(volume, variable =>
        {
            events.Add(variable.Name);
            cancellation.Cancel();
            return null;
        }, (_, _) => throw new AssertFailedException("No arm write to undo."), cancellation.Token));
        CollectionAssert.AreEqual(new[] { NvUnlockNvux2.FailVariable }, events);
    }

    [TestMethod]
    public void ReBarNvStrapsEnablesAndDisablesInSystem()
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        byte[] withNvStraps = ReBarImageUpdater.Apply(source, ReBarModule.NvStrapsReBar);
        BiosImage image = BiosImageLoader.Analyze(withNvStraps);
        ReBarSystemReport fileReport = ReBarSystemConfigurator.Inspect(image, liveDump: false,
            (_, _) => throw new AssertFailedException("A file image must not query the host firmware."));
        Assert.IsFalse(fileReport.CanConfigure);
        Assert.IsFalse(fileReport.State.Present);

        byte[] variable = new byte[11];
        variable[0] = 32;
        variable[1] = 1;
        ReBarSystemReport report = ReBarSystemConfigurator.Inspect(image, liveDump: true, (name, _) =>
            name == ReBarSystemConfigurator.NvStrapsVariable ? variable : null);
        Assert.IsTrue(report.State.Enabled);
        Assert.IsTrue(report.CanConfigure);
        Assert.IsNull(report.Reason);

        ReBarVariableWrite enable = ReBarSystemConfigurator.BuildWrite(ReBarModule.NvStrapsReBar, 1);
        Assert.AreEqual(ReBarSystemConfigurator.NvStrapsVariable, enable.Name);
        Assert.AreEqual(14, enable.Data.Length);
        Assert.AreEqual((byte)64, enable.Data[0]);
        Assert.AreEqual((byte)2, enable.Data[1]);
        Assert.IsTrue(enable.Data.Skip(2).All(value => value == 0));

        ReBarVariableWrite disable = ReBarSystemConfigurator.BuildWrite(ReBarModule.NvStrapsReBar, 0);
        Assert.AreEqual(14, disable.Data.Length);
        Assert.IsTrue(disable.Data.All(value => value == 0));
    }
}
