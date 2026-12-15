using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class SmartFanTests
{
    [TestMethod]
    [DataRow("8DPV11.bin", SmartFanStatus.Available)]
    [DataRow("ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin", SmartFanStatus.Available)]
    [DataRow("TurboUnlock/ForeignCleanup/jg_x99m_gaming_d4_stock.bin", SmartFanStatus.Available)]
    [DataRow("ReferenceBios/X10X9916DV10_DONOR.bin", SmartFanStatus.Unsupported)]
    public async Task DetectsMonitorIndependentlyOfBoardName(string file, SmartFanStatus expected)
    {
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(RepositoryTestFiles.Find("tests", file));
        Assert.AreEqual(expected, image.Personalization.SmartFan);
    }

    [TestMethod]
    public async Task OnlyOneNewDriverIsWrittenAndRemovalRestoresOriginalBytes()
    {
        string source = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(source);
        string installedPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.bin");
        string restoredPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.bin");
        try
        {
            BiosImage installed = await SmartFanImageUpdater.SetInstalledAsync(source, installedPath, image.Sha256, true);
            Assert.AreEqual(SmartFanStatus.Installed, installed.Personalization.SmartFan);
            UefiDriverInfo driver = installed.UefiDrivers.Drivers.Single(d => d.FileGuid == SmartFanImageUpdater.FileGuid);
            Assert.AreEqual(UefiMachine.X64, driver.Executables.Single().Machine);
            Assert.AreEqual(1, driver.DependencySectionCount);
            byte[] before = await File.ReadAllBytesAsync(source);
            byte[] after = await File.ReadAllBytesAsync(installedPath);
            int start = checked((int)driver.FileOffset);
            int end = start + driver.FileSize;
            Assert.IsTrue(before.AsSpan(0, start).SequenceEqual(after.AsSpan(0, start)));
            Assert.IsTrue(before.AsSpan(end).SequenceEqual(after.AsSpan(end)));

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                SmartFanImageUpdater.SetInstalledAsync(installedPath, restoredPath, installed.Sha256, true));
            Assert.IsFalse(File.Exists(restoredPath));
            BiosImage restored = await SmartFanImageUpdater.SetInstalledAsync(installedPath, restoredPath, installed.Sha256, false);
            Assert.AreEqual(SmartFanStatus.Available, restored.Personalization.SmartFan);
            Assert.AreEqual(image.Sha256, restored.Sha256);

            after[end - 1] ^= 1;
            await File.WriteAllBytesAsync(installedPath, after);
            BiosImage modified = BiosImageLoader.Analyze(after);
            Assert.AreEqual(SmartFanStatus.Conflict, modified.Personalization.SmartFan);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                SmartFanImageUpdater.SetInstalledAsync(installedPath, restoredPath, modified.Sha256, false));
            Assert.AreEqual(image.Sha256, (await BiosImageLoader.LoadValidatedAsync(restoredPath)).Sha256);
        }
        finally
        {
            File.Delete(installedPath);
            File.Delete(restoredPath);
        }
    }

    [TestMethod]
    public async Task SavesAndReadsBackTheFanCurve()
    {
        string source = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(source);
        string installedPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.bin");
        string tunedPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.bin");
        try
        {
            BiosImage installed = await SmartFanImageUpdater.SetInstalledAsync(source, installedPath, image.Sha256, true);
            byte[] installedBytes = await File.ReadAllBytesAsync(installedPath);
            Assert.IsFalse(SmartFanImageUpdater.TryReadCurve(installedBytes, installed, out _));

            FanCurve curve = FanCurve.Create(
                [new(30, 20), new(45, 40), new(60, 60), new(75, 80), new(85, 90)], 95);
            BiosImage tuned = await SmartFanImageUpdater.SetCurveAsync(
                installedPath, tunedPath, installed.Sha256, curve);
            byte[] tunedBytes = await File.ReadAllBytesAsync(tunedPath);
            Assert.IsTrue(SmartFanImageUpdater.TryReadCurve(tunedBytes, tuned, out FanCurve read));
            Assert.AreEqual(4, read.Points.Count);
            Assert.AreEqual(95, read.CriticalTemperature);
        }
        finally
        {
            File.Delete(installedPath);
            File.Delete(tunedPath);
        }
    }

    [TestMethod]
    public async Task RejectsCancelledStaleOrUnsupportedImageBeforeWriting()
    {
        string source = RepositoryTestFiles.Find("tests", "ReferenceBios", "X10X9916DV10_DONOR.bin");
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(source);
        string destination = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.bin");
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            SmartFanImageUpdater.SetInstalledAsync(source, destination, image.Sha256, true, new CancellationToken(true)));
        InvalidDataException stale = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            SmartFanImageUpdater.SetInstalledAsync(source, destination, new string('0', 64), true));
        Assert.AreEqual(OperationError.PersonalizationSourceChanged, stale.Message);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            SmartFanImageUpdater.SetInstalledAsync(source, destination, image.Sha256, true));
        Assert.IsFalse(File.Exists(destination));
    }
}
