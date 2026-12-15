using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void AddS3ResumeSettings(BiosImage image, bool writable)
    {
        TurboS3ResumeState state = image.TurboS3Resume;
        StackPanel panel = Card(TurboSettings, text["TurboS3Title"]);
        if (state == TurboS3ResumeState.Unsupported)
        {
            panel.Children.Add(Label(text["TurboS3Requirements"]));
            return;
        }
        if (state == TurboS3ResumeState.Conflict)
        {
            panel.Children.Add(Notice(text["TurboS3Title"], text["TurboS3Conflict"], InfoBarSeverity.Warning));
            return;
        }

        bool install = state == TurboS3ResumeState.Available;
        AddRow(panel, text["Status"], text[install ? "NotInstalled" : "Installed"]);
        panel.Children.Add(Label(text["TurboS3Effect"]));
        if (TurboBoostUnlockImageUpdater.InstalledBugFivrConfigured(image) == true)
            panel.Children.Add(Notice(text["TurboS3Title"], text["TurboS3BugFivrWarning"], InfoBarSeverity.Informational));
        string action = text[install ? "TurboS3Add" : "TurboS3Remove"];
        var button = new Button { Content = action, IsEnabled = settingsPersistenceEnabled && (!install || writable) };
        button.Click += async (_, _) =>
        {
            if (!button.IsEnabled || operation is not null || !ReferenceEquals(activeImage, image) ||
                !await ConfirmUndervolt(action, text[install ? "TurboS3Warning" : "TurboS3ConfirmRemoval"]) ||
                operation is not null || !ReferenceEquals(activeImage, image)) return;
            await RunOperation(async token =>
            {
                string path = temporary.NewBiosPath(TemporaryBiosArtifact.TurboBoostUnlock);
                BiosImage updated = await Task.Run(() => TurboS3ResumeImageUpdater.SetEnabledFileAsync(
                    image.FilePath, path, image.Sha256, install, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost);
                SetNotice(TurboBoostNoticeBar, text["Completed"], text["UndervoltImageUpdated"], InfoBarSeverity.Success);
            }, UiOperationKind.InstallingTurboBoostUnlock);
        };
        panel.Children.Add(button);
        panel.Children.Add(Label(text["UndervoltManualWriteHint"]));
    }
}
