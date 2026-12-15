using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private bool HasUsableIntelEngineRegion()
    {
        if (activeImage is not BiosImage image || activeSource is null)
        {
            return false;
        }

        FlashRegion? engine = image.Regions.SingleOrDefault(region =>
            region.Kind == FlashRegionKind.ME && region.WithinImage && region.Offset >= 0 && region.Length > 0);
        if (engine is null || !image.IntelEngineFirmware.RegionPresent)
        {
            return false;
        }

        // Preserve the hardware-dump provenance across UpdatedImage mutations.  ShowImage()
        // intentionally carries activeDumpRegions forward when an in-memory BIOS edit is
        // produced, so an unreadable ME region must stay unusable even after the source enum
        // changes from PartialSpi to UpdatedImage.  Otherwise the all-FF placeholder could
        // accidentally be exposed as a real Engine payload.
        if (activeDumpRegions.Count > 0)
        {
            FirmwareRegionReadStatus? status = activeDumpRegions.LastOrDefault(region => region.Kind == FlashRegionKind.ME);
            return status is not null && status.Readable;
        }

        // A direct file has no live-read provenance.  Its Engine region is usable only because
        // BiosImageLoader proved that the mapped region is actually contained in the file.
        return activeSource == ImageSourceKind.File || activeSource == ImageSourceKind.UpdatedImage;
    }

    private void RenderIntelMePage()
    {
        IntelMeResults.Children.Clear();
        IntelMeNoticeBar.IsOpen = false;
        if (!HasUsableIntelEngineRegion() || activeImage is not BiosImage image)
        {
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

        ShowIntelEngineRepairCard(IntelMeResults);
    }

    private void ShowIntelEngineRepairCard(StackPanel host)
    {
        StackPanel card = Card(host, text["IntelMeRepairTitle"]);
        card.Children.Add(Notice(
            text["TpmBiosRepairFullImageWarningTitle"],
            text["TpmBiosRepairFullImageWarningMessage"],
            InfoBarSeverity.Warning));

        var profileSelector = new ComboBox
        {
            Header = text["TpmBiosRepairEngineProfile"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = intelEngineRepairProfile == TpmBiosRepairEngineProfile.X10Sps31323 ? 0 : 1
        };
        profileSelector.Items.Add(new ComboBoxItem { Content = text["TpmBiosRepairProfileX10"] });
        profileSelector.Items.Add(new ComboBoxItem { Content = text["TpmBiosRepairProfileMe9"] });
        profileSelector.SelectionChanged += IntelEngineRepairProfileChanged;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(profileSelector, text["TpmBiosRepairEngineProfile"]);
        card.Children.Add(profileSelector);

        if (intelEngineRepairProfile == TpmBiosRepairEngineProfile.HuananzhiF8dMe91401000)
        {
            AddRow(card, text["TpmBiosRepairMe9DonorFile"],
                intelMe9RepairDonor?.SourceImagePath is string path
                    ? Path.GetFileName(path)
                    : text["TpmBiosRepairMe9DonorNotSelected"]);
            var selectMe9 = new Button
            {
                Content = text["TpmBiosRepairSelectMe9Donor"],
                HorizontalAlignment = HorizontalAlignment.Left
            };
            selectMe9.Click += SelectIntelMe9RepairDonor;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(selectMe9, text["TpmBiosRepairSelectMe9Donor"]);
            card.Children.Add(selectMe9);
            card.Children.Add(Label(text["TpmBiosRepairMe9RepositoryHint"]));
        }

        if (activeImage is not BiosImage image || string.IsNullOrWhiteSpace(image.FilePath) || !File.Exists(image.FilePath))
        {
            card.Children.Add(Label(text["TpmBiosRepairPlanUnavailable"]));
            return;
        }

        TpmBiosRepairEngineDonor? donor = SelectedIntelEngineRepairDonor();
        if (donor is null)
        {
            card.Children.Add(Notice(
                text["TpmBiosRepairBlockedTitle"],
                text["TpmBiosRepairMe9DonorRequired"],
                InfoBarSeverity.Warning));
            return;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(image.FilePath);
            TpmBiosRepairPlan plan = TpmBiosRepairPlanner.Plan(bytes, image, donor);
            AddRow(card, text["TpmBiosRepairDonor"], plan.DonorName);
            AddRow(card, text["TpmBiosRepairCurrentEngine"], plan.SourceEngineVersion ?? text["NotAvailable"]);
            AddRow(card, text["TpmBiosRepairTargetEngine"],
                $"{EngineFamilyText(plan.DonorEngineFamily)} {plan.DonorEngineVersion}");
            AddRow(card, text["TpmBiosRepairDonorEngineSha256"], plan.DonorEngineSha256);
            AddRow(card, text["TpmBiosRepairEngineAction"],
                text[plan.EngineReplacementRequired ? "TpmBiosRepairEngineReplace" : "TpmBiosRepairEngineKeep"]);
            AddRow(card, text["TpmBiosRepairModules"],
                $"{text["TpmBiosRepairModuleHealthy"]}: {plan.HealthyModuleCount}; " +
                $"{text["TpmBiosRepairModuleReplacement"]}: {plan.ReplacementModuleCount}; " +
                $"{text["TpmBiosRepairModuleProblem"]}: {plan.ProblemModuleCount}");

            foreach (TpmBiosRepairModulePlan module in plan.Modules.Where(module =>
                         module.Disposition != TpmBiosRepairModuleDisposition.Healthy))
            {
                AddRow(card, module.Name, text["TpmBiosRepairModuleDisposition" + module.Disposition]);
            }


            if (plan.Disposition == TpmBiosRepairDisposition.Current)
            {
                card.Children.Add(Notice(text["Completed"], text["TpmBiosRepairAlreadyCurrent"], InfoBarSeverity.Success));
                card.Children.Add(Notice(
                    text["TpmBiosRepairEngineFlashWarningTitle"],
                    text["TpmBiosRepairEngineFlashWarningMessage"],
                    InfoBarSeverity.Warning));

                var flashEngine = new Button
                {
                    Content = text["TpmBiosRepairFlashEngine"],
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                flashEngine.Click += FlashIntelEngine;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                    flashEngine, text["TpmBiosRepairFlashEngine"]);
                card.Children.Add(flashEngine);
                return;
            }
            if (!plan.CanApply)
            {
                string reason = text.Keys.Contains(plan.Reason) ? text[plan.Reason] : text["TpmBiosRepairPlanUnavailable"];
                card.Children.Add(Notice(text["TpmBiosRepairBlockedTitle"], reason, InfoBarSeverity.Warning));
            }

            var repair = new Button
            {
                Content = text["TpmBiosRepairPrepare"],
                HorizontalAlignment = HorizontalAlignment.Left,
                IsEnabled = plan.CanApply
            };
            repair.Click += PrepareIntelEngineRepairImage;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(repair, text["TpmBiosRepairPrepare"]);
            card.Children.Add(repair);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppLog.Error(error);
            string message = text.Keys.Contains(error.Message) ? text[error.Message] : text["TpmBiosRepairPlanUnavailable"];
            card.Children.Add(Notice(text["TpmBiosRepairBlockedTitle"], message, InfoBarSeverity.Warning));
        }
    }

    private TpmBiosRepairEngineDonor? SelectedIntelEngineRepairDonor() =>
        intelEngineRepairProfile switch
        {
            TpmBiosRepairEngineProfile.X10Sps31323 => TpmBiosRepairEngineProfiles.GetX10(),
            TpmBiosRepairEngineProfile.HuananzhiF8dMe91401000 => intelMe9RepairDonor,
            _ => null
        };

    private string EngineFamilyText(IntelEngineFirmwareFamily family) => family switch
    {
        IntelEngineFirmwareFamily.ServerPlatformServices => "SPS",
        IntelEngineFirmwareFamily.ManagementEngine => "ME",
        _ => text["NotAvailable"]
    };

    private void IntelEngineRepairProfileChanged(object sender, SelectionChangedEventArgs args)
    {
        _ = args;
        if (sender is not ComboBox selector || selector.SelectedIndex < 0)
        {
            return;
        }
        TpmBiosRepairEngineProfile next = selector.SelectedIndex == 0
            ? TpmBiosRepairEngineProfile.X10Sps31323
            : TpmBiosRepairEngineProfile.HuananzhiF8dMe91401000;
        if (next == intelEngineRepairProfile)
        {
            return;
        }
        intelEngineRepairProfile = next;
        RenderActiveImageViews();
    }

    private async void SelectIntelMe9RepairDonor(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (operation is not null)
        {
            return;
        }
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            string? path = SystemFileOpenDialog.PickSingleFile(hwnd,
            [
                new SystemFileOpenDialog.Filter(
                    text["TpmBiosRepairMe9DonorFile"],
                    [".bin", ".rom", ".fd"])
            ]);
            if (path is null)
            {
                return;
            }

            await RunOperation(async token =>
            {
                TpmBiosRepairEngineDonor donor = await Task.Run(
                    () => TpmBiosRepairEngineProfiles.LoadConfiguredMe9FullImageAsync(path, token), token);
                intelMe9RepairDonor = donor;
                RenderActiveImageViews();
                SetNotice(
                    IntelMeNoticeBar,
                    text["Completed"],
                    string.Format(text.Culture, text["TpmBiosRepairMe9DonorReadyMessage"], donor.Version, donor.Sha256),
                    InfoBarSeverity.Success);
            }, UiOperationKind.LoadingIntelEngineDonor);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private async void PrepareIntelEngineRepairImage(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (operation is not null || activeImage is not BiosImage sourceImage)
        {
            return;
        }
        // Donor selection and the operation start may fail before RunOperation is entered.
        try
        {
            TpmBiosRepairEngineDonor? donor = SelectedIntelEngineRepairDonor();
            if (donor is null)
            {
                SetNotice(IntelMeNoticeBar, text["TpmBiosRepairBlockedTitle"], text["TpmBiosRepairMe9DonorRequired"], InfoBarSeverity.Warning);
                return;
            }

            await RunOperation(async token =>
            {
                byte[] bytes = await BiosImageLoader.ReadVerifiedBytesAsync(sourceImage, token);
                TpmBiosRepairPlan plan = await Task.Run(() => TpmBiosRepairPlanner.Plan(bytes, sourceImage, donor, token), token);
                if (!plan.CanApply)
                {
                    throw new InvalidDataException(plan.Reason);
                }

                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.TpmBiosRepair);
                BiosImage updated = await TpmBiosRepairImageUpdater.ApplyFileAsync(sourceImage.FilePath, destination, plan, donor, token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.IntelMe);
                SetNotice(IntelMeNoticeBar, text["Completed"], text["TpmBiosRepairCompletedMessage"], InfoBarSeverity.Success);
            }, UiOperationKind.PreparingIntelEngineImage);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private async void FlashIntelEngine(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (operation is not null || activeImage is not BiosImage image)
        {
            return;
        }
        WorkspacePage flashPage = currentPage;
        TpmBiosRepairEngineDonor? donor;
        ContentDialogResult choice = ContentDialogResult.None;
        // Donor selection and the confirmation dialog may fail before RunOperation is entered.
        try
        {
            donor = SelectedIntelEngineRepairDonor();
            if (donor is not null)
            {
                var dialog = new ContentDialog
                {
                    Title = text["TpmBiosRepairEngineFlashConfirmTitle"],
                    Content = new TextBlock
                    {
                        Text = text["TpmBiosRepairEngineFlashConfirmMessage"],
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    },
                    PrimaryButtonText = text["TpmBiosRepairFlashEngine"],
                    CloseButtonText = text["Cancel"],
                    DefaultButton = ContentDialogButton.Close
                };
                choice = await ShowDialogAsync(dialog);
                if (choice == ContentDialogResult.Primary &&
                    (operation is not null || currentPage != flashPage || !ReferenceEquals(activeImage, image) ||
                        !ReferenceEquals(SelectedIntelEngineRepairDonor(), donor)))
                {
                    return;
                }
            }
        }
        catch (Exception error)
        {
            ShowError(error);
            return;
        }
        if (donor is null)
        {
            SetNotice(IntelMeNoticeBar, text["TpmBiosRepairBlockedTitle"], text["TpmBiosRepairMe9DonorRequired"], InfoBarSeverity.Warning);
            return;
        }
        if (choice != ContentDialogResult.Primary)
        {
            return;
        }

        await RunOperation(async token =>
        {
            byte[] target = await BiosImageLoader.ReadVerifiedBytesAsync(image, token);

            TpmBiosRepairPlan plan = await Task.Run(
                () => TpmBiosRepairPlanner.Plan(target, image, donor, token), token);
            if (plan.Disposition != TpmBiosRepairDisposition.Current)
            {
                throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
            }

            var reporter = new Progress<double>(
                value => Progress.Value = value * UiDesign.ProgressPercentageScale);
            FirmwareRegionFlashResult flash = await Task.Run(() =>
            {
                using var gate = new Semaphore(1, 1, ApplicationIdentity.SpiReadSemaphoreName);
                if (!gate.WaitOne(0))
                {
                    throw new IOException(OperationError.SpiBusy);
                }

                try
                {
                    using var driver = ThrottleStopDriver.Open(cancellationToken: token);
                    return new X99SpiFlasher(driver).FlashEngine(target, image, plan, donor, reporter, token);
                }
                finally
                {
                    gate.Release();
                }
            }, token);

            SetNotice(
                IntelMeNoticeBar,
                text["Completed"],
                string.Format(
                    text.Culture,
                    text["TpmBiosRepairEngineFlashCompletedMessage"],
                    flash.ChangedSectors,
                    flash.RegionSha256),
                InfoBarSeverity.Success);
        }, UiOperationKind.FlashingIntelEngine);
    }

}
