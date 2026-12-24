namespace XeonV3Control.Core;

/// <summary>
/// Architecture-level evidence that a firmware image belongs to the Intel X99/C610/Grantley
/// platform family.  Marketing/vendor names are intentionally excluded: Chinese LGA2011-3
/// boards are routinely rebranded and cross-flashed between compatible firmware families.
/// </summary>
internal static class X99PlatformEvidence
{
    private const uint BroadwellEProcessorSignature = 0x000406F1;

    private static readonly HashSet<string> PlatformMarkers = new(StringComparer.Ordinal)
    {
        "X99",
        "Grantley",
        "Wellsburg",
        "C610",
        "C612"
    };

    internal static bool IsPresent(BiosImage image)
    {
        ArgumentNullException.ThrowIfNull(image);

        if (image.TurboBoostUnlock.Microcodes.Any(microcode =>
                microcode.ProcessorSignature is TurboBoostUnlockReport.XeonE5V3ProcessorSignature or BroadwellEProcessorSignature))
        {
            return true;
        }

        return image.Markers.Any(marker => PlatformMarkers.Contains(marker));
    }
}
