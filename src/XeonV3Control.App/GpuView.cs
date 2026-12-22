using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private static bool CanConfigureGpu(BiosImage image) =>
        TurboBoostUnlockImageUpdater.CanUpdate(image) || TurboBoostUnlockImageUpdater.IsInstalled(image);

    private void ShowGpuDetails(BiosImage image)
    {
        ReBarReport report = ReBarImageUpdater.Inspect(image);
        StackPanel reBar = Card(GpuResults, text["NavReBar"]);
        if (report.BlockReason is { } blocked)
            reBar.Children.Add(Notice(text["UefiDriverUpdateDispositionBlocked"], text[blocked], InfoBarSeverity.Warning));
        else
            reBar.Children.Add(Label(text[report.Modules.Count == 0 ? "ReBarAbsent" : "ReBarRuntimeNotVerified"]));
        var openReBar = new Button { Content = text["GpuOpenReBar"] };
        openReBar.Click += (_, _) => NavigateTo(WorkspacePage.ReBar);
        reBar.Children.Add(openReBar);

        StackPanel tensor = Card(GpuResults, text["GpuTensorUnlock"]);
        tensor.Children.Add(Label(text["GpuTensorPending"]));
        byte mask = TurboBoostUnlockImageUpdater.InstalledGpuMask(image) ?? 0;
        if (mask == 0) mask = 4;
        var turing = new CheckBox { Content = text["GpuTuring"], IsChecked = (mask & 1) != 0 };
        var ampere = new CheckBox { Content = text["GpuAmpere"], IsChecked = (mask & 2) != 0 };
        var ada = new CheckBox { Content = text["GpuAda"], IsChecked = (mask & 4) != 0 };
        tensor.Children.Add(turing);
        tensor.Children.Add(ampere);
        tensor.Children.Add(ada);
        byte SelectedMask() => (byte)((turing.IsChecked == true ? 1 : 0) |
            (ampere.IsChecked == true ? 2 : 0) | (ada.IsChecked == true ? 4 : 0));

        bool canConfigure = CanConfigureGpu(image);
        if (!canConfigure)
            tensor.Children.Add(Label(text["GpuUnlockRequired"]));
        var install = new Button
        {
            Content = text["GpuInstallPolicy"],
            Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle),
            IsEnabled = canConfigure
        };
        void UpdateButton(object sender, RoutedEventArgs args) =>
            install.IsEnabled = canConfigure && SelectedMask() != 0;
        foreach (CheckBox family in new[] { turing, ampere, ada })
        {
            family.Checked += UpdateButton;
            family.Unchecked += UpdateButton;
        }
        install.Click += async (_, _) =>
        {
            byte selected = SelectedMask();
            if (selected == 0 || operation is not null || !ReferenceEquals(activeImage, image) ||
                !CanConfigureGpu(image) || !await ConfirmRetainedVccin(image, text["GpuInstallPolicy"]))
                return;

            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.TurboBoostUnlock);
                try
                {
                    BiosImage updated = await Task.Run(() => TurboBoostUnlockImageUpdater.InstallFileAsync(
                        image.FilePath, destination, image.Sha256, token, gpuMask: selected), token);
                    ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Gpu);
                    SetNotice(GpuNoticeBar, text["Completed"], text["GpuPolicyInstalled"], InfoBarSeverity.Success);
                }
                catch (InvalidDataException error) when (error.Message == TurboCheckDriverReason.AlreadyCurrent)
                {
                    SetNotice(GpuNoticeBar, text["Completed"], text["GpuPolicyInstalled"], InfoBarSeverity.Informational);
                }
            }, UiOperationKind.InstallingTurboBoostUnlock);
        };
        tensor.Children.Add(install);
    }
}
