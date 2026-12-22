using XeonV3Control.App.Hardware;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private enum IntelEngineAvailability
    {
        NoImage,
        Available,
        MissingRegion,
        UnreadableRegion,
        Placeholder,
        NotIntelSpi
    }

    private bool HasUsableIntelEngineRegion() =>
        GetIntelEngineAvailability() == IntelEngineAvailability.Available;

    private IntelEngineAvailability GetIntelEngineAvailability()
    {
        if (activeImage is not BiosImage image || activeSource is null)
        {
            return IntelEngineAvailability.NoImage;
        }

        // ShowImage preserves hardware read status across UpdatedImage mutations.
        // Check it first because an unreadable region is filled with FF by the reader.
        FirmwareRegionReadStatus? status = activeDumpRegions.LastOrDefault(region => region.Kind == FlashRegionKind.ME);
        if (status is { Readable: false })
        {
            return IntelEngineAvailability.UnreadableRegion;
        }

        FlashRegion? engine = image.Regions.SingleOrDefault(region =>
            region.Kind == FlashRegionKind.ME && region.WithinImage && region.Offset >= 0 && region.Length > 0);
        if (engine is null)
        {
            return activeOriginalSource is ImageSourceKind.BiosRegion or ImageSourceKind.PartialSpi ||
                image.Kind == ImageKind.IntelSpiImage || image.Regions.Count > 0
                ? IntelEngineAvailability.MissingRegion
                : IntelEngineAvailability.NotIntelSpi;
        }

        // A mapped region in a hardware dump must have positive read provenance.
        if (activeDumpRegions.Count > 0 && status is null ||
            activeDumpRegions.Count == 0 && activeSource is not (ImageSourceKind.File or ImageSourceKind.UpdatedImage))
        {
            return IntelEngineAvailability.UnreadableRegion;
        }

        return image.IntelEngineFirmware.RegionPresent
            ? IntelEngineAvailability.Available
            : IntelEngineAvailability.Placeholder;
    }

    private void RenderIntelMePage()
    {
        IntelMeResults.Children.Clear();
        IntelMeNoticeBar.IsOpen = false;
        if (activeImage is not BiosImage image)
        {
            return;
        }

        IntelEngineAvailability availability = GetIntelEngineAvailability();
        if (availability != IntelEngineAvailability.Available)
        {
            string reasonKey = availability switch
            {
                IntelEngineAvailability.MissingRegion => "IntelMeUnavailableMissingRegion",
                IntelEngineAvailability.UnreadableRegion => "IntelMeUnavailableUnreadableRegion",
                IntelEngineAvailability.Placeholder => "IntelMeUnavailablePlaceholder",
                IntelEngineAvailability.NotIntelSpi => "IntelMeUnavailableNotIntelSpi",
                _ => "IntelMeUnavailableMissingRegion"
            };
            SetNotice(IntelMeNoticeBar, text["IntelMeUnavailableTitle"], text[reasonKey], InfoBarSeverity.Warning);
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
        AddRow(summary, text["IntelMePartitions"], image.IntelEngineFirmware.PartitionCount.ToString("N0", text.Culture));
        AddRow(summary, text["IntelMeModules"], image.IntelEngineFirmware.ModuleCount.ToString("N0", text.Culture));
        ShowSpiProtection(summary);
        ShowMeCleanPlan(summary, image);
    }

    private void ShowMeCleanPlan(StackPanel parent, BiosImage image)
    {
        StackPanel card = Card(parent, text["IntelMeCleanTitle"]);
        var values = new StackPanel { Spacing = 4 };
        card.Children.Add(values);
        byte[]? cleaned = null;
        var export = new Button
        {
            Content = text["IntelMeCleanExport"],
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = false
        };
        var prepare = new Button
        {
            Content = text["IntelMeCleanPrepare"],
            HorizontalAlignment = HorizontalAlignment.Left
        };
        prepare.Click += (_, _) =>
        {
            values.Children.Clear();
            cleaned = null;
            export.IsEnabled = false;
            try
            {
                FlashRegion? region = image.Regions.SingleOrDefault(item =>
                    item.Kind == FlashRegionKind.ME && item.WithinImage && item.Offset >= 0 && item.Length > 0);
                if (region is null || image.FilePath is not { Length: > 0 } path || !File.Exists(path))
                {
                    values.Children.Add(Label(text["IntelMeCleanNoRegion"]));
                    return;
                }
                byte[] source = File.ReadAllBytes(path);
                IntelEngineWritePlan plan = IntelEngineWritePlanner.PlanCleaned(
                    source.AsSpan((int)region.Offset, (int)region.Length));
                AddRow(values, text["IntelMeCleanCanWrite"], plan.CanWrite.ToString(text.Culture));
                foreach (string issue in plan.Issues) values.Children.Add(Label(issue));
                cleaned = plan.CanWrite ? plan.Target : null;
                export.IsEnabled = cleaned is not null;
            }
            catch (Exception error)
            {
                values.Children.Add(Label(error.Message));
            }
        };
        export.Click += (_, _) =>
        {
            if (cleaned is null) return;
            string name = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cleaned))[..16];
            string path = Path.Combine(Path.GetTempPath(), $"me-cleaned-{name}.bin");
            // Never overwrite a file with different content: a stale export must
            // not be replaced silently.
            if (File.Exists(path) && !File.ReadAllBytes(path).AsSpan().SequenceEqual(cleaned))
                path = Path.Combine(Path.GetTempPath(), $"me-cleaned-{DateTime.Now:yyyyMMddHHmmss}.bin");
            File.WriteAllBytes(path, cleaned);
            AddRow(values, text["IntelMeCleanSaved"], path);
        };
        card.Children.Add(prepare);
        card.Children.Add(export);
    }

    private void ShowSpiProtection(StackPanel parent)
    {
        StackPanel card = Card(parent, text["IntelMeSpiProtection"]);
        var values = new StackPanel { Spacing = 4 };
        card.Children.Add(values);
        var read = new Button
        {
            Content = text["IntelMeSpiProtectionRead"],
            HorizontalAlignment = HorizontalAlignment.Left
        };
        read.Click += async (_, _) =>
        {
            read.IsEnabled = false;
            values.Children.Clear();
            try
            {
                X99SpiFlasher.SpiProtectionSnapshot snapshot = await Task.Run(() =>
                {
                    using ThrottleStopDriver driver = ThrottleStopDriver.Open(cancellationToken: CancellationToken.None);
                    return new X99SpiFlasher(driver).ReadProtectionSnapshot();
                });
                AddRow(values, "FRAP", $"0x{snapshot.Permissions:X8}");
                for (int index = 0; index < snapshot.ProtectedRanges.Length; ++index)
                    AddRow(values, $"PR{index}", $"0x{snapshot.ProtectedRanges[index]:X8}");
                AddRow(values, "BIOS_CNTL", $"0x{snapshot.BiosControl:X2}");
            }
            catch (Exception error)
            {
                values.Children.Add(Label(error.Message));
            }
            finally
            {
                read.IsEnabled = true;
            }
        };
        card.Children.Add(read);
    }

    private string EngineFamilyText(IntelEngineFirmwareFamily family) => family switch
    {
        IntelEngineFirmwareFamily.ServerPlatformServices => "SPS",
        IntelEngineFirmwareFamily.ManagementEngine => "ME",
        _ => text["NotAvailable"]
    };
}
