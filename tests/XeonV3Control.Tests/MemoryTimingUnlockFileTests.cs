using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class MemoryTimingUnlockFileTests
{
    private const string Dataset = @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_extracted_2026-12-18\images";

    [TestMethod]
    public async Task PrepareFileStagesVerifiedUnlockedFullImage()
    {
        if (!Directory.Exists(Dataset))
        {
            Assert.Inconclusive("dataset not available");
        }
        foreach (string file in Directory.GetFiles(Dataset, "*.bin").Take(30))
        {
            byte[] source = File.ReadAllBytes(file);
            MemoryTimingUnlockPlan plan;
            try
            {
                plan = MemoryTimingUnlock.Plan(source);
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException)
            {
                continue;
            }
            if (!plan.CanApply)
            {
                continue;
            }
            BiosImage original = BiosImageLoader.Analyze(source, file);
            if (original.Kind != ImageKind.IntelSpiImage || original.Issues.Count != 0)
            {
                continue;
            }

            string folder = Path.Combine(Path.GetTempPath(), "ram-unlock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string destination = Path.Combine(folder, "ram-timing-unlock.bin");
                BiosImage updated;
                try
                {
                    updated = await MemoryTimingUnlock.PrepareFileAsync(original, destination);
                }
                catch (InvalidDataException)
                {
                    // Recompression of the patched module can grow past its original
                    // FFS slot; the unlock must fail closed without writing a file.
                    Assert.IsFalse(File.Exists(destination));
                    continue;
                }
                byte[] result = await BiosImageLoader.ReadVerifiedBytesAsync(updated);
                Assert.AreEqual(Path.GetFullPath(destination), updated.FilePath);
                Assert.AreEqual(ImageKind.IntelSpiImage, updated.Kind);
                Assert.AreEqual(0, updated.Issues.Count);
                CollectionAssert.AreEqual(MemoryTimingUnlock.Apply(source), result);
                Assert.IsFalse(MemoryTimingUnlock.Plan(result).CanApply);
                Assert.IsTrue(MemoryTimingAnalyzer.Analyze(result).Controls.Any(control => control.TimingOverride));
                CollectionAssert.AreEqual(source, await File.ReadAllBytesAsync(file));

                await Assert.ThrowsExactlyAsync<IOException>(() =>
                    MemoryTimingUnlock.PrepareFileAsync(original, destination));
                CollectionAssert.AreEqual(result, await File.ReadAllBytesAsync(destination));

                string repeated = Path.Combine(folder, "repeated.bin");
                BiosImage stale = original with { Sha256 = new string('0', 64) };
                await Assert.ThrowsExactlyAsync<IOException>(() =>
                    MemoryTimingUnlock.PrepareFileAsync(stale, repeated));
                Assert.IsFalse(File.Exists(repeated));
                return;
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        Assert.Inconclusive("no unlockable full SPI image found in the first 30 dataset files");
    }
}
