using System.Buffers.Binary;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class StartupLogoTests
{
    private static string ReferenceBios => RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");

    [TestMethod]
    public void OsLogoLocatorAcceptsOnlyAnExistingConfiguredOemLogo()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("os-logo-test-");
        try
        {
            string configured = Path.Combine(root.FullName, "oem.png");
            File.WriteAllBytes(configured, [4, 5, 6]);
            Assert.AreEqual(Path.GetFullPath(configured), OsLogoLocator.FindConfigured(configured));
            Assert.IsNull(OsLogoLocator.FindConfigured(null));
            Assert.IsNull(OsLogoLocator.FindConfigured(Path.Combine(root.FullName, "missing.png")));
            string unsupported = Path.Combine(root.FullName, "oem.txt");
            File.WriteAllText(unsupported, "not an image");
            Assert.IsNull(OsLogoLocator.FindConfigured(unsupported));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void WindowsEfiLogoExtractorReadsSyntheticWimAcrossChunkBoundaries()
    {
        string fixture = RepositoryTestFiles.Find("tests", "StartupLogoFixture.wim");
        DirectoryInfo work = Directory.CreateTempSubdirectory("wim-logo-fixture-");
        try
        {
            Assert.IsTrue(WindowsEfiLogoExtractor.TryExtractWimLogo(fixture, work.FullName,
                Path.Combine(work.FullName, "image"), out string? logoPath));
            byte[] bmp = File.ReadAllBytes(logoPath!);
            Assert.AreEqual(54 + 320 * 120 * 3, bmp.Length);
            Assert.AreEqual(320, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(18)));
            Assert.AreEqual(120, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(22)));
            CollectionAssert.AreEqual(new byte[] { 0x2A, 0x70, 0xD0 }, bmp[^3..]);
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void WindowsEfiLogoExtractorExtractsBootLogoFromBootResources()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!File.Exists(Path.Combine(windows, "Boot", "Resources", "bootres.dll")))
            Assert.Inconclusive("Windows EFI boot resources are not installed on this machine.");
        DirectoryInfo work = Directory.CreateTempSubdirectory("efi-logo-test-");
        try
        {
            Assert.IsTrue(WindowsEfiLogoExtractor.TryExtract(windows, work.FullName, out string? logoPath));
            Assert.IsNotNull(logoPath);
            Assert.AreEqual("winlogo5.bmp", Path.GetFileName(logoPath));
            byte[] bmp = File.ReadAllBytes(logoPath);
            Assert.AreEqual((byte)'B', bmp[0]);
            Assert.AreEqual((byte)'M', bmp[1]);
            Assert.IsGreaterThan(200, BitConverter.ToInt32(bmp, 18));
            Assert.IsGreaterThan(200, BitConverter.ToInt32(bmp, 22));
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task StartupLogoCanBeReplacedWithComplexPixelsWithinVolume()
    {
        string sourcePath = ReferenceBios;
        BiosImage source = await BiosImageLoader.LoadValidatedAsync(sourcePath);
        StartupLogoInfo info = await StartupLogoImageUpdater.InspectAsync(source);
        Assert.AreEqual(StartupLogoStatus.Present, info.Status);
        int width = info.Width, height = info.Height;
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; ++y)
        {
            for (int x = 0; x < width; ++x)
            {
                int index = (y * width + x) * 4;
                int r = (x * 255 / Math.Max(1, width - 1) + (x ^ y) * 3) & 255;
                int g = (y * 255 / Math.Max(1, height - 1) + (x + y) * 5) & 255;
                int b = ((x * 13 + y * 17) ^ (x * y)) & 255;
                pixels[index] = (byte)b;
                pixels[index + 1] = (byte)g;
                pixels[index + 2] = (byte)r;
                pixels[index + 3] = 255;
            }
        }
        string destinationPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        string removedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            BiosImage replaced = await StartupLogoImageUpdater.ReplacePixelsAsync(
                sourcePath, destinationPath, source, pixels, width, height);
            Assert.AreEqual(source.Size, replaced.Size);
            byte[] logo = await StartupLogoImageUpdater.ReadAsync(replaced);
            Assert.IsTrue(StartupLogoBitmap.TryRead(logo, out StartupLogoInfo imported));
            Assert.AreEqual(width, imported.Width);
            Assert.AreEqual(height, imported.Height);
            int dataOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(logo.AsSpan(10));
            Assert.IsTrue(logo.AsSpan(dataOffset).IndexOfAnyExcept((byte)0) >= 0);
            BiosImage removed = await StartupLogoImageUpdater.RemoveAsync(
                destinationPath, removedPath, replaced);
            StartupLogoInfo removedInfo = await StartupLogoImageUpdater.InspectAsync(removed);
            Assert.AreEqual(StartupLogoStatus.Blanked, removedInfo.Status);
        }
        finally
        {
            File.Delete(destinationPath);
            File.Delete(removedPath);
        }
    }

    [TestMethod]
    public async Task StartupLogoCanBeReplacedAndRemovedWithoutChangingNeighbours()
    {
        string sourcePath = ReferenceBios;
        BiosImage source = await BiosImageLoader.LoadValidatedAsync(sourcePath);
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath);

        StartupLogoInfo info = await StartupLogoImageUpdater.InspectAsync(source);
        Assert.AreEqual(StartupLogoStatus.Present, info.Status);
        Assert.AreEqual(568, info.Width);
        Assert.AreEqual(151, info.Height);
        Assert.AreEqual(4, info.BitsPerPixel);
        Assert.IsTrue(AmiLzmaFfsEditor.TryLocateUniqueFile(
            sourceBytes, source, StartupLogoImageUpdater.LogoFileGuid, CancellationToken.None,
            out AmiLzmaFfsEditor.LocatedFile located));

        byte[] original = await StartupLogoImageUpdater.ReadAsync(source);
        int dataOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(10));
        byte[] replacement = original.ToArray();
        for (int i = dataOffset; i < dataOffset + 64 && i < replacement.Length; ++i)
        {
            replacement[i] ^= 0xFF;
        }

        string replacedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        string removedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            BiosImage replaced = await StartupLogoImageUpdater.ReplaceAsync(sourcePath, replacedPath, source, replacement);
            CollectionAssert.AreEqual(replacement, await StartupLogoImageUpdater.ReadAsync(replaced));

            byte[] replacedBytes = await File.ReadAllBytesAsync(replacedPath);
            Assert.AreEqual(sourceBytes.Length, replacedBytes.Length);
            Assert.IsTrue(sourceBytes.AsSpan(0, located.File.Offset)
                .SequenceEqual(replacedBytes.AsSpan(0, located.File.Offset)));
            Assert.IsTrue(sourceBytes.AsSpan(located.File.NextOffset)
                .SequenceEqual(replacedBytes.AsSpan(located.File.NextOffset)));

            BiosImage removed = await StartupLogoImageUpdater.RemoveAsync(replacedPath, removedPath, replaced);
            byte[] removedLogo = await StartupLogoImageUpdater.ReadAsync(removed);
            Assert.AreEqual(original.Length, removedLogo.Length);
            StartupLogoInfo removedInfo = await StartupLogoImageUpdater.InspectAsync(removed);
            Assert.AreEqual(StartupLogoStatus.Blanked, removedInfo.Status);
            Assert.AreEqual(info.Width, removedInfo.Width);
            for (int i = dataOffset; i < removedLogo.Length; ++i)
            {
                Assert.AreEqual(0, removedLogo[i]);
            }
        }
        finally
        {
            File.Delete(replacedPath);
            File.Delete(removedPath);
        }
    }

    [TestMethod]
    public async Task ReplacementWithDifferentDimensionsIsRejected()
    {
        string sourcePath = ReferenceBios;
        BiosImage source = await BiosImageLoader.LoadValidatedAsync(sourcePath);
        byte[] wrong = await StartupLogoImageUpdater.ReadAsync(source);
        BinaryPrimitives.WriteInt32LittleEndian(wrong.AsSpan(18), 320);

        string destinationPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                StartupLogoImageUpdater.ReplaceAsync(sourcePath, destinationPath, source, wrong));
            Assert.IsFalse(File.Exists(destinationPath));
        }
        finally
        {
            File.Delete(destinationPath);
        }
    }
}
