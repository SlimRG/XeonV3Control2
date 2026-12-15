using System.Buffers.Binary;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class StartupLogoTests
{
    private static string ReferenceBios => RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");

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
