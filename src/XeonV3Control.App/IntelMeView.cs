using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private bool HasUsableIntelEngineRegion()
    {
        if (activeImage is not BiosImage image || activeSource is null)
        {
            return false;
        }

        FlashRegion? engine = image.Regions.SingleOrDefault(region =>
            region.Kind == FlashRegionKind.ME && region.WithinImage && region.Offset >= 0 && region.Length > 0);
        if (engine is null || !image.IntelEngineFirmware.RegionPresent)
        {
            return false;
        }

        // Preserve the hardware-dump provenance across UpdatedImage mutations.  ShowImage()
        // intentionally carries activeDumpRegions forward when an in-memory BIOS edit is
        // produced, so an unreadable ME region must stay unusable even after the source enum
        // changes from PartialSpi to UpdatedImage.  Otherwise the all-FF placeholder could
        // accidentally be exposed as a real Engine payload.
        if (activeDumpRegions.Count > 0)
        {
            FirmwareRegionReadStatus? status = activeDumpRegions.LastOrDefault(region => region.Kind == FlashRegionKind.ME);
            return status is not null && status.Readable;
        }

        // A direct file has no live-read provenance.  Its Engine region is usable only because
        // BiosImageLoader proved that the mapped region is actually contained in the file.
        return activeSource == ImageSourceKind.File || activeSource == ImageSourceKind.UpdatedImage;
    }

    private void RenderIntelMePage()
    {
        IntelMeResults.Children.Clear();
        if (!HasUsableIntelEngineRegion() || activeImage is not BiosImage image)
        {
            return;
        }

        StackPanel summary = Card(IntelMeResults, text["IntelMeImageSummary"]);
        AddRow(summary, text["IntelMeFamily"], EngineFamilyText(image.IntelEngineFirmware.Family));
        AddRow(summary, text["IntelMeVersion"], image.IntelEngineFirmware.Version ?? text["NotAvailable"]);
        FlashRegion? engine = image.Regions.SingleOrDefault(region =>
            region.Kind == FlashRegionKind.ME && region.WithinImage && region.Offset >= 0 && region.Length > 0);
        if (engine is not null)
        {
            AddRow(summary, text["IntelMeRegion"], $"0x{engine.Offset:X8}+0x{engine.Length:X}");
        }
        AddRow(summary, text["IntelMeSha256"], image.IntelEngineFirmware.RegionSha256 ?? text["NotAvailable"]);
    }

    private string EngineFamilyText(IntelEngineFirmwareFamily family) => family switch
    {
        IntelEngineFirmwareFamily.ServerPlatformServices => "SPS",
        IntelEngineFirmwareFamily.ManagementEngine => "ME",
        _ => text["NotAvailable"]
    };
}
