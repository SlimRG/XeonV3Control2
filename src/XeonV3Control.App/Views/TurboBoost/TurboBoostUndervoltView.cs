using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private bool manualOffsetsChanged;
    private TurboBootAppearance bootAppearance;
    private bool manualPowerCut;
    private double manualCore, manualCache, manualSa;
    private CpuStateSnapshot? latestCpuState, preSleepCpuState;
    private Action? refreshCpuStateReadings;
    private bool systemSuspending;
    private uint completedSleepCycles;

    private sealed record CpuStateSnapshot(DateTimeOffset Captured, uint SleepCycle, UndervoltSearch.CpuReading[] Readings)
    {
        public bool IsComplete => Readings.Length > 0 && Readings.All(r =>
            r.Ratios.HasValue && r.CoreMv.HasValue && r.CacheMv.HasValue && r.SaMv.HasValue);
    }

    private void ShowTurboBoostUndervolt()
    {
        BiosImage image = activeImage ?? throw new InvalidOperationException(OperationError.ImageUnavailable);
        manualPowerCut = TurboBoostUnlockImageUpdater.InstalledBugFivrConfigured(image) == true;
        bootAppearance = TurboBoostUnlockImageUpdater.InstalledBootAppearance(image) ?? TurboBootAppearance.Default;
        manualCore = manualCache = manualSa = 0;
        manualOffsetsChanged = false;
        if (TurboBoostUnlockImageUpdater.InstalledUndervolt(image) is { Enabled: true } profile &&
            HasCommonOffsets(profile))
        {
            manualCore = profile.P0.CoreMv;
            manualCache = profile.P0.CacheMv;
            manualSa = profile.P0.SaMv;
        }
        RenderTurboBoostUndervolt(image);
    }

    private static bool HasCommonOffsets(UndervoltProfile profile) =>
        Enumerable.Range(0, profile.Count).All(i =>
            profile.Entry(i).CoreMv == profile.P0.CoreMv && profile.Entry(i).CacheMv == profile.P0.CacheMv &&
            profile.Entry(i).SaMv == profile.P0.SaMv);

    private void AddImageProfile(StackPanel panel, BiosImage image, bool showHelp = false)
    {
        UndervoltProfile? installed = TurboBoostUnlockImageUpdater.InstalledUndervolt(image);
        int installedCopies = TurboBoostUnlockImageUpdater.InstalledUnlockCopies(image);
        string imageOffsets = installed switch
        {
            { Enabled: true } profile => FormatUndervolt(profile),
            { Enabled: false } => text["UndervoltImageNoOffsets"],
            _ => text[installedCopies == 0 ? "NotInstalled" : "UefiDriverStatusUnknown"]
        };
        string bugFivrState = TurboBoostUnlockImageUpdater.InstalledBugFivrConfigured(image) switch
        {
            true => "Yes",
            false => "No",
            null => installedCopies == 0 ? "NotInstalled" : "UefiDriverStatusUnknown"
        };
        if (showHelp)
        {
            AddRowWithHelp(panel, text["TurboOffsets"], imageOffsets, text["TurboBoostUndervoltHelp"]);
            AddRowWithHelp(panel, text["UndervoltBugFivrInImage"], text[bugFivrState], text["TurboBoostFivrHelp"]);
        }
        else
        {
            AddRow(panel, text["TurboOffsets"], imageOffsets);
            AddRow(panel, text["UndervoltBugFivrInImage"], text[bugFivrState]);
        }
        if (TurboBoostUnlockImageUpdater.InstalledVccin(image).HasValue)
            panel.Children.Add(Label(text["UndervoltPowerCutWarning"]));
    }

    private void RenderTurboBoostUndervolt(BiosImage image)
    {
        TurboSettings.Children.Clear();
        ShowTurboPowerLimits(image);
        StackPanel profile = Card(TurboSettings, text["UndervoltInstalled"]);
        AddImageProfile(profile, image);
        UndervoltProfile? installed = TurboBoostUnlockImageUpdater.InstalledUndervolt(image);
        if (installed is { Enabled: true } actual && !HasCommonOffsets(actual))
            profile.Children.Add(Label(text["TurboKeepPerCpu"]));
        StackPanel manual = Card(TurboSettings, text["UndervoltManualTitle"]);
        string? writeBlockedReason = null;
        if (TurboBoostUnlockImageUpdater.HasModuleConflict(image))
            writeBlockedReason = TurboBoostUnlockImageUpdater.ModuleConflict;
        else if (!TurboBoostSetupImageUpdater.IsPrepared(image))
            writeBlockedReason = TurboBoostUnlockImageUpdater.PreparationRequired;
        AddManualUndervolt(manual, image, writeBlockedReason);

        UndervoltSearchResult? result = null;
        if (settingsPersistenceEnabled)
        {
            try { result = UndervoltSearch.Result; }
            catch (Exception error)
            {
                AppLog.Error(error);
                TurboSettings.Children.Add(Notice(text["UndervoltResult"], error.Message, InfoBarSeverity.Error));
            }
        }
        bool prepared = writeBlockedReason is null;
        if (result is { Profile.IsValid: true, Profile.Enabled: true } saved)
        {
            StackPanel panel = Card(TurboSettings, text["UndervoltResult"]);
            AddRow(panel, text["UndervoltResult"], saved.Completed.ToLocalTime().ToString("g", text.Culture));
            panel.Children.Add(Label(FormatUndervolt(saved.Profile)));
            panel.Children.Add(Label(text[saved.RatiosChanged ? "UndervoltRatiosChanged" : "UndervoltComplete"]));
            if (prepared && installed != saved.Profile && saved.Profile.HasOffsets)
            {
                var apply = new Button { Content = text["UndervoltApply"], HorizontalAlignment = HorizontalAlignment.Left };
                apply.Click += async (_, _) =>
                {
                    if (operation is not null || !ReferenceEquals(activeImage, image) || !settingsPersistenceEnabled ||
                        !await ConfirmUndervolt(text["UndervoltApply"], WithVccinWarning(image, text["UndervoltApplyWarning"])) ||
                        operation is not null || !ReferenceEquals(activeImage, image)) return;
                    await RunOperation(async token =>
                    {
                        string key = BenchmarkHardwareKey();
                        string hardware = await Task.Run(() => UndervoltSearch.CurrentHardwareKey(key), token);
                        if (!string.Equals(saved.HardwareKey, hardware, StringComparison.Ordinal))
                            throw new InvalidDataException(text["UndervoltHardwareMismatch"]);
                        await UpdateUndervoltImage(image, saved.Profile, token);
                    }, UiOperationKind.InstallingTurboBoostUnlock);
                };
                panel.Children.Add(apply);
            }
        }
        if (prepared && installed is { Enabled: true })
        {
            var reset = new Button { Content = text["UndervoltReset"], HorizontalAlignment = HorizontalAlignment.Left };
            reset.Click += async (_, _) =>
            {
                if (operation is not null || !ReferenceEquals(activeImage, image)) return;
                if (!await ConfirmRetainedVccin(image, text["UndervoltReset"])) return;
                await RunOperation(token => UpdateUndervoltImage(image, UndervoltProfile.Disabled, token), UiOperationKind.InstallingTurboBoostUnlock);
            };
            manual.Children.Add(reset);
        }
    }

    private void AddManualUndervolt(StackPanel manualPanel, BiosImage image, string? writeBlockedReason)
    {
        var settings = new Grid();
        StackPanel offsets = Card(settings, text["UndervoltOffsetCardTitle"]);
        offsets.Children.Add(Label(text["UndervoltManualHint"]));
        SetHelpTooltip((TextBlock)offsets.Children[0], text["TurboBoostUndervoltHelp"]);
        NumberBox coreBox = ManualOffsetBox(text["UndervoltManualCore"], -120, manualCore);
        NumberBox cacheBox = ManualOffsetBox(text["UndervoltManualCache"], -150, manualCache);
        coreBox.ValueChanged += (_, e) =>
        {
            manualOffsetsChanged = true;
            manualCore = ManualValue(e.NewValue);
        };
        cacheBox.ValueChanged += (_, e) =>
        {
            manualOffsetsChanged = true;
            manualCache = ManualValue(e.NewValue);
        };
        NumberBox saBox = ManualOffsetBox(text["UndervoltManualSa"], -60, manualSa);
        saBox.ValueChanged += (_, e) =>
        {
            manualOffsetsChanged = true;
            manualSa = ManualValue(e.NewValue);
        };
        var inputs = new Grid();
        inputs.Children.Add(coreBox);
        inputs.Children.Add(cacheBox);
        inputs.Children.Add(saBox);
        UseResponsiveCards(inputs, UiResources.Get<double>(UiResourceKeys.LayoutFormFieldMinWidth), maxColumns: 3);
        offsets.Children.Add(inputs);

        StackPanel inputPower = Card(settings, text["UndervoltInputPowerCardTitle"]);
        var bugFivr = new ToggleSwitch
        {
            Header = text["UndervoltPowerCut"],
            OnContent = text["Yes"],
            OffContent = text["No"],
            IsOn = manualPowerCut
        };
        bugFivr.Toggled += (_, _) => manualPowerCut = bugFivr.IsOn;
        inputPower.Children.Add(bugFivr);
        inputPower.Children.Add(Label(text["UndervoltPowerCutWarning"]));
        SetHelpTooltip((TextBlock)inputPower.Children[0], text["TurboBoostFivrHelp"]);
        UseResponsiveCards(settings, UiResources.Get<double>(UiResourceKeys.LayoutOverviewCardMinWidth), maxColumns: 2);
        manualPanel.Children.Add(settings);
        manualPanel.Children.Add(Label(text["UndervoltBootOnly"]));
        var manualSave = new Button
        {
            Name = "TurboUndervoltSaveButton",
            Content = text["UndervoltManualWrite"],
            Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = writeBlockedReason is null
        };
        manualSave.Click += async (_, _) =>
        {
            if (writeBlockedReason is not null || operation is not null ||
                !ReferenceEquals(activeImage, image)) return;
            int core = (int)manualCore, cache = (int)manualCache, sa = (int)manualSa;
            if (manualPowerCut && (!await ConfirmUndervolt(text["UndervoltManualWrite"], text["UndervoltPowerCutWarning"]) ||
                operation is not null || !ReferenceEquals(activeImage, image))) return;
            UndervoltProfile? existing = TurboBoostUnlockImageUpdater.InstalledUndervolt(image);
            if (manualOffsetsChanged && existing is { Enabled: true } prior && !HasCommonOffsets(prior) &&
                (!await ConfirmUndervolt(text["UndervoltManualWrite"], text["TurboReplacePerCpu"]) ||
                    operation is not null || !ReferenceEquals(activeImage, image))) return;
            string? destination;
            try
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                string baseName = Path.GetFileNameWithoutExtension(activeInputPath ?? image.FilePath);
                destination = SystemFileSaveDialog.PickFile(hwnd, baseName + "-modified.bin", text["BiosImageFilter"], ".bin");
                if (string.IsNullOrWhiteSpace(destination) || operation is not null ||
                    !ReferenceEquals(activeImage, image)) return;
                if (IsSourceImagePath(image, destination))
                {
                    SetNotice(TurboBoostNoticeBar, text["Completed"], text["SaveSameFileMessage"], InfoBarSeverity.Informational);
                    return;
                }
            }
            catch (Exception error)
            {
                ShowError(error);
                return;
            }
            await RunOperation(async token =>
            {
                // Reuse the package IDs in the image. Only read local topology when no profile has IDs.
                UndervoltProfile profile = !manualOffsetsChanged ? existing ?? UndervoltProfile.Disabled :
                    core == 0 && cache == 0 && sa == 0 ? UndervoltProfile.Disabled :
                    existing is { Enabled: true } layout
                        ? UndervoltProfile.Create(Enumerable.Range(0, layout.Count)
                            .Select(index => new UndervoltPackage(layout.Entry(index).Id, core, cache, sa)))
                        : await Task.Run(() => UndervoltSearch.ManualProfile(core, cache, sa), token);
                await UpdateUndervoltImage(image, profile, token, applyManualSettings: true, outputPath: destination);
            }, UiOperationKind.InstallingTurboBoostUnlock);
        };
        manualPanel.Children.Add(manualSave);
        manualPanel.Children.Add(Label(text["UndervoltManualWriteHint"]));
        if (writeBlockedReason is not null) manualPanel.Children.Add(Label(text[writeBlockedReason]));
    }

    private static int ManualValue(double value) => double.IsNaN(value) ? 0 : (int)Math.Round(value);

    private static NumberBox ManualOffsetBox(string header, int minimum, double value) => new()
    {
        Header = header,
        Minimum = minimum,
        Maximum = 0,
        Value = value,
        SmallChange = UndervoltCheckpoint.StepMv,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
    };

    private string WithVccinWarning(BiosImage image, string message) =>
        TurboBoostUnlockImageUpdater.InstalledVccin(image).HasValue
            ? message + Environment.NewLine + text["UndervoltPowerCutWarning"] : message;

    private async Task<bool> ConfirmRetainedVccin(BiosImage image, string title) =>
        !TurboBoostUnlockImageUpdater.InstalledVccin(image).HasValue ||
        await ConfirmUndervolt(title, text["UndervoltPowerCutWarning"]) &&
        operation is null && ReferenceEquals(activeImage, image);

    private async Task UpdateUndervoltImage(BiosImage image, UndervoltProfile profile, CancellationToken token,
        bool applyManualSettings = false, string? outputPath = null)
    {
        uint? existingSetpoint = TurboBoostUnlockImageUpdater.InstalledVccin(image);
        bool powerCut = applyManualSettings ? manualPowerCut : existingSetpoint.HasValue;
        uint vccin = powerCut ? existingSetpoint ?? UndervoltVccin.Default : 0;
        TurboBootAppearance? display = applyManualSettings ? bootAppearance : null;
        string destination = temporary.NewBiosPath(TemporaryBiosArtifact.TurboBoostUnlock);
        BiosImage updated;
        try
        {
            updated = await Task.Run(() => TurboBoostUnlockImageUpdater.InstallFileAsync(
                image.FilePath, destination, image.Sha256, profile, powerCut, vccin, token, display), token);
        }
        catch (InvalidDataException error) when (error.Message == TurboCheckDriverReason.AlreadyCurrent)
        {
            if (outputPath is null)
            {
                SetNotice(TurboBoostNoticeBar, text["Completed"],
                    text["UndervoltImageAlreadyCurrent"], InfoBarSeverity.Informational);
                return;
            }
            updated = image;
        }
        if (outputPath is not null)
        {
            await SaveVerifiedAsync(updated, outputPath, token);
        }
        if (!ReferenceEquals(updated, image))
        {
            ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost);
        }
        string message = outputPath is null ? text["UndervoltImageUpdated"] :
            string.Format(text.Culture, text["SaveCompletedMessage"], outputPath);
        SetNotice(TurboBoostNoticeBar, text["Completed"], message, InfoBarSeverity.Success);
    }

    private string FormatUndervolt(UndervoltProfile profile) => string.Join(Environment.NewLine,
        Enumerable.Range(0, profile.Count).Select(i =>
        {
            UndervoltPackage p = profile.Entry(i);
            return string.Format(text.Culture, text["TurboCpuOffsets"], p.Id, p.CoreMv, p.CacheMv, p.SaMv);
        }));

    private async Task<bool> ConfirmUndervolt(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title, Content = Label(message), PrimaryButtonText = title,
            CloseButtonText = text["Cancel"], DefaultButton = ContentDialogButton.Close
        };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }
}
