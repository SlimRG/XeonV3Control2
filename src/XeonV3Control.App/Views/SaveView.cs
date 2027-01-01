using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private sealed record FlashOutcome(FirmwareFlashResult? Bios, FirmwareRegionFlashResult? Engine = null,
        string? BackupPath = null, Exception? BiosError = null, bool BiosStarted = false);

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
            Name = "SaveBiosImageButton",
            Content = text["SaveImageButton"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle)
        };
        saveButton.Click += SaveActiveImage;
        save.Children.Add(saveButton);

        StackPanel flash = Card(SaveResults, text["FlashImage"]);
        bool engineChanged = EngineRegionChanged(image);
        flash.Children.Add(Notice(string.Empty, text["FlashPowerLossWarning"], InfoBarSeverity.Warning));
        AddChangedEngineNotice(flash, image);
        var flashButton = new Button
        {
            Name = "FlashBiosButton",
            Content = text[engineChanged ? "FlashImageAndEngineButton" : "FlashImageButton"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = UiResources.Get<Style>(UiResourceKeys.SecondaryActionButtonStyle),
            IsEnabled = smokeDirectory is null
        };
        flashButton.Click += FlashActiveImage;
        flash.Children.Add(flashButton);
    }

    private async void SaveActiveImage(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (currentPage != WorkspacePage.Save || activeImage is not BiosImage image || operation is not null)
        {
            return;
        }
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            string baseName = Path.GetFileNameWithoutExtension(activeInputPath ?? image.FilePath);
            string? destination = smokeDirectory is { } smokeOutput
                ? Path.Combine(smokeOutput, "exported.bin")
                : SystemFileSaveDialog.PickFile(hwnd, baseName + "-modified.bin", text["BiosImageFilter"], ".bin");
            if (string.IsNullOrWhiteSpace(destination) || operation is not null ||
                !ReferenceEquals(activeImage, image) || currentPage != WorkspacePage.Save)
            {
                return;
            }
            if (IsSourceImagePath(image, destination))
            {
                SetNotice(SaveNoticeBar, text["Completed"], text["SaveSameFileMessage"], InfoBarSeverity.Informational);
                return;
            }
            await RunOperation(async token =>
            {
                await SaveVerifiedAsync(image, destination, token);
                SetNotice(SaveNoticeBar, text["Completed"],
                    string.Format(text.Culture, text["SaveCompletedMessage"], destination), InfoBarSeverity.Success);
            }, UiOperationKind.SavingImage);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private bool IsSourceImagePath(BiosImage image, string destination)
    {
        string full = Path.GetFullPath(destination);
        return string.Equals(full, Path.GetFullPath(image.FilePath), StringComparison.OrdinalIgnoreCase) ||
            (activeInputPath is { Length: > 0 } input &&
             string.Equals(full, Path.GetFullPath(input), StringComparison.OrdinalIgnoreCase));
    }

    private static async Task SaveVerifiedAsync(BiosImage image, string destination, CancellationToken token)
    {
        byte[] bytes = await BiosImageLoader.ReadVerifiedBytesAsync(image, token);
        string full = Path.GetFullPath(destination);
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
        if (smokeDirectory is not null || currentPage != WorkspacePage.Save ||
            activeImage is not BiosImage image || operation is not null)
        {
            return;
        }

        try
        {
            // Confirm and program the same snapshot, including the analysis of those exact bytes.
            byte[] target = await BiosImageLoader.ReadVerifiedBytesAsync(image);
            BiosImage targetImage = await Task.Run(() => BiosImageLoader.Analyze(target, image.FilePath));
            BiosImageLoader.EnsureValidBiosImage(targetImage);

            int turboCheckCopies = TurboCheckDriverImageUpdater.InstalledCopies(targetImage);
            if (turboCheckCopies > 1 ||
                (turboCheckCopies == 1 && !TurboCheckDriverImageUpdater.IsCurrentInstallation(target, targetImage)))
            {
                throw new InvalidDataException(OperationError.TurboCheckDriverUnsafeVersion);
            }

            if (operation is not null || !ReferenceEquals(activeImage, image) || currentPage != WorkspacePage.Save)
            {
                return;
            }

            bool engineChanged = EngineRegionChanged(targetImage);
            bool rs9Backup = ThrottleStopDriver.IsMachinistRs9Host();
            string flashAction = engineChanged ? "FlashImageAndEngineButton" : "FlashImageButton";
            var content = new StackPanel { Spacing = UiDesign.DialogContentSpacing };
            content.Children.Add(Label(text[engineChanged ? "FlashBothConfirmMessage" : "FlashConfirmMessage"]));
            if (rs9Backup && !engineChanged)
                content.Children.Add(Label(text["FlashRs9BackupRequired"]));
            AddRow(content, text["Path"], targetImage.FilePath);
            AddRow(content, text["Sha256"], targetImage.Sha256);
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
                PrimaryButtonText = text[flashAction],
                CloseButtonText = text["Cancel"],
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary ||
                operation is not null || !ReferenceEquals(activeImage, image) || currentPage != WorkspacePage.Save)
            {
                return;
            }

            string? engineBackupPath = null;
            if (engineChanged || rs9Backup)
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                engineBackupPath = SystemFileSaveDialog.PickFile(hwnd,
                    $"spi-backup-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bin", text["BiosImageFilter"], ".bin");
                if (string.IsNullOrWhiteSpace(engineBackupPath) || operation is not null ||
                    !ReferenceEquals(activeImage, image) || currentPage != WorkspacePage.Save)
                {
                    return;
                }
                if (IsSourceImagePath(image, engineBackupPath))
                {
                    SetNotice(SaveNoticeBar, text["Completed"], text["SaveSameFileMessage"], InfoBarSeverity.Informational);
                    return;
                }
            }

            await RunOperation(async token =>
            {
                var biosProgress = new Progress<double>(value =>
                    Progress.Value = (engineChanged ? 0.6 + 0.4 * value :
                        rs9Backup ? 0.2 + 0.8 * value : value) * UiDesign.ProgressPercentageScale);
                var engineProgress = new Progress<double>(value =>
                    Progress.Value = (0.2 + 0.4 * value) * UiDesign.ProgressPercentageScale);
                var backupProgress = new Progress<double>(value =>
                    Progress.Value = 0.2 * value * UiDesign.ProgressPercentageScale);
                FlashOutcome result = await Task.Run(async () =>
                {
                    using var gate = new Semaphore(1, 1, ApplicationIdentity.SpiReadSemaphoreName);
                    if (!gate.WaitOne(0)) throw new IOException(OperationError.SpiBusy);
                    try
                    {
                        using var driver = ThrottleStopDriver.OpenForFirmwareFlash(token, allowEngineFlash: engineChanged,
                            plannedRs9Backup: rs9Backup && engineBackupPath is not null);
                        var flasher = new X99SpiFlasher(driver);
                        if (engineBackupPath is null)
                        {
                            return new FlashOutcome(flasher.FlashBios(target, targetImage, biosProgress, token));
                        }

                        VerifiedFirmwareDump backup = await VerifiedDump.CreateAsync(
                            new X99SpiReader(driver), engineBackupPath, backupProgress, token,
                            requiredScope: FirmwareReadScope.FullSpi);
                        using FileStream backupLock = File.OpenRead(backup.Image.FilePath);
                        byte[] liveBackupBytes = await BiosImageLoader.ReadVerifiedBytesAsync(backup.Image, token);
                        if (!engineChanged)
                        {
                            driver.AllowRs9BiosFlashAfterBackup(backup);
                            return new FlashOutcome(flasher.FlashBios(target, targetImage, biosProgress, token),
                                BackupPath: backup.Image.FilePath);
                        }

                        FlashRegion? targetEngine = targetImage.Regions.SingleOrDefault(region =>
                            region.Kind == FlashRegionKind.ME && region.WithinImage &&
                            region.Offset >= 0 && region.Length > 0 && region.Offset <= target.LongLength - region.Length);
                        if (targetEngine is null || !backup.Image.Regions.Any(region =>
                                region.Kind == FlashRegionKind.ME && region.WithinImage &&
                                region.Offset == targetEngine.Offset && region.Length == targetEngine.Length))
                        {
                            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
                        }

                        flasher.CheckBiosFlash(target, targetImage, token);
                        byte[] engineBytes = target.AsSpan(
                            checked((int)targetEngine.Offset), checked((int)targetEngine.Length)).ToArray();
                        FirmwareRegionFlashResult engine = flasher.FlashEngineRegion(
                            liveBackupBytes, backup.Image, engineBytes, engineProgress, token);
                        bool biosStarted = false;
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            biosStarted = true;
                            FirmwareFlashResult bios = flasher.FlashBios(target, targetImage, biosProgress, token);
                            return new FlashOutcome(bios, engine, backup.Image.FilePath);
                        }
                        catch (Exception error)
                        {
                            return new FlashOutcome(null, engine, backup.Image.FilePath, error, biosStarted);
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, token);

                string message;
                string title;
                InfoBarSeverity severity;
                if (result.Bios is { } bios)
                {
                    message = string.Format(text.Culture, text["FlashCompletedMessage"], bios.ChangedSectors, bios.BiosSha256);
                    title = text["FlashCompletedTitle"];
                    severity = InfoBarSeverity.Success;
                }
                else
                {
                    Exception error = result.BiosError!;
                    AppLog.ReportError(error, "BIOS stage after Intel ME/SPS programming");
                    string detail = error is OperationCanceledException ? text["Cancelled"] : LocalizedErrorMessage(error);
                    string key = result.BiosStarted ? "FlashCombinedBiosUnverified" : "FlashCombinedBiosNotStarted";
                    message = string.Format(text.Culture, text[key], detail);
                    title = text["Error"];
                    severity = InfoBarSeverity.Error;
                }
                if (result.Engine is { } engine)
                {
                    message += Environment.NewLine + string.Format(text.Culture, text["FlashEngineCompletedMessage"],
                        engine.ChangedSectors, engine.RegionSha256);
                }
                if (result.BackupPath is { } backupPath)
                {
                    message += Environment.NewLine + string.Format(text.Culture,
                        text["FlashEngineBackupSavedMessage"], backupPath);
                }
                ShowOperationNotice(UiOperationKind.FlashingImage, title, message, severity);
            }, UiOperationKind.FlashingImage);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.FlashingImage, error);
        }
    }

    private bool EngineRegionChanged(BiosImage image) =>
        originalEngineReport is { RegionPresent: true, RegionSha256: string originalHash } &&
        image.IntelEngineFirmware is { RegionPresent: true, RegionSha256: string targetHash } &&
        !string.Equals(targetHash, originalHash, StringComparison.OrdinalIgnoreCase);

    private void AddChangedEngineNotice(StackPanel host, BiosImage image)
    {
        if (!EngineRegionChanged(image) || originalEngineReport is not { } original)
        {
            return;
        }

        IntelEngineFirmwareReport target = image.IntelEngineFirmware;
        string details = string.Format(text.Culture, text["FlashEngineChangedMessage"],
            $"{EngineFamilyText(original.Family)} {original.Version ?? text["NotAvailable"]}",
            $"{EngineFamilyText(target.Family)} {target.Version ?? text["NotAvailable"]}");
        host.Children.Add(Notice(text["FlashEngineChangedTitle"], details, InfoBarSeverity.Warning));
    }
}
