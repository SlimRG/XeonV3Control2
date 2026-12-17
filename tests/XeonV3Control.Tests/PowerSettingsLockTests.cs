using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class PowerSettingsLockTests
{
    private static readonly Guid PlatformFile = new("abbce13d-e25a-4d9f-a1f9-2f7710786892");

    private static byte[] ReadFixture() => File.ReadAllBytes(
        RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin"));

    [TestMethod]
    public void PreparationDoesNotGrowHiiOrChangeUnrelatedFirmware()
    {
        byte[] source = ReadFixture();
        BiosImage before = BiosImageLoader.Analyze(source);
        byte[] updated = AmiCStateDefaultsEditor.Apply(source, before, default);
        BiosImage after = BiosImageLoader.Analyze(updated);

        Assert.AreEqual(TurboBoostCStateDefaults.Configured, after.CStateDefaults);
        Assert.IsFalse(after.UefiDrivers.Incomplete);
        Assert.IsFalse(after.TurboBoostUnlock.Incomplete);
        CollectionAssert.AreEqual(before.Volumes.ToArray(), after.Volumes.ToArray());
        CollectionAssert.AreEqual(source[..0x800000], updated[..0x800000]);

        byte[] ReadForms(byte[] image, BiosImage bios)
        {
            Assert.IsTrue(AmiLzmaFfsEditor.TryLocateUniqueFile(image, bios, PlatformFile, default, out var located));
            Assert.IsTrue(AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
                image.AsSpan(located.File.Offset, located.File.Size), default, out byte[] forms, out _, out _, out _));
            return forms;
        }

        byte[] originalForms = ReadForms(source, before);
        byte[] updatedForms = ReadForms(updated, after);
        Assert.AreEqual(originalForms.Length, updatedForms.Length);
        bool[] renamed = new bool[originalForms.Length];
        foreach (string title in new[] { "SOCKET RAPL Config", "CPU - Advanced PM Tuning", "CPU C State Control" })
        {
            byte[] needle = System.Text.Encoding.Unicode.GetBytes(title + "\0");
            for (int i = 0; i <= originalForms.Length - needle.Length; i++)
                if (originalForms.AsSpan(i).StartsWith(needle))
                    for (int j = 0; j < needle.Length; j++) renamed[i + j] = true;
        }
        int changes = 0;
        for (int i = 0; i < originalForms.Length; i++)
        {
            if (originalForms[i] == updatedForms[i]) continue;
            // The section titles are renamed to a warning with the same length.
            if (renamed[i]) continue;
            Assert.AreEqual(0x10, originalForms[i] ^ updatedForms[i],
                $"Only standard-default flags may change, at byte {i}.");
            changes++;
        }
        Assert.IsTrue(changes > 0);
        Assert.IsTrue(updatedForms.AsSpan().IndexOf(
            System.Text.Encoding.Unicode.GetBytes("[DON'T TOUCH!]")) >= 0, "warning title missing");
    }

    [TestMethod]
    public async Task IncompleteFirmwareIsRejectedWithoutSavingOutput()
    {
        byte[] source = ReadFixture();
        BiosImage original = BiosImageLoader.Analyze(source);
        Assert.IsTrue(AmiLzmaFfsEditor.TryLocateUniqueFile(source, original, PlatformFile, default, out var platform));

        byte[] damaged = (byte[])source.Clone();
        // Simulate a broken file header while keeping the outer FV header intact.
        damaged.AsSpan(platform.File.Offset, platform.File.HeaderSize).Clear();
        BiosImage incomplete = BiosImageLoader.Analyze(damaged);
        Assert.IsTrue(incomplete.UefiDrivers.Incomplete || incomplete.TurboBoostUnlock.Incomplete);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            TurboBoostSetupImageUpdater.ValidatePreparationStage(source, original, damaged, incomplete));
        TurboBoostSetupPlan blocked = TurboBoostSetupImageUpdater.Plan(damaged, incomplete);
        Assert.IsFalse(blocked.CanExecute);
        Assert.AreEqual(TurboCheckDriverReason.Incomplete, blocked.Reason);

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string input = Path.Combine(directory.FullName, "damaged.bin");
            string output = Path.Combine(directory.FullName, "result.bin");
            await File.WriteAllBytesAsync(input, damaged);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                TurboBoostSetupImageUpdater.ApplyFileAsync(input, output, blocked));
            Assert.IsFalse(File.Exists(output));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                EmbeddedTurboDriver.CommitAsync(output, damaged, default));
            Assert.IsFalse(File.Exists(output));
            CollectionAssert.AreEqual(damaged, await File.ReadAllBytesAsync(input));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void StageRejectsChangeOutsideBiosRegion()
    {
        byte[] source = ReadFixture();
        BiosImage before = BiosImageLoader.Analyze(source);
        byte[] changed = (byte[])source.Clone();
        // Flip one byte in an opaque non-BIOS region of the offline fixture.
        FlashRegion engine = before.Regions.Single(region => region.Kind == FlashRegionKind.ME);
        changed[checked((int)(engine.Offset + engine.Length - 1))] ^= 1;
        BiosImage after = BiosImageLoader.Analyze(changed);

        Assert.ThrowsExactly<InvalidDataException>(() =>
            TurboBoostSetupImageUpdater.ValidatePreparationStage(source, before, changed, after));
    }
}
