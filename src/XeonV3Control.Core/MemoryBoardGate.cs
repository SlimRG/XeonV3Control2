namespace XeonV3Control.Core;

public enum BoardMemoryAvailability
{
    Available,
    UnsupportedImage,
    UnsupportedHost
}

/// <summary>
/// Board-derived memory information (SMBIOS, live SPD, NUMA) is only shown for a
/// firmware image with X99/C610 evidence on a host detected as X99. Image-only
/// timing controls, unlock and stability testing are intentionally not gated here.
/// </summary>
public static class MemoryBoardGate
{
    public static BoardMemoryAvailability Evaluate(BiosImage image, bool hostIsX99)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!X99PlatformEvidence.IsPresent(image))
        {
            return BoardMemoryAvailability.UnsupportedImage;
        }
        return hostIsX99 ? BoardMemoryAvailability.Available : BoardMemoryAvailability.UnsupportedHost;
    }

    public static bool CanShowBoardMemory(BiosImage image, bool hostIsX99) =>
        Evaluate(image, hostIsX99) == BoardMemoryAvailability.Available;
}
