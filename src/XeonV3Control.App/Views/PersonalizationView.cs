using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowPersonalizationOverview(PersonalizationReport report)
    {
        StackPanel card = Card(Results, text["PersonalizationTitle"]);
        AddRow(card, text["PersonalizationBeeper"], StartupBeeperStatusText(report.Beeper.Status));

        var button = new Button
        {
            Content = IconText(UiGlyphs.Navigate, text["OpenPersonalization"]),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        button.Click += ShowPersonalizationPage;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text["OpenPersonalization"]);
        card.Children.Add(button);
    }

    private void ShowPersonalizationDetails(PersonalizationReport report)
    {
        ShowStartupBeeperCard(report.Beeper);
        ShowStartupLogoCard(report.Logo);
        ShowSmartFanCard(report.SmartFan);
    }

    private void ShowStartupLogoCard(StartupLogoInfo logo)
    {
        StackPanel card = Card(PersonalizationResults, text["PersonalizationLogo"]);
        AddRow(card, text["Status"], logo.Status switch
        {
            StartupLogoStatus.Present => $"{logo.Width}x{logo.Height}, {logo.BitsPerPixel} bpp",
            StartupLogoStatus.Blanked => text["PersonalizationLogoBlanked"],
            StartupLogoStatus.NotFound => text["PersonalizationNotFound"],
            _ => text["PersonalizationFeatureUnsupported"]
        });
        if (logo.Status is not (StartupLogoStatus.Present or StartupLogoStatus.Blanked))
        {
            card.Children.Add(Notice(
                text["PersonalizationUnavailableTitle"],
                text["PersonalizationLogoUnavailable"],
                InfoBarSeverity.Warning));
            return;
        }

        var scope = Label(text["PersonalizationLogoScope"]);
        scope.Opacity = UiResources.Get<double>(UiResourceKeys.LayoutSecondaryTextOpacity);
        card.Children.Add(scope);

        var replace = new Button
        {
            Content = text["PersonalizationReplaceLogo"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Tag = false
        };
        replace.Click += ChangeStartupLogo;
        var remove = new Button
        {
            Content = text["PersonalizationRemoveLogo"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Tag = true
        };
        remove.Click += ChangeStartupLogo;
        card.Children.Add(replace);
        if (logo.Status == StartupLogoStatus.Present) card.Children.Add(remove);
    }

    private async void ChangeStartupLogo(object sender, RoutedEventArgs args)
    {
        _ = args;
        if (sender is not Button { Tag: bool remove } ||
            operation is not null || activeImage is not BiosImage sourceImage)
        {
            return;
        }

        try
        {
            byte[]? replacement = null;
            if (!remove)
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                string? path = SystemFileOpenDialog.PickSingleFile(hwnd, [new("BMP image", [".bmp"])]);
                if (path is null) return;
                replacement = await File.ReadAllBytesAsync(path);
            }

            string destination = temporary.NewBiosPath(TemporaryBiosArtifact.StartupLogo);
            await RunOperation(async token =>
            {
                BiosImage updated = await Task.Run(() => remove
                    ? StartupLogoImageUpdater.RemoveAsync(sourceImage.FilePath, destination, sourceImage, token)
                    : StartupLogoImageUpdater.ReplaceAsync(sourceImage.FilePath, destination, sourceImage, replacement!, token),
                    token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Personalization);
                SetNotice(
                    PersonalizationNoticeBar,
                    text["Completed"],
                    text[remove ? "PersonalizationLogoRemovedMessage" : "PersonalizationLogoReplacedMessage"],
                    InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingLogo);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private void ShowStartupBeeperCard(StartupBeeperInfo beeper)
    {
        StackPanel card = Card(PersonalizationResults, text["PersonalizationBeeper"]);
        AddRow(card, text["Status"], StartupBeeperStatusText(beeper.Status));

        if (beeper.Status is StartupBeeperStatus.NotFound or StartupBeeperStatus.Unsupported)
        {
            card.Children.Add(Notice(
                text["PersonalizationUnavailableTitle"],
                text["PersonalizationBeeperUnavailableMessage"],
                InfoBarSeverity.Warning));
            return;
        }

        var explanation = Label(text["PersonalizationBeeperScope"]);
        explanation.Opacity = UiResources.Get<double>(UiResourceKeys.LayoutSecondaryTextOpacity);
        card.Children.Add(explanation);

        bool disable = beeper.Status == StartupBeeperStatus.Enabled;
        string caption = text[disable ? "PersonalizationDisableBeeper" : "PersonalizationEnableBeeper"];
        var button = new Button
        {
            Content = IconText(UiGlyphs.Audio, caption),
            HorizontalAlignment = HorizontalAlignment.Left,
            Tag = disable
        };
        button.Click += ChangeStartupBeeper;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, caption);
        card.Children.Add(button);
    }

    private async void ChangeStartupBeeper(object sender, RoutedEventArgs args)
    {
        _ = args;
        if (sender is not Button { Tag: bool disable } ||
            operation is not null || activeImage is not BiosImage sourceImage)
        {
            return;
        }

        // Everything up to the driver call, including temporary storage creation, may fail.
        try
        {
            string destination = temporary.NewBiosPath(disable
                ? TemporaryBiosArtifact.BeeperDisabled
                : TemporaryBiosArtifact.BeeperEnabled);
            await RunOperation(async token =>
            {
                BiosImage updated = await Task.Run(
                    () => PersonalizationImageUpdater.SetStartupBeeperDisabledAsync(
                        sourceImage.FilePath,
                        destination,
                        sourceImage,
                        disable,
                        token),
                    token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Personalization);
                SetNotice(
                    PersonalizationNoticeBar,
                    text["Completed"],
                    text[disable ? "PersonalizationBeeperDisabledMessage" : "PersonalizationBeeperEnabledMessage"],
                    InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingBeeper);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private void ShowPersonalizationPage(object sender, RoutedEventArgs e) =>
        NavigateTo(WorkspacePage.Personalization);

    private string StartupBeeperStatusText(StartupBeeperStatus status) => status switch
    {
        StartupBeeperStatus.Enabled => text["PersonalizationBeeperEnabled"],
        StartupBeeperStatus.Disabled => text["PersonalizationBeeperDisabled"],
        StartupBeeperStatus.NotFound => text["PersonalizationNotFound"],
        _ => text["PersonalizationFeatureUnsupported"]
    };
}
