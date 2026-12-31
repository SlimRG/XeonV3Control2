using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowReBarDetails(BiosImage image)
    {
        ReBarReport report = ReBarImageUpdater.Inspect(image);
        StackPanel summary = Card(ReBarResults, text["ReBarInImage"]);
        if (report.BlockReason is { } blocked)
            summary.Children.Add(Notice(text["UefiDriverUpdateDispositionBlocked"], text[blocked], InfoBarSeverity.Warning));
        else if (report.Modules.Count == 0)
            summary.Children.Add(Label(text["ReBarAbsent"]));

        foreach (ReBarInstallation installed in report.Modules)
        {
            UefiDriverInfo driver = installed.Driver;
            string name = installed.Version is not null && installed.Package is { } package
                ? package.Project
                : driver.Name ?? text["UefiDriverStatusUnknown"];
            AddRow(summary, name, installed.Version ?? text["UefiDriverStatusUnknown"]);
            if (installed.Version is not null && report.BlockReason is null)
                AddRow(summary, text["Status"], text[installed.IsCurrent
                    ? "UefiDriverUpdateDispositionUpToDate" : "UefiDriverUpdateDispositionReady"]);
            var details = new StackPanel { Spacing = 4 };
            details.Children.Add(Label(string.Format(text.Culture, text["UefiDriverIdentityFormat"],
                driver.FileGuid, driver.VolumeOffset, driver.FileOffset, driver.Sha256)));
            if (driver.SecurityStatus != UefiDriverSecurityStatus.NoKnownIssues)
                details.Children.Add(Label($"{DriverStatusText(driver.SecurityStatus)}: {string.Join(", ", driver.Issues)}"));
            summary.Children.Add(new Expander
            {
                Header = text["ShowDetails"],
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = details
            });
        }

        if (report.Modules.Count != 0)
            summary.Children.Add(Label(text["ReBarRuntimeNotVerified"]));
        AddReBarSystemControls(summary, image, report);
        SetupOptionValue[] setupValues = image.FilePath is { Length: > 0 } setupPath && File.Exists(setupPath)
            ? SetupOptionReader.Read(File.ReadAllBytes(setupPath), image)
            : [];
        summary.Children.Add(setupValues.Length == 0
            ? Label(text["ReBarConfigurationNotVerified"])
            : Label(string.Join(text["InlineListSeparator"], setupValues.Select(value =>
                $"{value.Prompt} = {(value.Supported ? value.Label : text["UefiDriverStatusUnknown"])}"))));
        IReadOnlyList<string> setup = image.UefiDrivers.SetupOptions;
        summary.Children.Add(Label(setup.Count == 0
            ? text["ReBarSetupAbsent"]
            : string.Format(text.Culture, text["ReBarSetupMentions"], string.Join(", ", setup))));
        summary.Children.Add(Label(text["ReBarRequirements"]));
        foreach (ReBarPackage package in ReBarCatalog.Packages)
            AddReBarPackage(image, report, package);
        ReBarResults.Children.Add(new Expander
        {
            Header = text["ReBarLicenses"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = Label(ReBarCatalog.LicenseText())
        });
    }

    private void AddReBarPackage(BiosImage image, ReBarReport report, ReBarPackage package)
    {
        string title = $"{package.Project} · {package.Version}";
        StackPanel card = Card(ReBarResults, title);
        card.Children.Add(Label(text[package.Module == ReBarModule.ReBarUefi ? "ReBarUefiHint" : "ReBarNvHint"]));
        if (report.BlockReason is not null) return;
        if (!report.CanApply(package.Module))
        {
            card.Children.Add(Label(text["UefiDriverUpdateCurrentButton"]));
            return;
        }

        ReBarInstallation? installed = report.Modules.SingleOrDefault();
        bool update = installed?.Package == package;
        string action = text[installed is null ? "ReBarInstall" : update ? "UefiDriverUpdateButton" : "ReBarReplace"];
        var button = new Button { Content = action, HorizontalAlignment = HorizontalAlignment.Left };
        if (update) button.Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle);
        AutomationProperties.SetName(button, $"{action} · {title}");
        button.Click += async (_, _) => await UpdateReBarAsync(image, package, title, action);
        card.Children.Add(button);
    }

    private async Task UpdateReBarAsync(BiosImage image, ReBarPackage package, string title, string action)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image)) return;
        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = Label(text["ReBarConfirm"] + Environment.NewLine + Environment.NewLine + text["ReBarRequirements"]),
                PrimaryButtonText = action,
                CloseButtonText = text["Cancel"],
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary ||
                operation is not null || !ReferenceEquals(activeImage, image)) return;
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.UefiDriverUpdate);
                BiosImage updated = await Task.Run(() => ReBarImageUpdater.ApplyFileAsync(
                    image.FilePath, destination, image.Sha256, package.Module, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.ReBar);
                SetNotice(ReBarNoticeBar, text["Completed"], string.Format(text.Culture, text["ReBarDone"], title),
                    InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingUefiDriver);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.UpdatingUefiDriver, error);
        }
    }
}
