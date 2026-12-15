using System.Buffers.Binary;

namespace XeonV3Control.Core;

/// <summary>Writes premultiplied BGRA pixels on black into a bottom-up AMI BI_RGB bitmap.</summary>
public static class StartupLogoBitmap
{
    private const int HeaderBytes = 14 + 40;
    public const int MaximumPixels = UefiDriverInspectionPolicy.MaximumExpandedSectionBytes / 4;

    internal static bool TryRead(ReadOnlySpan<byte> bmp, out StartupLogoInfo info)
    {
        info = StartupLogoInfo.Unsupported;
        if (bmp.Length < HeaderBytes || !bmp.StartsWith("BM"u8) ||
            ReadInt(bmp, 2) != bmp.Length || ReadInt(bmp, 14) != 40 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bmp[26..]) != 1 || ReadInt(bmp, 30) != 0)
            return false;

        int width = ReadInt(bmp, 18), height = ReadInt(bmp, 22);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(bmp[28..]);
        if (width <= 0 || height <= 0 || (long)width * height > MaximumPixels ||
            bits is not (1 or 4 or 8 or 16 or 24 or 32)) return false;

        int colors = bits <= 8 ? 1 << bits : 0;
        int size = RowBytes(width, bits) * height;
        if (ReadInt(bmp, 10) != HeaderBytes + colors * 4 ||
            ReadInt(bmp, 10) != bmp.Length - size ||
            ReadInt(bmp, 34) != 0 && ReadInt(bmp, 34) != size ||
            ReadInt(bmp, 46) != 0 && ReadInt(bmp, 46) != colors) return false;

        info = new(StartupLogoStatus.Present, width, height, bits, bmp.Length);
        return true;
    }

    public static (int Width, int Height) Fit(int width, int height, StartupLogoInfo target)
    {
        if (width <= 0 || height <= 0 || target.Width <= 0 || target.Height <= 0 ||
            (long)target.Width * target.Height > MaximumPixels)
            throw new InvalidDataException(OperationError.PersonalizationInvalidLogo);
        double scale = Math.Min((double)target.Width / width, (double)target.Height / height);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    internal static byte[] Blank(ReadOnlySpan<byte> template)
    {
        byte[] blank = new byte[template.Length];
        template[..HeaderBytes].CopyTo(blank);
        return blank;
    }

    // Blank() keeps only the header, so trailing zero bytes mean a blanked logo.
    internal static bool IsBlank(ReadOnlySpan<byte> bmp) =>
        bmp.Length > HeaderBytes && bmp[HeaderBytes..].IndexOfAnyExcept((byte)0) < 0;

    public static byte[] Render(ReadOnlySpan<byte> template, ReadOnlySpan<byte> bgra, int width, int height,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!TryRead(template, out StartupLogoInfo target) || width <= 0 || height <= 0 ||
            width > target.Width || height > target.Height || bgra.Length != width * height * 4)
            throw new InvalidDataException(OperationError.PersonalizationInvalidLogo);

        byte[] bitmap = Blank(template);
        int bits = target.BitsPerPixel;
        byte[] indices = bits <= 8 ? BuildPalette(bgra, bitmap.AsSpan(HeaderBytes, 4 << bits), token) : [];
        int start = ReadInt(bitmap, 10);
        int stride = RowBytes(target.Width, bits);
        int left = (target.Width - width) / 2, top = (target.Height - height) / 2;
        for (int y = 0; y < height; ++y)
        {
            token.ThrowIfCancellationRequested();
            Span<byte> row = bitmap.AsSpan(start + (target.Height - top - y - 1) * stride, stride);
            for (int x = 0; x < width; ++x)
            {
                ReadOnlySpan<byte> color = bgra.Slice((y * width + x) * 4, 3);
                int bit = (x + left) * bits;
                int offset = bit / 8;
                if (bits <= 8)
                    row[offset] |= (byte)(indices[Bucket(color)] << (8 - bits - bit % 8));
                else if (bits == 16)
                {
                    int rgb555 = (color[2] >> 3) << 10 | (color[1] >> 3) << 5 | (color[0] >> 3);
                    BinaryPrimitives.WriteUInt16LittleEndian(row[offset..], (ushort)rgb555);
                }
                else
                    color.CopyTo(row[offset..]);
            }
        }
        return bitmap;
    }

    // Keep the most common logo colors. Quantize only the lookup keys so solid colors stay exact.
    private static byte[] BuildPalette(ReadOnlySpan<byte> bgra, Span<byte> palette, CancellationToken token)
    {
        const int buckets = 1 << 12;
        var counts = new int[buckets];
        var colors = new int[buckets];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            int key = Bucket(bgra[i..]);
            if (counts[key]++ == 0) colors[key] = ReadInt(bgra, i) & 0xffffff;
        }
        var indices = new byte[buckets];
        int used = 1; // Index zero is reserved for black padding and transparent pixels.
        foreach (int key in Enumerable.Range(1, buckets - 1).Where(k => counts[k] > 0).OrderByDescending(k => counts[k]))
        {
            token.ThrowIfCancellationRequested();
            if (used < palette.Length / 4)
            {
                indices[key] = (byte)used;
                BinaryPrimitives.WriteInt32LittleEndian(palette[(4 * used++)..], colors[key]);
                continue;
            }

            int best = int.MaxValue;
            for (int i = 0; i < used; i++)
            {
                int distance = 0;
                for (int channel = 0; channel < 3; channel++)
                {
                    int delta = ((colors[key] >> (channel * 8)) & 255) - palette[i * 4 + channel];
                    distance += delta * delta;
                }
                if (distance >= best) continue;
                best = distance;
                indices[key] = (byte)i;
            }
        }
        return indices;
    }

    private static int Bucket(ReadOnlySpan<byte> c) => (c[2] >> 4) << 8 | (c[1] & 0xf0) | (c[0] >> 4);
    private static int RowBytes(int width, int bits) => (width * bits + 31) / 32 * 4;
    private static int ReadInt(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
}
