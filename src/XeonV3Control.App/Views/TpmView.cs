using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowTpmOverview(TpmFirmwareReport report)
    {
        StackPanel card = Card(Results, text["TpmOverview"]);
        AddRow(card, text["TpmFirmwareStatus"], TpmFirmwareStatusText(report.Status));
        var button = new Button
        {
            Content = IconText(UiGlyphs.Navigate, text["OpenTpm"]),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        button.Click += (_, _) => NavigateTo(WorkspacePage.Tpm);
        AutomationProperties.SetName(button, text["OpenTpm"]);
        card.Children.Add(button);
    }

    private void ShowTpmDetails(TpmFirmwareReport report)
    {
        TpmResults.Children.Clear();
        StackPanel firmware = Card(TpmResults, text["TpmFirmwareInfo"]);
        AddRow(firmware, text["TpmFirmwareStatus"], TpmFirmwareStatusText(report.Status));
        AddRow(firmware, text["TpmTransport"], report.Descriptor.Transport switch
        {
            TpmTransportHint.Lpc => "LPC",
            TpmTransportHint.Spi => "SPI",
            _ => text["NotAvailable"]
        });

        StackPanel instructions = Card(TpmResults, text["TpmAh52Title"]);
        instructions.Children.Add(Label(text["TpmAh52Prerequisite"]));
        instructions.Children.Add(Label(text["TpmAh52Instructions"]));

        ShowIntelEngineRepairCard(TpmResults);
    }

    private string TpmFirmwareStatusText(TpmFirmwareSupportStatus status) => text["TpmFirmwareStatus" + status];

    private void ShowIntelEngineRepairCard(StackPanel host)
    {
        StackPanel card = Card(host, text["TpmBiosRepairTitle"]);
        card.Children.Add(Notice(
            text["TpmBiosRepairFullImageWarningTitle"],
            text["TpmBiosRepairFullImageWarningMessage"],
            InfoBarSeverity.Warning));

        if (!HasUsableIntelEngineRegion())
        {
            card.Children.Add(Notice(
                text["TpmBiosRepairBlockedTitle"],
                text["TpmBiosRepairEngineRegionUnavailable"],
                InfoBarSeverity.Warning));
            return;
        }

        var profileSelector = new ComboBox
        {
            Header = text["TpmBiosRepairEngineProfile"],
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        profileSelector.Items.Add(new ComboBoxItem { Content = text["TpmBiosRepairProfileX10"] });
        profileSelector.Items.Add(new ComboBoxItem { Content = text["TpmBiosRepairProfileMe9"] });
        profileSelector.SelectedIndex = intelEngineRepairProfile == TpmBiosRepairEngineProfile.X10Sps31323 ? 0 : 1;
        profileSelector.SelectionChanged += IntelEngineRepairProfileChanged;
        AutomationProperties.SetName(profileSelector, text["TpmBiosRepairEngineProfile"]);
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
            AutomationProperties.SetName(selectMe9, text["TpmBiosRepairSelectMe9Donor"]);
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
                AutomationProperties.SetName(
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
            AutomationProperties.SetName(repair, text["TpmBiosRepairPrepare"]);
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
                    TpmNoticeBar,
                    text["Completed"],
                    string.Format(text.Culture, text["TpmBiosRepairMe9DonorReadyMessage"], donor.Version, donor.Sha256),
                    InfoBarSeverity.Success);
            }, UiOperationKind.LoadingIntelEngineDonor);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.LoadingIntelEngineDonor, error);
        }
    }

    private async void PrepareIntelEngineRepairImage(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (operation is not null || !HasUsableIntelEngineRegion() || activeImage is not BiosImage sourceImage)
        {
            return;
        }
        // Donor selection and the operation start may fail before RunOperation is entered.
        try
        {
            TpmBiosRepairEngineDonor? donor = SelectedIntelEngineRepairDonor();
            if (donor is null)
            {
                SetNotice(TpmNoticeBar, text["TpmBiosRepairBlockedTitle"], text["TpmBiosRepairMe9DonorRequired"], InfoBarSeverity.Warning);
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
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Tpm);
                SetNotice(TpmNoticeBar, text["Completed"], text["TpmBiosRepairCompletedMessage"], InfoBarSeverity.Success);
            }, UiOperationKind.PreparingIntelEngineImage);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.PreparingIntelEngineImage, error);
        }
    }

    private async void FlashIntelEngine(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (operation is not null || !HasUsableIntelEngineRegion() || activeImage is not BiosImage image)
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
            ShowOperationError(UiOperationKind.FlashingIntelEngine, error);
            return;
        }
        if (donor is null)
        {
            SetNotice(TpmNoticeBar, text["TpmBiosRepairBlockedTitle"], text["TpmBiosRepairMe9DonorRequired"], InfoBarSeverity.Warning);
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
                TpmNoticeBar,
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
