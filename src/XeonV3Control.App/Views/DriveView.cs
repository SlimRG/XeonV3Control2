using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private const double BytesPerKibibyte = 1024d;

    private void ShowDriveDetails(BiosImage image)
    {
        NvmeReport report = InspectNvmeReport(image);
        StackPanel card = Card(DriveResults, text["NvmeImageTitle"]);
        AddRow(card, text["Status"], NvmeStatusText(report));
        if (!report.AnalysisComplete)
        {
            card.Children.Add(Notice(text["NvmeImageTitle"], text["NvmeAnalysisIncomplete"], InfoBarSeverity.Warning));
        }
        else if (report.HardBlockReason is { } hardBlock)
        {
            card.Children.Add(Notice(text["NvmeImageTitle"], text[hardBlock], InfoBarSeverity.Error));
        }

        card.Children.Add(Label(text["NvmeModules"]));
        if (report.Modules.Count == 0)
        {
            card.Children.Add(Label(text["NvmeNoModules"]));
        }
        foreach (NvmeModule module in report.Modules)
        {
            AddNvmeModule(card, module);
        }

        if (report.TargetVolumeOffset is long volumeOffset)
        {
            AddRow(card, text["NvmeTargetTitle"], string.Format(text.Culture, text["NvmeTargetOffsetFormat"],
                volumeOffset, report.TargetVolumeLength / BytesPerKibibyte));
            AddRow(card, text["NvmeTargetRule"], text[report.TargetVolumeSource == NvmeTargetSource.CsmCore
                ? "NvmeTargetCsmCore"
                : "NvmeTargetFallback"]);
            AddRow(card, text["NvmeFreeSpace"], report.FreeSpaceBytes is long free
                ? string.Format(text.Culture, text["NvmeFreeSpaceFormat"], free, free / BytesPerKibibyte)
                : text["NvmeFreeSpaceUnknown"]);
        }
        if (report.HardBlockReason is null && report.TargetBlockReason is { } targetBlock)
        {
            card.Children.Add(Notice(text["NvmeTargetTitle"], text[targetBlock], InfoBarSeverity.Warning));
        }
        if (report.HardBlockReason is null && report.HasOurDriver)
        {
            card.Children.Add(Notice(text["NvmeImageTitle"], text["NvmeInstalledNote"], InfoBarSeverity.Success));
        }
        if (report.HardBlockReason is null && report.HasNativeNvme)
        {
            card.Children.Add(Notice(text["NvmeImageTitle"], text["NvmeNativeWarning"], InfoBarSeverity.Warning));
        }
        card.Children.Add(Label(text["NvmeRuntimeNotVerified"]));
        card.Children.Add(Label(text["NvmePerformanceNote"]));
        AddNvmeActions(card, image, report);
        card.Children.Add(Label(text["NvmeRequirements"]));
        card.Children.Add(new Expander
        {
            Header = text["NvmeLicenseTitle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = Label(NvmeCatalog.LicenseText())
        });
        AddWindowsRaid0PathCard(image);
    }

    private void AddWindowsRaid0PathCard(BiosImage image)
    {
        WindowsRaid0PathReport report = WindowsRaid0Path.Analyze(image);
        StackPanel card = Card(DriveResults, text["Raid0WindowsTitle"]);
        card.Name = "DriveWindowsRaid0Card";
        AddRow(card, text["Raid0WindowsStatus"],
            text[report.ReadyForSignedWindowsDriver ? "Raid0WindowsReady" : "Raid0WindowsUnavailable"]);
        foreach (WindowsRaid0Module module in report.Modules)
        {
            AddRow(card, text["Raid0WindowsFirmware"],
                string.Join(text["InlineListSeparator"], module.Component, module.Version ?? text["NotAvailable"],
                    module.Branch ?? text["NotAvailable"]));
        }
        if (report.FirmwareUpdateAvailable)
        {
            card.Children.Add(Notice(text["Raid0WindowsTitle"], text["Raid0WindowsUpdateAvailable"],
                InfoBarSeverity.Informational));
        }
        if (report.BlockReason is { } blockReason)
        {
            string key = blockReason switch
            {
                WindowsRaid0PathReport.NoFirmwareModule => "Raid0WindowsNoModule",
                WindowsRaid0PathReport.MultipleFirmwareModules => "Raid0WindowsMultiple",
                WindowsRaid0PathReport.UnknownBranch => "Raid0WindowsUnknownBranch",
                _ => "Raid0WindowsUnavailable"
            };
            card.Children.Add(Notice(text["Raid0WindowsTitle"], text[key], InfoBarSeverity.Warning));
        }
        else
        {
            card.Children.Add(Label(text["Raid0WindowsHowTo"]));
        }
        card.Children.Add(Label(text["Raid0WindowsDriverNote"]));
    }

    private static NvmeReport InspectNvmeReport(BiosImage image)
    {
        if (image.FilePath is { Length: > 0 } path && File.Exists(path))
        {
            try
            {
                byte[] source = File.ReadAllBytes(path);
                if (string.Equals(Convert.ToHexString(SHA256.HashData(source)), image.Sha256, StringComparison.Ordinal))
                {
                    return NvmeImageUpdater.Inspect(source, image);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return NvmeImageUpdater.Inspect(image);
    }

    private string NvmeStatusText(NvmeReport report) =>
        !report.AnalysisComplete ? text["NvmeStateIncomplete"] :
        report.HardBlockReason is not null ? text["NvmeStateConflict"] :
        report.HasOurDriver ? text[report.HasNativeNvme ? "NvmeStateOurAndNative" : "NvmeStateOurDriver"] :
        report.HasNativeNvme ? text["NvmeStateNative"] :
        text["NvmeStateAbsent"];

    private void AddNvmeModule(StackPanel card, NvmeModule module)
    {
        UefiDriverInfo driver = module.Driver;
        string kind = text[module.Kind switch
        {
            NvmeModuleKind.OurDriver => "NvmeModuleOur",
            NvmeModuleKind.SameGuidVariant => "NvmeModuleVariant",
            _ => "NvmeModuleNative"
        }];
        if (module.IsNested)
        {
            kind += " · " + text["NvmeNestedVolume"];
        }
        AddRow(card, driver.Name is { Length: > 0 } name ? name : text["UefiDriverStatusUnknown"], kind);
        card.Children.Add(new Expander
        {
            Header = text["ShowDetails"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = Label(string.Format(text.Culture, text["UefiDriverIdentityFormat"],
                driver.FileGuid, driver.VolumeOffset, driver.FileOffset, driver.Sha256))
        });
    }

    private void AddNvmeActions(StackPanel card, BiosImage image, NvmeReport report)
    {
        if (report.CanInstall)
        {
            Button install = NvmeActionButton(text["NvmeInstall"], primary: true);
            install.Click += async (_, _) => await InstallNvmeDriverAsync(image, allowAlongsideNative: false);
            card.Children.Add(install);
        }
        else if (report.CanInstallAlongsideNative)
        {
            Button install = NvmeActionButton(text["NvmeInstallAlongside"], primary: false);
            install.Click += async (_, _) => await InstallNvmeDriverAsync(image, allowAlongsideNative: true);
            card.Children.Add(install);
        }
        if (report.CanRemove)
        {
            Button remove = NvmeActionButton(text["NvmeRemove"], primary: false);
            remove.Click += async (_, _) => await RemoveNvmeDriverAsync(image);
            card.Children.Add(remove);
        }
    }

    private static Button NvmeActionButton(string label, bool primary)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left };
        if (primary)
        {
            button.Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle);
        }
        AutomationProperties.SetName(button, label);
        return button;
    }

    private async Task InstallNvmeDriverAsync(BiosImage image, bool allowAlongsideNative)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image))
        {
            return;
        }
        try
        {
            string action = text[allowAlongsideNative ? "NvmeInstallAlongside" : "NvmeInstall"];
            var dialog = new ContentDialog
            {
                Title = text["NvmeImageTitle"],
                Content = Label(text[allowAlongsideNative ? "NvmeInstallAlongsideConfirm" : "NvmeInstallConfirm"]),
                PrimaryButtonText = action,
                CloseButtonText = text["Cancel"],
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary ||
                operation is not null || !ReferenceEquals(activeImage, image))
            {
                return;
            }
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.UefiDriverUpdate);
                BiosImage updated = await Task.Run(() => NvmeImageUpdater.InstallFileAsync(
                    image.FilePath, destination, image.Sha256, allowAlongsideNative, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Drive);
                SetNotice(DriveNoticeBar, text["Completed"], text["NvmeInstalledMessage"], InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingNvmeDriver);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.UpdatingNvmeDriver, error);
        }
    }

    private async Task RemoveNvmeDriverAsync(BiosImage image)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image))
        {
            return;
        }
        try
        {
            string action = text["NvmeRemove"];
            var dialog = new ContentDialog
            {
                Title = text["NvmeImageTitle"],
                Content = Label(text["NvmeRemoveConfirm"]),
                PrimaryButtonText = action,
                CloseButtonText = text["Cancel"],
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary ||
                operation is not null || !ReferenceEquals(activeImage, image))
            {
                return;
            }
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.UefiDriverUpdate);
                BiosImage updated = await Task.Run(() => NvmeImageUpdater.RemoveFileAsync(
                    image.FilePath, destination, image.Sha256, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Drive);
                SetNotice(DriveNoticeBar, text["Completed"], text["NvmeRemovedMessage"], InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingNvmeDriver);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.UpdatingNvmeDriver, error);
        }
    }
}
