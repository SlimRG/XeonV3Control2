namespace XeonV3Control.Core;

/// <summary>Resolves an Engine region payload from a user-supplied firmware file.</summary>
public static class IntelEngineUpdateSource
{
    /// <summary>
    /// Accepts either a bare Engine region or a full SPI/BIOS image that carries an
    /// Engine region of the expected size. Nothing is guessed: an ambiguous file is rejected.
    /// </summary>
    public static byte[] Resolve(ReadOnlySpan<byte> file, int regionLength)
    {
        if (regionLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(regionLength));
        }
        if (file.Length == regionLength)
        {
            return file.ToArray();
        }
        byte[] image = file.ToArray();
        BiosImage bios;
        try
        {
            bios = BiosImageLoader.Analyze(image);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        {
            throw new InvalidDataException(OperationError.IntelMeRegionInvalid, error);
        }
        FlashRegion? region = bios.Regions.SingleOrDefault(item =>
            item.Kind == FlashRegionKind.ME && item.WithinImage && item.Length == regionLength);
        if (region is null || region.Offset < 0 || region.Offset + region.Length > image.Length)
        {
            throw new InvalidDataException(OperationError.IntelMeRegionInvalid);
        }
        return image.AsSpan((int)region.Offset, (int)region.Length).ToArray();
    }
}
