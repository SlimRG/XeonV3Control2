using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private string? undervoltFailure;
    private bool manualOffsetsChanged;
    private TurboBootAppearance bootAppearance;
    private static readonly byte[] DisplaySeconds = [0, 2, 5, 10];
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
        undervoltFailure = null;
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

    private void AddImageProfile(StackPanel panel, BiosImage image)
    {
        UndervoltProfile? installed = TurboBoostUnlockImageUpdater.InstalledUndervolt(image);
        int installedCopies = TurboBoostUnlockImageUpdater.InstalledUnlockCopies(image);
        string imageOffsets = installed switch
        {
            { Enabled: true } profile => FormatUndervolt(profile),
            { Enabled: false } => text["UndervoltImageNoOffsets"],
            _ => text[installedCopies == 0 ? "NotInstalled" : "UefiDriverStatusUnknown"]
        };
        AddRow(panel, text["TurboOffsets"], imageOffsets);
        string bugFivrState = TurboBoostUnlockImageUpdater.InstalledBugFivrConfigured(image) switch
        {
            true => "Yes",
            false => "No",
            null => installedCopies == 0 ? "NotInstalled" : "UefiDriverStatusUnknown"
        };
        AddRow(panel, text["UndervoltBugFivrInImage"], text[bugFivrState]);
        if (TurboBoostUnlockImageUpdater.InstalledVccin(image).HasValue)
            panel.Children.Add(Label(text["UndervoltPowerCutWarning"]));
    }

    private void RenderTurboBoostUndervolt(BiosImage image)
    {
        TurboSettings.Children.Clear();
        StackPanel profile = Card(TurboSettings, text["UndervoltInstalled"]);
        AddImageProfile(profile, image);
        UndervoltProfile? installed = TurboBoostUnlockImageUpdater.InstalledUndervolt(image);
        if (installed is { Enabled: true } actual && !HasCommonOffsets(actual))
            profile.Children.Add(Label(text["TurboKeepPerCpu"]));
        StackPanel manual = Card(TurboSettings, text["UndervoltManualTitle"]);
        StackPanel panel = Card(TurboSettings, text["UndervoltTitle"]);
        panel.Children.Add(Label(text["UndervoltHint"]));
        if (ThrottleStopDriver.HypervisorPresent())
        {
            profile.Children.Add(Notice(text["UndervoltHypervisorTitle"], text["UndervoltHypervisorHint"], InfoBarSeverity.Warning));
        }
        UndervoltCheckpoint? pending = null;
        UndervoltSearchResult? result = null;
        bool tuningStateReadable = true;
        if (settingsPersistenceEnabled)
        {
            try { pending = UndervoltSearch.Pending; result = UndervoltSearch.Result; }
            catch (Exception error)
            {
                AppLog.Error(error);
                panel.Children.Add(Notice(text["UndervoltTitle"], error.Message, InfoBarSeverity.Error));
                tuningStateReadable = false;
            }
        }
        if (pending is { IsValid: false })
        {
            panel.Children.Add(Notice(text["UndervoltTitle"], text["UndervoltInvalidCheckpoint"], InfoBarSeverity.Error));
            tuningStateReadable = false;
        }

        string? writeBlockedReason = null;
        if (TurboBoostUnlockImageUpdater.HasModuleConflict(image))
            writeBlockedReason = TurboBoostUnlockImageUpdater.ModuleConflict;
        else if (!TurboBoostSetupImageUpdater.IsPrepared(image))
            writeBlockedReason = TurboBoostUnlockImageUpdater.PreparationRequired;
        AddManualUndervolt(manual, image, writeBlockedReason, tuningStateReadable && pending is null);
        AddS3ResumeSettings(image, writeBlockedReason is null);
        if (!tuningStateReadable) return;

        if (pending is not null)
        {
            panel.Children.Add(Notice(text["UndervoltResume"], text["UndervoltPending"], InfoBarSeverity.Warning));
            AddRow(panel, text["UndervoltStage"], $"{pending.Stage} · {pending.Coordinate + 1}/{pending.Coordinates}");
            AddRow(panel, text["UndervoltCandidate"], FormatUndervolt(pending.Candidate));
            AddRow(panel, text["UndervoltPassed"], FormatUndervolt(pending.LastPassed));
        }
        string startLabel = text[pending is null ? "UndervoltStart" : "UndervoltResume"];
        if (undervoltFailure is not null)
        {
            panel.Children.Add(Notice(text["UndervoltTitle"], undervoltFailure, InfoBarSeverity.Error));
        }
        var start = new Button { Content = startLabel, HorizontalAlignment = HorizontalAlignment.Left };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(start, startLabel);
        start.Click += async (_, _) =>
        {
            if (operation is not null || !settingsPersistenceEnabled) return;
            if (!await ConfirmUndervolt(startLabel, text["UndervoltSearchWarning"]) ||
                operation is not null || !ReferenceEquals(activeImage, image)) return;
            undervoltFailure = null;
            await RunOperation(async token =>
            {
                try
                {
                    string key = BenchmarkHardwareKey();
                    var progress = new Progress<string>(value =>
                    {
                        if (currentOperationKind == UiOperationKind.TuningUndervolt) BusyLabel.Text = value;
                    });
                    string[] domainLabels = [text["UndervoltManualCore"], text["UndervoltManualCache"], text["UndervoltManualSa"]];
                    UndervoltSearchResult found = await Task.Run(() => UndervoltSearch.Run(
                        pending is not null, key, progress, token, domainLabels), token);
                    string noticeKey = found.RatiosChanged ? "UndervoltRatiosChanged" : "UndervoltComplete";
                    SetNotice(TurboBoostNoticeBar, text["UndervoltTitle"], text[noticeKey], InfoBarSeverity.Informational);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // RunOperation reports to the page notice bar; repeat it next to the button
                    // so a failed start is never silent for a reader scrolled down to this card.
                    undervoltFailure = LocalizedErrorMessage(error);
                    throw;
                }
            }, UiOperationKind.TuningUndervolt);
            if (ReferenceEquals(activeImage, image)) RenderTurboBoostUndervolt(image);
        };
        panel.Children.Add(start);
        if (pending is not null)
        {
            var discard = new Button { Content = text["UndervoltDiscard"], HorizontalAlignment = HorizontalAlignment.Left };
            discard.Click += async (_, _) =>
            {
                if (operation is not null || !await ConfirmUndervolt(text["UndervoltDiscard"], text["UndervoltPending"]) ||
                    operation is not null || !ReferenceEquals(activeImage, image)) return;
                await RunOperation(token => Task.Run(UndervoltSearch.Discard, token), UiOperationKind.TuningUndervolt);
                if (ReferenceEquals(activeImage, image)) RenderTurboBoostUndervolt(image);
            };
            panel.Children.Add(discard);
        }
        if (installed is { Enabled: true } installedProfile && pending is null)
        {
            var validate = new Button { Content = text["UndervoltValidate"], HorizontalAlignment = HorizontalAlignment.Left };
            validate.Click += async (_, _) =>
            {
                if (operation is not null || !settingsPersistenceEnabled ||
                    !await ConfirmUndervolt(text["UndervoltValidate"], text["UndervoltValidateWarning"]) ||
                    operation is not null || !ReferenceEquals(activeImage, image)) return;
                await RunOperation(async token =>
                {
                    var progress = new Progress<string>(value => { if (currentOperationKind == UiOperationKind.TuningUndervolt) BusyLabel.Text = value; });
                    await Task.Run(() => UndervoltSearch.ValidateCurrent(installedProfile, progress, token), token);
                    SetNotice(TurboBoostNoticeBar, text["UndervoltTitle"], text["UndervoltValidated"], InfoBarSeverity.Success);
                }, UiOperationKind.TuningUndervolt);
            };
            panel.Children.Add(validate);
        }
        bool prepared = writeBlockedReason is null;
        if (result is { Profile.IsValid: true, Profile.Enabled: true } saved)
        {
            AddRow(panel, text["UndervoltResult"], saved.Completed.ToLocalTime().ToString("g", text.Culture));
            panel.Children.Add(Label(FormatUndervolt(saved.Profile)));
            panel.Children.Add(Label(text[saved.RatiosChanged ? "UndervoltRatiosChanged" : "UndervoltComplete"]));
            if (prepared && pending is null && installed != saved.Profile && saved.Profile.HasOffsets)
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
            panel.Children.Add(reset);
        }
    }

    private void AddManualUndervolt(StackPanel manualPanel, BiosImage image, string? writeBlockedReason, bool canTest)
    {
        manualPanel.Children.Add(Label(text["UndervoltManualHint"]));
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
        Grid inputs = TurboActions();
        inputs.Children.Add(coreBox);
        Grid.SetColumn(cacheBox, 1);
        inputs.Children.Add(cacheBox);
        manualPanel.Children.Add(inputs);
        manualPanel.Children.Add(saBox);
        var bugFivr = new ToggleSwitch
        {
            Header = text["UndervoltPowerCut"],
            OnContent = text["Yes"],
            OffContent = text["No"],
            IsOn = manualPowerCut
        };
        bugFivr.Toggled += (_, _) => manualPowerCut = bugFivr.IsOn;
        manualPanel.Children.Add(bugFivr);
        manualPanel.Children.Add(Label(text["UndervoltPowerCutWarning"]));
        manualPanel.Children.Add(Label(text["UndervoltBootOnly"]));
        AddBootAppearance(manualPanel);
        var manualTest = new Button
        {
            Content = text["UndervoltManualTest"],
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = canTest && settingsPersistenceEnabled
        };
        manualTest.Click += async (_, _) =>
        {
            if (!canTest || operation is not null || !settingsPersistenceEnabled) return;
            if (!await ConfirmUndervolt(text["UndervoltManualTest"], text["UndervoltSearchWarning"]) ||
                operation is not null || !ReferenceEquals(activeImage, image)) return;
            int core = (int)manualCore, cache = (int)manualCache, sa = (int)manualSa;
            undervoltFailure = null;
            await RunOperation(async token =>
            {
                try
                {
                    var progress = new Progress<string>(value =>
                    {
                        if (currentOperationKind == UiOperationKind.TuningUndervolt) BusyLabel.Text = value;
                    });
                    await Task.Run(() => UndervoltSearch.Manual(core, cache, progress, token, sa), token);
                    SetNotice(TurboBoostNoticeBar, text["UndervoltTitle"], text["UndervoltManualComplete"], InfoBarSeverity.Success);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    undervoltFailure = LocalizedErrorMessage(error);
                    throw;
                }
            }, UiOperationKind.TuningUndervolt);
            if (ReferenceEquals(activeImage, image)) RenderTurboBoostUndervolt(image);
        };
        Grid actions = TurboActions();
        actions.Children.Add(manualTest);
        var manualWrite = new Button
        {
            Content = text["UndervoltManualWrite"],
            Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = writeBlockedReason is null && settingsPersistenceEnabled
        };
        manualWrite.Click += async (_, _) =>
        {
            if (writeBlockedReason is not null || operation is not null ||
                !ReferenceEquals(activeImage, image) || !settingsPersistenceEnabled) return;
            int core = (int)manualCore, cache = (int)manualCache, sa = (int)manualSa;
            if (manualPowerCut && (!await ConfirmUndervolt(text["UndervoltManualWrite"], text["UndervoltPowerCutWarning"]) ||
                operation is not null || !ReferenceEquals(activeImage, image) || !settingsPersistenceEnabled)) return;
            UndervoltProfile? existing = TurboBoostUnlockImageUpdater.InstalledUndervolt(image);
            if (manualOffsetsChanged && existing is { Enabled: true } prior && !HasCommonOffsets(prior) &&
                (!await ConfirmUndervolt(text["UndervoltManualWrite"], text["TurboReplacePerCpu"]) ||
                    operation is not null || !ReferenceEquals(activeImage, image))) return;
            await RunOperation(async token =>
            {
                // Appearance-only edits must preserve socket IDs, even on another PC.
                UndervoltProfile profile = !manualOffsetsChanged ? existing ?? UndervoltProfile.Disabled :
                    core == 0 && cache == 0 && sa == 0 ? UndervoltProfile.Disabled :
                    await Task.Run(() => UndervoltSearch.ManualProfile(core, cache, sa), token);
                await UpdateUndervoltImage(image, profile, token, applyManualSettings: true);
            }, UiOperationKind.InstallingTurboBoostUnlock);
        };
        Grid.SetColumn(manualWrite, 1);
        actions.Children.Add(manualWrite);
        manualPanel.Children.Add(actions);
        manualPanel.Children.Add(Label(text["UndervoltManualWriteHint"]));
        if (writeBlockedReason is not null) manualPanel.Children.Add(Label(text[writeBlockedReason]));
    }

    private void AddBootAppearance(StackPanel panel)
    {
        var mode = new ComboBox
        {
            Header = text["TurboDisplayMode"],
            ItemsSource = new[] { text["TurboFull"], text["TurboCompact"] },
            SelectedIndex = bootAppearance.Compact ? 1 : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var duration = new ComboBox
        {
            Header = text["TurboDuration"],
            ItemsSource = DisplaySeconds.Select(seconds => string.Format(text.Culture, text["TurboSeconds"], seconds)).ToArray(),
            SelectedIndex = Array.IndexOf(DisplaySeconds, bootAppearance.Seconds),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = bootAppearance.Compact ? Visibility.Collapsed : Visibility.Visible
        };
        mode.SelectionChanged += (_, _) =>
        {
            if (mode.SelectedIndex < 0) return;
            bootAppearance = bootAppearance with { Compact = mode.SelectedIndex == 1 };
            duration.Visibility = bootAppearance.Compact ? Visibility.Collapsed : Visibility.Visible;
        };
        duration.SelectionChanged += (_, _) =>
        {
            if (duration.SelectedIndex >= 0)
                bootAppearance = bootAppearance with { Seconds = DisplaySeconds[duration.SelectedIndex] };
        };
        Grid controls = TurboActions();
        controls.Children.Add(mode);
        Grid.SetColumn(duration, 1);
        controls.Children.Add(duration);
        panel.Children.Add(controls);
        panel.Children.Add(Label(text["TurboOverride"]));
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
        bool applyManualSettings = false)
    {
        uint? existingSetpoint = TurboBoostUnlockImageUpdater.InstalledVccin(image);
        bool powerCut = applyManualSettings ? manualPowerCut : existingSetpoint.HasValue;
        uint vccin = powerCut ? existingSetpoint ?? UndervoltVccin.ManualSetpoint : 0;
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
            SetNotice(TurboBoostNoticeBar, text["Completed"],
                text["UndervoltImageAlreadyCurrent"], InfoBarSeverity.Informational);
            return;
        }
        ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost);
        SetNotice(TurboBoostNoticeBar, text["Completed"], text["UndervoltImageUpdated"], InfoBarSeverity.Success);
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
