using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32;
using Windows.Graphics.Imaging;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowPersonalizationOverview(PersonalizationReport report, Panel host)
    {
        StackPanel card = Card(host, text["PersonalizationTitle"]);
        AddRow(card, text["PersonalizationBeeper"], StartupBeeperStatusText(report.Beeper.Status));
        AddRow(card, text["PersonalizationLogo"], StartupLogoStatusText(report.Logo));
        AddRow(card, text["SmartFanTitle"], SmartFanStatusText(report.SmartFan));

        var button = new Button
        {
            Content = OverviewActionContent(text["OpenPersonalization"]),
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

    private string StartupLogoStatusText(StartupLogoInfo logo) => logo.Status switch
    {
        StartupLogoStatus.Present => $"{logo.Width}x{logo.Height}, {logo.BitsPerPixel} bpp",
        StartupLogoStatus.Blanked => text["PersonalizationLogoBlanked"],
        StartupLogoStatus.NotFound => text["PersonalizationNotFound"],
        _ => text["PersonalizationFeatureUnsupported"]
    };

    private void ShowStartupLogoCard(StartupLogoInfo logo)
    {
        int revision = ++startupLogoPreviewRevision;
        StackPanel card = Card(PersonalizationResults, text["PersonalizationLogo"]);
        AddRow(card, text["Status"], StartupLogoStatusText(logo));
        if (logo.Status is not (StartupLogoStatus.Present or StartupLogoStatus.Blanked))
        {
            card.Children.Add(Notice(
                text["PersonalizationUnavailableTitle"],
                text["PersonalizationLogoUnavailable"],
                InfoBarSeverity.Warning));
            return;
        }

        var preview = new Border
        {
            Name = "PersonalizationLogoPreview",
            Background = new SolidColorBrush(Colors.Black),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 180,
            MinHeight = 72,
            Child = new Image
            {
                Name = "PersonalizationLogoPreviewImage",
                MaxHeight = 180,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left
            }
        };
        card.Children.Add(preview);
        if (logo.Status == StartupLogoStatus.Present && activeImage is BiosImage previewImage)
        {
            _ = LoadStartupLogoPreviewAsync(preview, previewImage, revision);
        }
        else
        {
            ((Image)preview.Child).Source = null;
        }

        var scope = Label(text["PersonalizationLogoScope"]);
        scope.Opacity = UiResources.Get<double>(UiResourceKeys.LayoutSecondaryTextOpacity);
        card.Children.Add(scope);

        var fromFile = new Button
        {
            Content = text["PersonalizationInstallLogoFromFile"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Tag = "file"
        };
        fromFile.Click += ChangeStartupLogo;
        var fromOs = new Button
        {
            Content = text["PersonalizationInstallLogoFromOs"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Tag = "os"
        };
        fromOs.Click += ChangeStartupLogo;
        var remove = new Button
        {
            Content = text["PersonalizationRemoveLogo"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Tag = "remove"
        };
        remove.Click += ChangeStartupLogo;
        card.Children.Add(fromFile);
        card.Children.Add(fromOs);
        if (logo.Status == StartupLogoStatus.Present) card.Children.Add(remove);
    }

    private static string? FindConfiguredOemLogoPath()
    {
        string? configured = null;
        try
        {
            const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\OEMInformation";
            configured = Registry.GetValue($"HKEY_LOCAL_MACHINE\\{key}", "Logo", null) as string;
            if (string.IsNullOrWhiteSpace(configured))
                configured = Registry.GetValue($"HKEY_LOCAL_MACHINE\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\OEMInformation",
                    "Logo", null) as string;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            AppLog.Error(error);
        }
        return OsLogoLocator.FindConfigured(configured);
    }

    private async Task LoadStartupLogoPreviewAsync(Border preview, BiosImage source, int revision)
    {
        try
        {
            byte[] bmp = await StartupLogoImageUpdater.ReadAsync(source);
            if (revision != startupLogoPreviewRevision || !ReferenceEquals(activeImage, source))
                return;
            using var memory = new MemoryStream(bmp);
            using var stream = memory.AsRandomAccessStream();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (revision != startupLogoPreviewRevision || !ReferenceEquals(activeImage, source))
                return;
            if (preview.Child is Image image) image.Source = bitmap;
        }
        catch (Exception error)
        {
            AppLog.Error(error);
        }
    }

    private async void ChangeStartupLogo(object sender, RoutedEventArgs args)
    {
        _ = args;
        if (sender is not Button { Tag: string action } ||
            action is not ("file" or "os" or "remove") ||
            operation is not null || activeImage is not BiosImage sourceImage)
        {
            return;
        }

        string? efiTempDirectory = null;
        try
        {
            byte[]? replacement = null;
            if (action != "remove")
            {
                string? path;
                if (action == "os")
                {
                    efiTempDirectory = Path.Combine(Path.GetTempPath(),
                        "XeonV3Control2-efi-logo-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(efiTempDirectory);
                    string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    path = await Task.Run(() => WindowsEfiLogoExtractor.TryExtract(
                        windowsDirectory, efiTempDirectory, out string? extracted) ? extracted : null);
                    path ??= FindConfiguredOemLogoPath();
                    if (path is null)
                    {
                        SetNotice(PersonalizationNoticeBar, text["PersonalizationUnavailableTitle"],
                            text["PersonalizationOsLogoUnavailable"], InfoBarSeverity.Warning);
                        return;
                    }
                }
                else
                {
                    nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                    path = SystemFileOpenDialog.PickSingleFile(hwnd,
                        [new(text["PersonalizationLogoFileFilter"],
                            [".bmp", ".png", ".jpg", ".jpeg", ".gif", ".tif", ".tiff"])]);
                    if (path is null) return;
                }
                StartupLogoInfo target = sourceImage.Personalization.Logo;
                using Stream file = File.OpenRead(path);
                using var stream = file.AsRandomAccessStream();
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
                if (decoder.PixelWidth > int.MaxValue || decoder.PixelHeight > int.MaxValue)
                    throw new InvalidDataException(OperationError.PersonalizationInvalidLogo);
                (int width, int height) = StartupLogoBitmap.Fit((int)decoder.PixelWidth,
                    (int)decoder.PixelHeight, target);
                var transform = new BitmapTransform
                {
                    ScaledWidth = (uint)width,
                    ScaledHeight = (uint)height,
                    InterpolationMode = BitmapInterpolationMode.Fant
                };
                PixelDataProvider pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage);
                replacement = pixels.DetachPixelData();
                int pixelWidth = width, pixelHeight = height;
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.StartupLogo);
                await RunOperation(async token =>
                {
                    BiosImage updated = await Task.Run(() => StartupLogoImageUpdater.ReplacePixelsAsync(
                        sourceImage.FilePath, destination, sourceImage, replacement, pixelWidth, pixelHeight, token), token);
                    ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Personalization);
                    SetNotice(
                        PersonalizationNoticeBar,
                        text["Completed"],
                        text["PersonalizationLogoReplacedMessage"],
                        InfoBarSeverity.Success);
                }, UiOperationKind.UpdatingLogo);
                return;
            }

            string logoDestination = temporary.NewBiosPath(TemporaryBiosArtifact.StartupLogo);
            await RunOperation(async token =>
            {
                BiosImage updated = await Task.Run(() => StartupLogoImageUpdater.RemoveAsync(
                    sourceImage.FilePath, logoDestination, sourceImage, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Personalization);
                SetNotice(
                    PersonalizationNoticeBar,
                    text["Completed"],
                    text["PersonalizationLogoRemovedMessage"],
                    InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingLogo);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
        finally
        {
            if (efiTempDirectory is not null)
            {
                try { Directory.Delete(efiTempDirectory, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    AppLog.Error(error);
                }
            }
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
