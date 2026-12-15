using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowSmartFanCard(SmartFanStatus status)
    {
        StackPanel card = Card(PersonalizationResults, text["SmartFanTitle"]);
        AddRow(card, text["Status"], status switch
        {
            SmartFanStatus.Installed => text["SmartFanInstalled"],
            SmartFanStatus.Available => text["SmartFanAvailable"],
            SmartFanStatus.Conflict => text["SmartFanConflict"],
            _ => text["SmartFanUnsupported"]
        });
        if (status is not (SmartFanStatus.Available or SmartFanStatus.Installed) ||
            activeImage is not BiosImage image) return;

        card.Children.Add(Label(text["SmartFanScope"]));
        // Graphical curve editor: start from the curve saved in this image when present.
        FanCurve curve = FanCurve.Create([new(30, 20), new(45, 35), new(60, 50), new(75, 70), new(85, 85)], 90);
        if (image.FilePath is string path && File.Exists(path))
        {
            try
            {
                if (SmartFanImageUpdater.TryReadCurve(File.ReadAllBytes(path), image, out FanCurve stored))
                    curve = stored;
            }
            catch (IOException) { }
        }
        var editor = new FanCurveEditor(curve);
        card.Children.Add(new FanCurveCanvas(editor) { Height = 160 });
        var save = new Button { Content = text["SmartFanSaveCurve"], HorizontalAlignment = HorizontalAlignment.Left };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(save, text["SmartFanSaveCurve"]);
        save.Click += async (_, _) => await SaveFanCurveAsync(image, editor);
        card.Children.Add(save);
        bool install = status == SmartFanStatus.Available;
        string action = text[install ? "SmartFanInstall" : "SmartFanRemove"];
        var button = new Button { Content = action, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(button, action);
        button.Click += async (_, _) => await ChangeSmartFanAsync(image, install);
        card.Children.Add(button);
    }

    private async Task ChangeSmartFanAsync(BiosImage image, bool install)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image)) return;
        try
        {
            if (install)
            {
                var dialog = new ContentDialog
                {
                    Title = text["SmartFanTitle"],
                    Content = Label(text["SmartFanScope"]),
                    PrimaryButtonText = text["SmartFanInstall"],
                    CloseButtonText = text["Cancel"],
                    DefaultButton = ContentDialogButton.Close
                };
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary ||
                    operation is not null || !ReferenceEquals(activeImage, image)) return;
            }

            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.UefiDriverUpdate);
                BiosImage updated = await Task.Run(() => SmartFanImageUpdater.SetInstalledAsync(
                    image.FilePath, destination, image.Sha256, install, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Personalization);
                SetNotice(PersonalizationNoticeBar, text["Completed"],
                    text[install ? "SmartFanInstalledMessage" : "SmartFanRemovedMessage"], InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingSmartFan);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.UpdatingSmartFan, error);
        }
    }

    private async Task SaveFanCurveAsync(BiosImage image, FanCurveEditor editor)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image)) return;
        try
        {
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.UefiDriverUpdate);
                BiosImage updated = await Task.Run(() => SmartFanImageUpdater.SetCurveAsync(
                    image.FilePath, destination, image.Sha256, editor.Curve, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Personalization);
                SetNotice(PersonalizationNoticeBar, text["Completed"],
                    text["SmartFanCurveSaved"], InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingSmartFan);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.UpdatingSmartFan, error);
        }
    }

    private void CheckSmartFanCard()
    {
        StackPanel card = PersonalizationResults.Children.OfType<Border>()
            .Select(border => border.Child).OfType<StackPanel>()
            .Single(panel => panel.Children.FirstOrDefault() is TextBlock title && title.Text == text["SmartFanTitle"]);
        Button? action = card.Children.OfType<Button>()
            .SingleOrDefault(button => !Equals(button.Content, text["SmartFanSaveCurve"]));
        string? caption = activeImage?.Personalization.SmartFan switch
        {
            SmartFanStatus.Available => text["SmartFanInstall"],
            SmartFanStatus.Installed => text["SmartFanRemove"],
            _ => null
        };
        if (caption is null ? action is not null :
            action is not { IsEnabled: true } || !Equals(action.Content, caption))
            throw new IOException("SmartFan action does not match the opened image.");
    }
}
