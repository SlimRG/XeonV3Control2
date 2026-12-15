using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class StartupLogoBitmapTests
{
    // Bottom-up BI_RGB bitmap with a black palette, matching the AMI logo layout.
    private static byte[] Bmp(int width, int height, int bits)
    {
        int colors = bits <= 8 ? 1 << bits : 0;
        int stride = (width * bits + 31) / 32 * 4;
        int imageSize = stride * height;
        byte[] data = new byte[14 + 40 + colors * 4 + imageSize];
        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(2), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(10), 14 + 40 + colors * 4);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22), height);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(28), (ushort)bits);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(34), imageSize);
        return data;
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(4)]
    [DataRow(8)]
    [DataRow(16)]
    [DataRow(24)]
    [DataRow(32)]
    public void ValidBitmapsAreAccepted(int bits)
    {
        Assert.IsTrue(StartupLogoBitmap.TryRead(Bmp(7, 3, bits), out StartupLogoInfo info));
        Assert.AreEqual(StartupLogoStatus.Present, info.Status);
        Assert.AreEqual(7, info.Width);
        Assert.AreEqual(3, info.Height);
        Assert.AreEqual(bits, info.BitsPerPixel);
    }

    [TestMethod]
    public void MalformedBitmapsAreRejected()
    {
        static byte[] Mutate(byte[] source, int offset, int value)
        {
            byte[] copy = (byte[])source.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(offset), value);
            return copy;
        }

        byte[] valid = Bmp(4, 2, 24);
        Assert.IsFalse(StartupLogoBitmap.TryRead(Mutate(valid, 0, 0x58), out _), "signature");
        Assert.IsFalse(StartupLogoBitmap.TryRead(Mutate(valid, 2, 1), out _), "file size");
        Assert.IsFalse(StartupLogoBitmap.TryRead(Mutate(valid, 10, 1), out _), "data offset");
        Assert.IsFalse(StartupLogoBitmap.TryRead(Mutate(valid, 14, 39), out _), "header size");
        Assert.IsFalse(StartupLogoBitmap.TryRead(Mutate(valid, 18, 0), out _), "width");
        Assert.IsFalse(StartupLogoBitmap.TryRead(Mutate(valid, 22, 0), out _), "height");
        Assert.IsFalse(StartupLogoBitmap.TryRead(Mutate(valid, 26, 2), out _), "planes");
        Assert.IsFalse(StartupLogoBitmap.TryRead(Mutate(valid, 28, 3), out _), "bit count");
        Assert.IsFalse(StartupLogoBitmap.TryRead(Mutate(valid, 34, 1), out _), "image size");
        Assert.IsFalse(StartupLogoBitmap.TryRead(valid.AsSpan(0, 30), out _), "truncated");
    }

    [TestMethod]
    public async Task RenderedPixelsLandInsideTheLogoAndLeaveOtherRowsIntact()
    {
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(
            RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin"));
        byte[] template = await StartupLogoImageUpdater.ReadAsync(image);
        Assert.IsTrue(StartupLogoBitmap.TryRead(template, out StartupLogoInfo target));

        const int width = 16, height = 8;
        byte[] bgra = new byte[width * height * 4];
        for (int i = 0; i < width * height; ++i)
        {
            bgra[i * 4 + 2] = 255; // red, premultiplied BGRA on black
            bgra[i * 4 + 3] = 255;
        }
        byte[] rendered = StartupLogoBitmap.Render(template, bgra, width, height);

        Assert.AreEqual(template.Length, rendered.Length);
        Assert.IsTrue(StartupLogoBitmap.TryRead(rendered, out StartupLogoInfo info));
        Assert.AreEqual(target.Width, info.Width);
        int stride = (target.Width * target.BitsPerPixel + 31) / 32 * 4;
        int start = BinaryPrimitives.ReadInt32LittleEndian(template.AsSpan(10));
        Assert.IsTrue(rendered.AsSpan(start, stride).SequenceEqual(template.AsSpan(start, stride)), "bottom row");

        int left = (target.Width - width) / 2, top = (target.Height - height) / 2;
        int x = left + width / 2, y = target.Height - top - height / 2 - 1;
        int bit = x * target.BitsPerPixel;
        byte packed = rendered[start + y * stride + bit / 8];
        int index = target.BitsPerPixel == 4 ? (bit % 8 == 0 ? packed >> 4 : packed & 0xF) : packed;
        Assert.AreNotEqual(0, index, "pasted pixel still black");
    }

    [TestMethod]
    public void FitKeepsAspectRatioAndRejectsInvalidTargets()
    {
        var target = new StartupLogoInfo(StartupLogoStatus.Present, 568, 151, 4, 100);
        (int width, int height) = StartupLogoBitmap.Fit(1920, 1080, target);
        Assert.IsTrue(width is > 0 and <= 568 && height is > 0 and <= 151);
        Assert.IsTrue(width == 568 || height == 151);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            StartupLogoBitmap.Fit(1, 1, new StartupLogoInfo(StartupLogoStatus.Unsupported)));
    }
}
