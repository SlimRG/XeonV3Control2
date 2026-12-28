using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowSaveDetails(BiosImage image)
    {
        StackPanel save = Card(SaveResults, text["SaveImage"]);
        AddRow(save, text["Sha256"], image.Sha256);
        if (activeOriginalSource == ImageSourceKind.PartialSpi)
        {
            string unavailable = string.Join(text["InlineListSeparator"], activeDumpRegions
                .Where(region => !region.Readable)
                .Select(region => text["Region" + region.Kind]));
            string details = unavailable.Length == 0
                ? text["PartialSpiWarning"]
                : string.Format(text.Culture, text["PartialSpiWarningWithRegions"], unavailable);
            save.Children.Add(Notice(text["PartialSpiTitle"], details, InfoBarSeverity.Warning));
        }
        else if (activeOriginalSource == ImageSourceKind.BiosRegion)
        {
            save.Children.Add(Notice(text["Source"], text["NoRegionsBiosRegion"], InfoBarSeverity.Informational));
        }
        save.Children.Add(Label(text["SaveImageHint"]));
        var saveButton = new Button
        {
            Content = text["SaveImageButton"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = UiResources.Get<Style>(UiResourceKeys.SecondaryActionButtonStyle)
        };
        saveButton.Click += SaveActiveImage;
        save.Children.Add(saveButton);

        StackPanel flash = Card(SaveResults, text["FlashImage"]);
        bool engineChanged = EngineRegionChanged(image);
        flash.Children.Add(Notice(string.Empty, text["FlashPowerLossWarning"], InfoBarSeverity.Warning));
        flash.Children.Add(Notice(text["BitLockerWarningTitle"], text["BitLockerWarningMessage"], InfoBarSeverity.Warning));
        AddChangedEngineNotice(flash, image);
        var flashButton = new Button
        {
            Content = text[engineChanged ? "FlashImageAndEngineButton" : "FlashImageButton"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle)
        };
        flashButton.Click += FlashActiveImage;
        flash.Children.Add(flashButton);
    }

    private async void SaveActiveImage(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (activeImage is not BiosImage image || operation is not null)
        {
            return;
        }
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            string baseName = Path.GetFileNameWithoutExtension(activeInputPath ?? image.FilePath);
            string? destination = SystemFileSaveDialog.PickFile(hwnd, baseName + "-modified.bin", text["BiosImageFilter"], ".bin");
            if (string.IsNullOrWhiteSpace(destination) || operation is not null || !ReferenceEquals(activeImage, image))
            {
                return;
            }
            await RunOperation(token => SaveVerifiedAsync(image, destination, token), UiOperationKind.SavingImage);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private async Task SaveVerifiedAsync(BiosImage image, string destination, CancellationToken token)
    {
        byte[] bytes = await BiosImageLoader.ReadVerifiedBytesAsync(image, token);
        string full = Path.GetFullPath(destination);
        if (string.Equals(full, Path.GetFullPath(image.FilePath), StringComparison.OrdinalIgnoreCase))
        {
            SetNotice(SaveNoticeBar, text["Completed"], text["SaveSameFileMessage"], InfoBarSeverity.Informational);
            return;
        }
        string partial = full + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await output.WriteAsync(bytes, token);
                await output.FlushAsync(token);
                output.Flush(true);
            }
            await using (var verify = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(verify, token));
                if (!string.Equals(hash, image.Sha256, StringComparison.Ordinal))
                {
                    throw new IOException(OperationError.OutputVerification);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, full, overwrite: true);
            SetNotice(SaveNoticeBar, text["Completed"], string.Format(text.Culture, text["SaveCompletedMessage"], full), InfoBarSeverity.Success);
        }
        finally
        {
            if (File.Exists(partial))
            {
                try { File.Delete(partial); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AppLog.Error(error); }
            }
        }
    }

    private async void FlashActiveImage(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (activeImage is not BiosImage image || operation is not null)
        {
            return;
        }

        WorkspacePage flashPage = currentPage;
        byte[] target;
        BiosImage targetImage;
        try
        {
            // Re-read and re-analyze the exact bytes that will be handed to the flasher.
            // Never trust UI state or a previous analysis as the final flash preflight.
            target = await BiosImageLoader.ReadVerifiedBytesAsync(image);
            targetImage = await Task.Run(() => BiosImageLoader.Analyze(target, image.FilePath));
            BiosImageLoader.EnsureValidBiosImage(targetImage);

            int turboCheckCopies = TurboCheckDriverImageUpdater.InstalledCopies(targetImage);
            if (turboCheckCopies > 1 ||
                (turboCheckCopies == 1 && !TurboCheckDriverImageUpdater.IsCurrentInstallation(target, targetImage)))
            {
                throw new InvalidDataException(OperationError.TurboCheckDriverUnsafeVersion);
            }
        }
        catch (Exception error)
        {
            ShowError(error);
            return;
        }

        if (operation is not null || !ReferenceEquals(activeImage, image) || currentPage != flashPage)
        {
            return;
        }

        bool engineChanged = EngineRegionChanged(targetImage);

        var content = new StackPanel { Spacing = UiDesign.DialogContentSpacing };
        content.Children.Add(new TextBlock
        {
            Text = text[engineChanged ? "FlashBothConfirmMessage" : "FlashConfirmMessage"],
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        AddRow(content, text["Path"], targetImage.FilePath);
        if (TurboBoostUnlockImageUpdater.InstalledDriverVersion(targetImage) is { Length: > 0 } unlockVersion)
        {
            AddRow(content, text["TurboBoostUnlockInstalledVariant"], unlockVersion);
        }
        AddChangedEngineNotice(content, targetImage);
        content.Children.Add(Notice(text["BitLockerWarningTitle"], text["BitLockerWarningMessage"], InfoBarSeverity.Warning));

        var dialog = new ContentDialog
        {
            Title = text["FlashConfirmTitle"],
            Content = content,
            PrimaryButtonText = text[engineChanged ? "FlashImageAndEngineButton" : "FlashImageButton"],
            CloseButtonText = text["Cancel"],
            DefaultButton = ContentDialogButton.Close
        };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary ||
            !ReferenceEquals(activeImage, image) || currentPage != flashPage)
        {
            return;
        }

        string? engineBackupPath = null;
        if (engineChanged)
        {
            try
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                engineBackupPath = SystemFileSaveDialog.PickFile(hwnd,
                    $"spi-backup-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bin",
                    text["BiosImageFilter"], ".bin");
            }
            catch (Exception error)
            {
                ShowError(error);
                return;
            }
            if (string.IsNullOrWhiteSpace(engineBackupPath) || operation is not null ||
                !ReferenceEquals(activeImage, image) || currentPage != flashPage)
            {
                return;
            }
        }

        await RunOperation(async token =>
        {
            IProgress<double> biosReporter = engineChanged
                ? new Progress<double>(value => Progress.Value = (0.6 + 0.4 * value) * UiDesign.ProgressPercentageScale)
                : new Progress<double>(value => Progress.Value = value * UiDesign.ProgressPercentageScale);
            IProgress<double> engineReporter = new Progress<double>(value =>
                Progress.Value = (0.2 + 0.4 * value) * UiDesign.ProgressPercentageScale);
            IProgress<double> backupReporter = new Progress<double>(value =>
                Progress.Value = 0.2 * value * UiDesign.ProgressPercentageScale);
            var result = await Task.Run(async () =>
            {
                using var gate = new Semaphore(1, 1, ApplicationIdentity.SpiReadSemaphoreName);
                if (!gate.WaitOne(0)) throw new IOException(OperationError.SpiBusy);
                try
                {
                    using var driver = ThrottleStopDriver.Open(cancellationToken: token);
                    var flasher = new X99SpiFlasher(driver);
                    FirmwareRegionFlashResult? engineResult = null;
                    string? backupPath = null;
                    if (engineChanged)
                    {
                        if (string.IsNullOrWhiteSpace(engineBackupPath))
                        {
                            throw new InvalidDataException(OperationError.IntelMeRegionInvalid);
                        }
                        VerifiedFirmwareDump backup = await VerifiedDump.CreateAsync(
                            new X99SpiReader(driver), engineBackupPath, backupReporter, token,
                            requiredScope: FirmwareReadScope.FullSpi);
                        using FileStream backupLock = File.OpenRead(backup.Image.FilePath);
                        byte[] liveBackupBytes = await BiosImageLoader.ReadVerifiedBytesAsync(backup.Image, token);
                        FlashRegion? engineRegion = targetImage.Regions.SingleOrDefault(region =>
                            region.Kind == FlashRegionKind.ME && region.WithinImage &&
                            region.Offset >= 0 && region.Length > 0 &&
                            region.Offset + region.Length <= target.LongLength);
                        if (engineRegion is null)
                        {
                            throw new InvalidDataException(OperationError.IntelMeRegionInvalid);
                        }
                        byte[] targetEngine = target.AsSpan(
                            checked((int)engineRegion.Offset), checked((int)engineRegion.Length)).ToArray();
                        // FlashEngineRegion uses the first two arguments as the live/source image
                        // whose Engine region must match hardware before the desired payload is written.
                        engineResult = flasher.FlashEngineRegion(liveBackupBytes, backup.Image, targetEngine,
                            engineReporter, token);
                        backupPath = backup.Image.FilePath;
                        token.ThrowIfCancellationRequested();
                    }
                    FirmwareFlashResult biosResult = flasher.FlashBios(target, targetImage, biosReporter, token);
                    return (Bios: biosResult, Engine: engineResult, BackupPath: backupPath);
                }
                finally { gate.Release(); }
            }, token);
            string completion = string.Format(text.Culture, text["FlashCompletedMessage"],
                result.Bios.ChangedSectors, result.Bios.BiosSha256);
            if (result.Engine is { } engine)
            {
                completion += Environment.NewLine + string.Format(text.Culture,
                    text["FlashEngineCompletedMessage"], engine.ChangedSectors, engine.RegionSha256);
            }
            if (result.BackupPath is { Length: > 0 } backupPath)
            {
                completion += Environment.NewLine + string.Format(text.Culture,
                    text["FlashEngineBackupSavedMessage"], backupPath);
            }
            ShowOperationNotice(UiOperationKind.FlashingImage, text["FlashCompletedTitle"],
                completion, InfoBarSeverity.Success);
        }, UiOperationKind.FlashingImage);
    }

    private bool EngineRegionChanged(BiosImage image)
    {
        IntelEngineFirmwareReport target = image.IntelEngineFirmware;
        return originalEngineReport is { RegionPresent: true, RegionSha256: string originalHash } original &&
            target is { RegionPresent: true, RegionSha256: string targetHash } &&
            !string.Equals(targetHash, originalHash, StringComparison.OrdinalIgnoreCase);
    }

    private bool AddChangedEngineNotice(StackPanel host, BiosImage image)
    {
        IntelEngineFirmwareReport target = image.IntelEngineFirmware;
        if (!EngineRegionChanged(image) ||
            originalEngineReport is not { } original)
        {
            return false;
        }

        string details = string.Format(text.Culture, text["FlashEngineChangedMessage"],
            $"{EngineFamilyText(original.Family)} {original.Version ?? text["NotAvailable"]}",
            $"{EngineFamilyText(target.Family)} {target.Version ?? text["NotAvailable"]}");
        host.Children.Add(Notice(text["FlashEngineChangedTitle"], details, InfoBarSeverity.Warning));
        return true;
    }
}
