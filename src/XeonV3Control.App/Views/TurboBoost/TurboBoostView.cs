using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private int iccMax = 2048;
    private bool? tStatesDisabled = true;
    private string? powerTechnology = "Custom";

    private void ShowTurboBoostOverview(BiosImage image, Panel host)
    {
        StackPanel card = Card(host, text["TurboBoostOverview"]);
        AddRowWithHelp(card, text["TurboBoostStatus"], TurboBoostStatusText(GetTurboBoostImageStatus(image)),
            text["TurboBoostImageHelp"]);

        var detailsButton = new Button
        {
            Content = OverviewActionContent(text["OpenTurboBoost"]),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        detailsButton.Click += ShowTurboBoostPage;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(detailsButton, text["OpenTurboBoost"]);
        card.Children.Add(detailsButton);
    }

    private void ClearTurboBoostDetails()
    {
        refreshCpuStateReadings = null;
        numaProfileRender = null;
        TurboWarnings.Children.Clear();
        TurboBoostResults.Children.Clear();
        TurboSettings.Children.Clear();
        TurboPerformance.Children.Clear();
        TurboDiagnostics.Children.Clear();
        importedDiagnosticsText = null;
        turboTelemetrySummary = null;
        // Keep the user's tab across re-renders; the overview is the XAML default.
        if (TurboTabs.SelectedItem is null) TurboTabs.SelectedItem = TurboOverviewTab;
    }

    private static StackPanel TurboSection() =>
        new() { Spacing = UiResources.Get<double>(UiResourceKeys.LayoutDynamicCardSpacing) };

    private StackPanel TurboDisclosure(string title)
    {
        StackPanel details = TurboSection();
        TurboBoostResults.Children.Add(new Expander
        {
            Header = text[title],
            Content = details,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        });
        return details;
    }

    private void ShowTurboBoostDetails(BiosImage image)
    {
        string? version = TurboBoostUnlockImageUpdater.InstalledDriverVersion(image);
        TurboBoostSubtitle.Text = string.IsNullOrWhiteSpace(version) ? text["TurboBoostSubtitle"] : $"DXE {version}";
        var overview = new Grid();
        TurboBoostResults.Children.Add(overview);
        ShowTurboImageCard(image, overview);
        RenderEngineDiagnostics(image);
        ShowTurboPowerLimits(image);
        ShowTurboBoostUndervolt();
        ShowTurboBoostComparison();
        AddCpuStateReader(image, overview);
        UseResponsiveCards(overview, UiResources.Get<double>(UiResourceKeys.LayoutOverviewCardMinWidth), 2);
        ShowBootLegend(TurboDisclosure("TurboLegend"));
        StackPanel technical = TurboDisclosure("TurboTechnical");
        StackPanel summary = Card(technical, text["TurboBoostSummary"]);
        AddTurboBoostSummary(summary, image);
        ShowTurboCheckDriver(technical, image);
        ShowBiosPatches(technical, image);
        ShowSensorCard(technical);
        TurboBoostUnlockReport report = image.TurboBoostUnlock;
        if (report.Modules.Count != 0 || image.NestedTurboBoostUnlock is not { Modules.Count: > 0 })
        {
            ShowTurboBoostUnlockModules(technical, report);
        }
        ShowTurboBoostCpuPatches(technical, report);
        if (report.Findings.Count != 0 || image.NestedTurboBoostUnlock is not { Findings.Count: > 0 })
        {
            ShowTurboBoostFindings(technical, report);
        }
        if (image.NestedTurboBoostUnlock is { } nested)
        {
            if (nested.Modules.Count != 0)
            {
                ShowTurboBoostUnlockModules(technical, nested, nestedDxe: true);
            }
            if (nested.Findings.Count != 0)
            {
                ShowTurboBoostFindings(technical, nested, nestedDxe: true);
            }
        }
    }

    private void ShowTurboPowerLimits(BiosImage image)
    {
        StackPanel card = Card(TurboSettings, text["TurboPowerLimitsTitle"]);
        if (image.SetupPowerLimits is not { } current)
        {
            card.Children.Add(Label(text[OperationError.TurboPowerLimitsUnsupported]));
            return;
        }
        if (image.CStateDefaults != TurboBoostCStateDefaults.Configured)
        {
            card.Children.Add(Label(text["TurboPowerLimitsPrepare"]));
            return;
        }

        card.Children.Add(Label(text["TurboPowerLimitsEditHelp"]));
        var fields = new Grid();
        NumberBox pl1 = PowerLimitBox(text["TurboPowerLimitPl1"], current.Pl1Watts);
        NumberBox pl2 = PowerLimitBox(text["TurboPowerLimitPl2"], current.Pl2Watts);
        fields.Children.Add(pl1);
        fields.Children.Add(pl2);
        UseResponsiveCards(fields, UiResources.Get<double>(UiResourceKeys.LayoutFormFieldMinWidth), maxColumns: 2);
        card.Children.Add(fields);

        var apply = new Button
        {
            Content = text["TurboPowerLimitsApply"], HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false
        };
        TurboPowerLimits ReadLimits() => new(ReadPowerLimit(pl1), ReadPowerLimit(pl2));
        bool CanApply(TurboPowerLimits limits) => limits.IsValid &&
            (limits.Pl1Watts != 0 && limits.Pl1Watts != current.Pl1Watts ||
             limits.Pl2Watts != 0 && limits.Pl2Watts != current.Pl2Watts) &&
            new TurboPowerLimits(limits.Pl1Watts == 0 ? current.Pl1Watts : limits.Pl1Watts,
                limits.Pl2Watts == 0 ? current.Pl2Watts : limits.Pl2Watts).IsValid;
        pl1.ValueChanged += (_, _) => apply.IsEnabled = CanApply(ReadLimits());
        pl2.ValueChanged += (_, _) => apply.IsEnabled = CanApply(ReadLimits());
        apply.Click += async (_, _) =>
        {
            TurboPowerLimits limits = ReadLimits();
            if (operation is not null || !ReferenceEquals(activeImage, image) || !CanApply(limits)) return;
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.TurboBoostPrepared);
                BiosImage updated = await Task.Run(() => TurboBoostSetupImageUpdater.ApplyPowerLimitsFileAsync(
                    image.FilePath, destination, image.Sha256, limits, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost);
                TurboTabs.SelectedItem = TurboSettingsTab;
                SetNotice(TurboBoostNoticeBar, text["Completed"], text["TurboPowerLimitsApplied"], InfoBarSeverity.Success);
            }, UiOperationKind.PreparingTurboBoost);
        };
        card.Children.Add(apply);

        static NumberBox PowerLimitBox(string label, int watts) => new()
        {
            Header = label, Minimum = 0, Maximum = TurboPowerLimits.MaximumWatts, Value = watts,
            SmallChange = 1, LargeChange = 10, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };

        static int ReadPowerLimit(NumberBox box) => box.Value is >= 0 and <= TurboPowerLimits.MaximumWatts &&
            box.Value == Math.Truncate(box.Value) ? (int)box.Value : -1;
    }

    private static TurboBoostUnlockStatus GetTurboBoostImageStatus(BiosImage image)
    {
        TurboBoostUnlockReport? nested = image.NestedTurboBoostUnlock;
        TurboBoostUnlockStatus status = image.TurboBoostUnlock.Status;
        if (nested is not null && status != TurboBoostUnlockStatus.Detected &&
            (nested.Status == TurboBoostUnlockStatus.Detected ||
                nested.Status == TurboBoostUnlockStatus.Possible ||
                status == TurboBoostUnlockStatus.NotDetected))
        {
            status = nested.Status;
        }
        return status;
    }

    private void AddTurboBoostSummary(StackPanel card, BiosImage image)
    {
        TurboBoostUnlockReport report = image.TurboBoostUnlock;
        TurboBoostUnlockReport? nested = image.NestedTurboBoostUnlock;
        TurboBoostUnlockStatus status = GetTurboBoostImageStatus(image);
        card.Children.Add(TurboBoostStatusNotice(status));
        AddRow(card, text["TurboBoostStatus"], TurboBoostStatusText(status));
        AddRow(card, text["TurboBoostCpuPatchRemovalStatus"], nested?.HasXeonE5V3CpuPatch == true
            ? text[OperationError.CpuPatchRemovalUnsupported] : TurboBoostCpuPatchRemovalStatusText(report));
        AddRow(card, text["TurboBoostFindings"], (report.Findings.Count + (nested?.Findings.Count ?? 0)).ToString("N0", text.Culture));
        AddRow(card, text["TurboBoostRetainedUnlockModules"],
            (report.RetainedUnlockModules.Count + (nested?.RetainedUnlockModules.Count ?? 0)).ToString("N0", text.Culture));
        AddRow(card, text["TurboBoostForeignUnlockModules"],
            (report.ForeignUnlockModules.Count + (nested?.ForeignUnlockModules.Count ?? 0)).ToString("N0", text.Culture));
        AddRow(card, text["TurboBoostUnclassifiedUnlockModules"],
            (report.UnclassifiedUnlockModules.Count + (nested?.UnclassifiedUnlockModules.Count ?? 0)).ToString("N0", text.Culture));
        AddRow(card, text["TurboBoostCpuPatch306F2"],
            (report.XeonE5V3CpuPatches.Count + (nested?.XeonE5V3CpuPatches.Count ?? 0)).ToString("N0", text.Culture));
    }

    private StackPanel? sensorRows;

    private void ShowSensorCard(StackPanel parent)
    {
        StackPanel card = Card(parent, text["SensorTitle"]);
        sensorRows = new StackPanel { Spacing = 4 };
        card.Children.Add(sensorRows);
        var refresh = new Button { Content = text["SensorRefresh"], HorizontalAlignment = HorizontalAlignment.Left };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(refresh, text["SensorRefresh"]);
        refresh.Click += async (_, _) => await RefreshSensorsAsync();
        card.Children.Add(refresh);
    }

    private async Task RefreshSensorsAsync()
    {
        if (sensorRows is null) return;
        StackPanel rows = sensorRows;
        rows.Children.Clear();
        try
        {
            IReadOnlyList<SensorRow> snapshot = await Task.Run(() =>
            {
                using var driver = Hardware.ThrottleStopDriver.Open(cancellationToken: CancellationToken.None);
                var dashboard = new SensorDashboard();
                dashboard.Update(new Hardware.CpuTemperatureProvider(driver).Read(DateTimeOffset.UtcNow));
                var monitor = new Hardware.FirmwareMonitorSource();
                var now = DateTimeOffset.UtcNow;
                dashboard.Update([
                    new(SensorKind.BoardTemperature, 0, 0, monitor.BoardTemperatureCelsius, now),
                    new(SensorKind.FanRpm, 0, 0, monitor.FanRpm(0), now),
                    new(SensorKind.FanRpm, 0, 1, monitor.FanRpm(1), now)
                ]);
                return dashboard.Snapshot(DateTimeOffset.UtcNow);
            });
            foreach (SensorRow row in snapshot)
            {
                string label = row.Kind switch
                {
                    SensorKind.PackageTemperature => $"{text["SensorPackage"]} {row.Package}",
                    SensorKind.CoreTemperature => $"{text["SensorCore"]} {row.Package}/{row.Index}",
                    SensorKind.BoardTemperature => text["SensorBoard"],
                    _ => $"{text["SensorFan"]} {row.Index}"
                };
                string value = row.Health switch
                {
                    SensorHealth.Unavailable => text["SensorUnavailable"],
                    SensorHealth.Stale => text["SensorStale"],
                    _ => row.Kind == SensorKind.FanRpm ? $"{row.Value!.Value:N0} RPM" : $"{row.Value!.Value:0} °C"
                };
                AddRow(rows, label, value);
            }
        }
        catch (Exception error)
        {
            AddRow(rows, text["SensorTitle"], error.Message);
        }
    }

    private void ShowTurboCheckDriver(StackPanel technical, BiosImage image)
    {
        int copies = TurboCheckDriverImageUpdater.InstalledCopies(image);
        StackPanel card = Card(technical, text["TurboCheckDriverControl"]);
        card.Children.Add(Notice(
            text["TurboCheckDriverPassiveTitle"],
            text["TurboCheckDriverPassiveMessage"],
            InfoBarSeverity.Informational));
        AddRow(card, text["TurboCheckDriverStatus"], text[copies switch
        {
            0 => "NotInstalled",
            1 => "Installed",
            _ => "TurboCheckMultipleCopies"
        }]);
        AddRow(card, text["TurboCheckDriverCopies"], copies.ToString("N0", text.Culture));

        var actions = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing)
        };
        card.Children.Add(TurboBoostCStateRequirements(image.CStateDefaults, image.PackageCStateSkipped));
        bool? supportsS3 = TurboBoostUnlockImageUpdater.InstalledDriverSupportsS3(image);
        if (supportsS3.HasValue)
            AddRow(card, text["TurboBoostUnlockInstalledVariant"], DescribeUnlockVariant(supportsS3.Value));
        if (supportsS3 != true)
            AddRow(card, text["TurboBoostUnlockVariant"], DescribeUnlockVariant(true));

        if (TurboCheckDriverImageUpdater.CanRemove(image))
        {
            var removeButton = new Button
            {
                Content = text["TurboCheckRemove"],
                Tag = TurboCheckDriverRequest.Remove
            };
            removeButton.Click += MutateTurboCheckDriver;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(removeButton, text["TurboCheckRemove"]);
            actions.Children.Add(removeButton);
        }
        card.Children.Add(actions);
    }

    private void ShowBiosPatches(StackPanel parent, BiosImage image)
    {
        StackPanel card = Card(parent, text["BiosPatchesTitle"]);
        card.Children.Add(new TextBlock
        {
            Text = text["BiosPatchesDescription"],
            TextWrapping = TextWrapping.Wrap
        });
        (string Name, string Value, string Status)[] patches =
        [
            ("APIC Physical Mode", "Enabled", text["BiosPatchesApplied"]),
            ("xHCI Mode", "Smart Auto", text["BiosPatchesApplied"]),
            ("Port 60/64 Emulation", "Disabled", text["BiosPatchesApplied"]),
            ("USB Precondition", "Enabled", text["BiosPatchesApplied"]),
            ("MemTest", "Disabled", text["BiosPatchesApplied"]),
            ("PERF_P_LIMIT_EN", "Disabled", text["BiosPatchesUnlock"]),
            ("FIVR Efficiency Management", "Disabled", text["BiosPatchesUnlock"]),
            ("DRAM VR Static Phase Shedding", "—", text["BiosPatchesStudy"]),
            ("MC0/MC1 PKGC CLK GATE DISABLE", "—", text["BiosPatchesStudy"]),
            ("Open Page / Turnaround Opt", "—", text["BiosPatchesStudy"]),
            ("PCH PCIE Clock Gating", "—", text["BiosPatchesStudy"])
        ];
        foreach ((string name, string value, string status) in patches)
            AddRow(card, name, $"{value} · {status}");

        ShowNumaProfile(parent, image);
    }

    private void ShowTurboImageCard(BiosImage image, Panel host)
    {
        StackPanel card = Card(host, text["TurboImage"]);
        card.Children.Add(Label(text["TurboBoostImageHelp"]));
        bool prepared = TurboBoostSetupImageUpdater.IsPrepared(image);
        int copies = TurboBoostUnlockImageUpdater.InstalledUnlockCopies(image);
        string status = TurboBoostUnlockImageUpdater.IsInstalled(image) ? "Installed" :
            copies == 0 ? "NotInstalled" : TurboBoostUnlockImageUpdater.CanUpdate(image)
                ? "TurboOutdated" : "UefiDriverStatusUnknown";
        AddRow(card, text["TurboPreparation"], text[prepared ? "TurboPrepared" : "TurboNotPrepared"]);
        AddRowWithHelp(card, text["TurboBoostOverview"], text[status], text["TurboBoostUnlockHelp"]);
        AddImageProfile(card, image, showHelp: true);
        AddTurboPolicyPreparation(card);

        if (image.UefiDrivers.Incomplete || image.TurboBoostUnlock.Incomplete ||
            image.NestedTurboBoostUnlock is { Incomplete: true })
            TurboWarnings.Children.Add(Notice(text["TurboImage"], text["TurboCheckIncomplete"], InfoBarSeverity.Warning));
        if (image.CStateDefaults == TurboBoostCStateDefaults.Unsupported)
            TurboWarnings.Children.Add(Notice(text["TurboBoostCStateTitle"],
                text[OperationError.TurboBoostCStateUnsupported], InfoBarSeverity.Warning));
        if (image.SleepSupport.State == PlatformSleepSupport.NotSupported)
            TurboWarnings.Children.Add(Notice(text["TurboS3Title"],
                text["TurboS3PlatformUnsupported"], InfoBarSeverity.Warning));
        else if (!TurboBoostUnlockImageUpdater.HasS3ResumeProfile(image))
            TurboWarnings.Children.Add(Notice(text["UndervoltS3UnavailableTitle"],
                text["UndervoltS3Unavailable"], InfoBarSeverity.Warning));

        RenderTurboBoostUnlockActions(card, image);
    }

    private void AddTurboPolicyPreparation(StackPanel card)
    {
        var fields = new Grid();
        var iccBox = new NumberBox
        {
            Header = text["TurboBoostIccMax"],
            Minimum = 0,
            Maximum = 8191,
            Value = iccMax,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };
        iccBox.ValueChanged += (_, e) => iccMax = double.IsNaN(e.NewValue) ? 2048 : (int)e.NewValue;
        fields.Children.Add(iccBox);
        var tStatesBox = new ComboBox
        {
            Header = text["TurboBoostTStates"],
            ItemsSource = new[] { text["TurboBoostTStatesDisable"], text["TurboBoostTStatesEnable"] },
            SelectedIndex = tStatesDisabled == false ? 1 : 0
        };
        tStatesBox.SelectionChanged += (_, _) =>
            tStatesDisabled = tStatesBox.SelectedIndex switch { 1 => false, _ => true };
        fields.Children.Add(tStatesBox);
        var technologyBox = new ComboBox
        {
            Header = text["TurboBoostPowerTechnology"],
            ItemsSource = new[] { text["TurboBoostPowerDisable"],
                text["TurboBoostPowerEnergyEfficient"], text["TurboBoostPowerCustom"] },
            SelectedIndex = powerTechnology switch
            {
                "Disable" => 0,
                "Energy Efficient" => 1,
                _ => 2
            }
        };
        technologyBox.SelectionChanged += (_, _) =>
            powerTechnology = technologyBox.SelectedIndex switch
            {
                0 => "Disable",
                1 => "Energy Efficient",
                _ => "Custom"
            };
        fields.Children.Add(technologyBox);
        UseResponsiveCards(fields, UiResources.Get<double>(UiResourceKeys.LayoutFormFieldMinWidth), maxColumns: 3);
        card.Children.Add(fields);
        card.Children.Add(Label(text["TurboPolicyDefaults"]));
    }

    private Button PrepareTurboButton(BiosImage image)
    {
        bool removable = image.TurboBoostUnlock.XeonE5V3CpuPatches.Count == image.TurboBoostUnlock.RemovableXeonE5V3CpuPatchCount &&
            image.NestedTurboBoostUnlock is not { HasXeonE5V3CpuPatch: true };
        var button = new Button
        {
            Content = text["TurboCheckInstallOrUpdate"],
            Tag = TurboCheckDriverRequest.EnsureCurrent,
            IsEnabled = !image.UefiDrivers.Incomplete && !image.TurboBoostUnlock.Incomplete &&
                image.CStateDefaults != TurboBoostCStateDefaults.Unsupported &&
                TurboCheckDriverImageUpdater.InstalledCopies(image) <= 1 && removable
        };
        button.Click += MutateTurboCheckDriver;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text["TurboCheckInstallOrUpdate"]);
        if (!removable)
            TurboWarnings.Children.Add(Notice(text["TurboPreparation"], text["TurboCheckCpuPatchBlockedHint"], InfoBarSeverity.Warning));
        return button;
    }

    private void RenderTurboBoostUnlockActions(StackPanel panel, BiosImage image)
    {
        Button primary;
        if (TurboBoostUnlockImageUpdater.HasModuleConflict(image))
        {
            TurboWarnings.Children.Add(Notice(text["TurboBoostOverview"],
                text[TurboBoostUnlockImageUpdater.ModuleConflict], InfoBarSeverity.Warning));
            primary = new Button { Content = text["TurboOpenClean"] };
            primary.Click += OpenFile;
        }
        else if (!TurboBoostSetupImageUpdater.IsPrepared(image))
        {
            panel.Children.Add(Label(text["TurboBoostPrepareImageHint"]));
            primary = PrepareTurboButton(image);
        }
        else if (TurboBoostUnlockImageUpdater.IsInstalled(image))
        {
            primary = new Button { Content = text["TurboConfigure"] };
            primary.Click += (_, _) => TurboTabs.SelectedItem = TurboSettingsTab;
        }
        else
            primary = InstallTurboButton(image);

        primary.Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle);
        primary.HorizontalAlignment = HorizontalAlignment.Left;
        var actions = TurboSection();
        actions.Children.Add(primary);
        panel.Children.Add(actions);
        if (TurboBoostUnlockImageUpdater.CanRemove(image))
        {
            var removeButton = new Button
            {
                Content = text["TurboBoostRemoveUnlock"],
                HorizontalAlignment = HorizontalAlignment.Left
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(removeButton, text["TurboBoostRemoveUnlock"]);
            removeButton.Click += async (_, _) =>
            {
                if (operation is not null || !ReferenceEquals(activeImage, image) ||
                    !TurboBoostUnlockImageUpdater.CanRemove(image)) return;
                if (!await ConfirmUndervolt(text["TurboBoostRemoveUnlock"], text["TurboBoostRemoveUnlockWarning"])) return;
                if (operation is not null || !ReferenceEquals(activeImage, image)) return;
                await RunOperation(async token =>
                {
                    string destination = temporary.NewBiosPath(TemporaryBiosArtifact.TurboBoostUnlock);
                    BiosImage updated = await Task.Run(() => TurboBoostUnlockImageUpdater.RemoveFileAsync(
                        image.FilePath, destination, image.Sha256, token), token);
                    ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost);
                    SetNotice(TurboBoostNoticeBar, text["Completed"], text["TurboBoostUnlockRemoved"],
                        InfoBarSeverity.Success);
                }, UiOperationKind.InstallingTurboBoostUnlock);
            };
            actions.Children.Add(removeButton);
        }
    }

    private static Grid TurboActions()
    {
        var row = new Grid { ColumnSpacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition());
        return row;
    }

    private Button InstallTurboButton(BiosImage image)
    {
        bool updating = TurboBoostUnlockImageUpdater.CanUpdate(image);
        string installLabel = text[updating ? "TurboBoostUpdateUnlock" : "TurboBoostInstallUnlock"];
        var installButton = new Button { Content = installLabel, HorizontalAlignment = HorizontalAlignment.Left };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(installButton, installLabel);
        installButton.Click += async (_, _) =>
        {
            if (operation is not null || !ReferenceEquals(activeImage, image) ||
                !TurboBoostSetupImageUpdater.IsPrepared(image) ||
                TurboBoostUnlockImageUpdater.HasModuleConflict(image) ||
                TurboBoostUnlockImageUpdater.IsInstalled(image) ||
                !await ConfirmRetainedVccin(image, installLabel))
            {
                return;
            }

            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.TurboBoostUnlock);
                byte tStates = tStatesDisabled switch { true => (byte)1, false => (byte)2, _ => (byte)0 };
                byte technology = powerTechnology switch
                {
                    "Disable" => (byte)1,
                    "Energy Efficient" => (byte)2,
                    "Custom" => (byte)3,
                    _ => (byte)0
                };
                BiosImage updated = await Task.Run(() => TurboBoostUnlockImageUpdater.InstallFileAsync(
                    image.FilePath, destination, image.Sha256, token, tStates, technology), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost);
                SetNotice(TurboBoostNoticeBar, text["Completed"], text["TurboBoostUnlockInstalled"], InfoBarSeverity.Success);
            }, UiOperationKind.InstallingTurboBoostUnlock);
        };
        return installButton;
    }

    private string DescribeUnlockVariant(bool checksS3) =>
        text[checksS3 ? "TurboBoostUnlockS3Variant" : "TurboBoostUnlockBootVariant"];

    private StackPanel TurboBoostCStateRequirements(TurboBoostCStateDefaults status, bool packageCStateSkipped)
    {
        var instructions = new StackPanel
        {
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing)
        };
        string statusKey = status switch
        {
            TurboBoostCStateDefaults.NeedsUpdate => "TurboBoostCStateStatus",
            TurboBoostCStateDefaults.Configured => "TurboBoostCStateConfigured",
            _ => OperationError.TurboBoostCStateUnsupported
        };
        instructions.Children.Add(Notice(text["TurboBoostCStateTitle"], text[statusKey],
            status == TurboBoostCStateDefaults.Unsupported ? InfoBarSeverity.Warning : InfoBarSeverity.Informational));
        if (packageCStateSkipped)
        {
            instructions.Children.Add(Notice(text["TurboBoostCStateTitle"],
                text["TurboBoostCStatePackageSkipped"], InfoBarSeverity.Warning));
        }
        AddRow(instructions, "Package C State limit",
            packageCStateSkipped ? text["TurboBoostCStatePackageSkipped"] : "C2 state");
        AddRow(instructions, "CPU C3 report", "Enable");
        AddRow(instructions, "CPU C6 report", "Disable");
        AddRow(instructions, "CPU C1E", "Unchanged");
        AddRow(instructions, "ACPI T-States", "Disabled");
        AddRow(instructions, "Power Technology", "Custom");
        return instructions;
    }

    private async void MutateTurboCheckDriver(object sender, RoutedEventArgs args)
    {
        _ = args;
        if (sender is Button { Tag: TurboCheckDriverRequest request })
        {
            await MutateTurboCheckDriverAsync(request);
        }
    }

    private async Task MutateTurboCheckDriverAsync(TurboCheckDriverRequest request)
    {
        if (operation is not null || activeImage is not BiosImage sourceImage)
        {
            return;
        }

        await RunOperation(async token =>
        {
            byte[] bytes = await BiosImageLoader.ReadVerifiedBytesAsync(sourceImage, token);
            if (request == TurboCheckDriverRequest.EnsureCurrent)
            {
                TurboBoostSetupPlan setupPlan = await Task.Run(
                    () => TurboBoostSetupImageUpdater.Plan(bytes, sourceImage, token, iccMax, tStatesDisabled, powerTechnology), token);
                if (!setupPlan.CanExecute)
                {
                    if (setupPlan.Reason == TurboCheckDriverReason.AlreadyCurrent)
                    {
                        SetNotice(TurboBoostNoticeBar, text["TurboCheckDriverControl"],
                            text["TurboCheckAlreadyCurrentMessage"], InfoBarSeverity.Informational);
                        return;
                    }
                    throw new InvalidDataException(setupPlan.Reason);
                }
                TemporaryBiosArtifact setupArtifact = setupPlan.DriverPlan.Mutation switch
                {
                    TurboCheckDriverMutation.Install => TemporaryBiosArtifact.TurboCheckInstall,
                    TurboCheckDriverMutation.Update => TemporaryBiosArtifact.TurboCheckUpdate,
                    TurboCheckDriverMutation.None when setupPlan.RemovesCpuPatch =>
                        TemporaryBiosArtifact.CpuPatchRemoval,
                    TurboCheckDriverMutation.None when setupPlan.UpdatesCStates =>
                        TemporaryBiosArtifact.TurboBoostPrepared,
                    TurboCheckDriverMutation.None when setupPlan.UpdatesSetup =>
                        TemporaryBiosArtifact.TurboBoostPrepared,
                    _ => throw new InvalidOperationException(setupPlan.Reason)
                };
                string setupDestination = temporary.NewBiosPath(setupArtifact);
                BiosImage setupResult = await Task.Run(
                    () => TurboBoostSetupImageUpdater.ApplyFileAsync(
                        sourceImage.FilePath, setupDestination, setupPlan, token),
                    token);
                ShowImage(setupResult, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost);
                SetNotice(TurboBoostNoticeBar, text["Completed"],
                    text["TurboBoostSetupCompletedMessage"], InfoBarSeverity.Informational);
                return;
            }

            TurboCheckDriverPlan plan = await Task.Run(
                () => TurboCheckDriverImageUpdater.Plan(bytes, sourceImage, request, token), token);
            if (!plan.CanExecute)
            {
                if (plan.Reason == TurboCheckDriverReason.AlreadyCurrent)
                {
                    SetNotice(TurboBoostNoticeBar, text["TurboCheckDriverControl"],
                        text["TurboCheckAlreadyCurrentMessage"], InfoBarSeverity.Informational);
                    return;
                }
                throw new InvalidDataException(plan.Reason);
            }

            TemporaryBiosArtifact artifact = plan.Mutation switch
            {
                TurboCheckDriverMutation.Install => TemporaryBiosArtifact.TurboCheckInstall,
                TurboCheckDriverMutation.Update => TemporaryBiosArtifact.TurboCheckUpdate,
                TurboCheckDriverMutation.Remove => TemporaryBiosArtifact.TurboCheckRemoval,
                _ => throw new InvalidOperationException(plan.Reason)
            };
            string destination = temporary.NewBiosPath(artifact);
            BiosImage updated = await Task.Run(
                () => TurboCheckDriverImageUpdater.ApplyFileAsync(
                    sourceImage.FilePath, destination, plan, token),
                token);
            ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost);
            string message = plan.Mutation switch
            {
                TurboCheckDriverMutation.Install => "TurboCheckInstalledMessage",
                TurboCheckDriverMutation.Update => "TurboCheckUpdatedMessage",
                TurboCheckDriverMutation.Remove => "TurboCheckRemovedMessage",
                _ => throw new InvalidOperationException(plan.Reason)
            };
            SetNotice(TurboBoostNoticeBar, text["Completed"], text[message], InfoBarSeverity.Success);
        }, request == TurboCheckDriverRequest.EnsureCurrent
            ? UiOperationKind.PreparingTurboBoost
            : UiOperationKind.UpdatingTurboCheckDriver);
    }

    private void ShowTurboBoostUnlockModules(StackPanel technical, TurboBoostUnlockReport report, bool nestedDxe = false)
    {
        StackPanel card = Card(technical, string.Format(
            text.Culture,
            text["CountTitleFormat"],
            text["TurboBoostUnlockModulesTitle"],
            report.Modules.Count));

        if (report.ForeignUnlockModules.Count != 0)
        {
            card.Children.Add(Notice(
                text["TurboBoostForeignUnlockWarningTitle"],
                text["TurboBoostForeignUnlockWarningMessage"],
                InfoBarSeverity.Warning));
        }
        else if (report.RetainedUnlockModules.Count != 0)
        {
            card.Children.Add(Notice(
                text["TurboBoostRetainedUnlockTitle"],
                text["TurboBoostRetainedUnlockMessage"],
                InfoBarSeverity.Success));
        }

        if (report.Modules.Count == 0)
        {
            card.Children.Add(Label(text["TurboBoostNoUnlockModules"]));
            return;
        }

        var list = new StackPanel
        {
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutCertificateListSpacing)
        };
        if (nestedDxe)
        {
            card.Children.Add(Label(text["TurboBoostNestedDxeOffsets"]));
        }
        card.Children.Add(list);
        foreach (TurboBoostUnlockModule module in report.Modules)
        {
            TurboBoostForeignRemovalPlan plan = CurrentTurboBoostForeignRemovalPlan(module);
            var content = new StackPanel
            {
                Spacing = UiResources.Get<double>(UiResourceKeys.LayoutCertificateItemSpacing)
            };
            string family = module.Families.Count == 0
                ? text["TurboBoostUnknownFamily"]
                : string.Join(text["InlineListSeparator"], module.Families);
            content.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(module.Name) ? family : $"{module.Name} · {family}",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
            AddRow(content, text["TurboBoostUnlockModuleDisposition"], text["TurboBoostUnlockDisposition" + module.Disposition]);
            AddRow(
                content,
                text["TurboBoostUnlockConfidence"],
                module.Verified ? text["TurboBoostUnlockConfidenceVerified"] : text["TurboBoostUnlockConfidenceHeuristic"]);
            content.Children.Add(Label(string.Format(
                text.Culture,
                text["TurboBoostUnlockModuleDetailsFormat"],
                module.FileGuid,
                module.VolumeOffset,
                module.FileOffset,
                module.FileSize,
                module.FfsSha256)));
            if (!nestedDxe)
            {
                AddRow(content, text["TurboBoostForeignRemovalStatus"], TurboBoostForeignRemovalStatusText(module, plan));
                AddRow(content, text["TurboBoostForeignRemovalReason"], TurboBoostForeignRemovalReasonText(module, plan));
                AddRow(content, text["TurboBoostForeignProposedAction"], TurboBoostForeignProposedActionText(module, plan));
            }
            AddRow(content, text["TurboBoostUnlockModuleEvidence"], string.Join(
                text["InlineListSeparator"],
                module.Evidence.Select(TurboBoostEvidenceText)));

            if (!nestedDxe && module.Disposition == TurboBoostUnlockModuleDisposition.Foreign &&
                plan.CanExecute &&
                plan.Operation == TurboBoostForeignRemovalOperation.RemoveInjectedFfs)
            {
                content.Children.Add(CreateForeignUnlockRemovalButton(plan));
            }

            list.Children.Add(new Border
            {
                Style = UiResources.Get<Style>(UiResourceKeys.UefiDriverBorderStyle),
                Child = content
            });
        }

    }

    private static TurboBoostForeignRemovalPlan CurrentTurboBoostForeignRemovalPlan(
        TurboBoostUnlockModule module) => module.RemovalPlan;

    private static bool PlanTargetsModule(TurboBoostForeignRemovalPlan plan, TurboBoostUnlockModule module) =>
        plan.FileGuid == module.FileGuid &&
        plan.VolumeOffset == module.VolumeOffset &&
        plan.FileOffset == module.FileOffset &&
        plan.FileSize == module.FileSize &&
        string.Equals(plan.FfsSha256, module.FfsSha256, StringComparison.OrdinalIgnoreCase);

    private string TurboBoostForeignRemovalStatusText(
        TurboBoostUnlockModule module,
        TurboBoostForeignRemovalPlan plan) => module.Disposition switch
    {
        TurboBoostUnlockModuleDisposition.Retained => text["TurboBoostForeignRemovalKeep"],
        TurboBoostUnlockModuleDisposition.Unclassified => text["TurboBoostForeignRemovalUnclassified"],
        _ => plan.Status switch
        {
            TurboBoostForeignRemovalStatus.Ready => text["TurboBoostForeignRemovalReady"],
            TurboBoostForeignRemovalStatus.RequiresBaselineByteAuthorization => text["TurboBoostForeignRemovalNeedsByteAuthorization"],
            TurboBoostForeignRemovalStatus.Unsupported => text["TurboBoostForeignRemovalBlocked"],
            _ => text["TurboBoostForeignRemovalBlocked"]
        }
    };

    private string TurboBoostForeignRemovalReasonText(
        TurboBoostUnlockModule module,
        TurboBoostForeignRemovalPlan plan)
    {
        if (module.Disposition == TurboBoostUnlockModuleDisposition.Retained)
        {
            return text["TurboBoostForeignReasonRetainedFamily"];
        }
        if (module.Disposition == TurboBoostUnlockModuleDisposition.Unclassified)
        {
            return plan.Reason == TurboBoostForeignRemovalReason.AmbiguousFamily
                ? text["TurboBoostForeignReasonAmbiguousFamily"]
                : text["TurboBoostForeignReasonUnverifiedCandidate"];
        }

        return plan.Reason switch
        {
            TurboBoostForeignRemovalReason.None => text["TurboBoostForeignReasonNone"],
            TurboBoostForeignRemovalReason.RetainedFamily => text["TurboBoostForeignReasonRetainedFamily"],
            TurboBoostForeignRemovalReason.UnverifiedCandidate => text["TurboBoostForeignReasonUnverifiedCandidate"],
            TurboBoostForeignRemovalReason.AmbiguousFamily => text["TurboBoostForeignReasonAmbiguousFamily"],
            TurboBoostForeignRemovalReason.DriverNotLocated => text["TurboBoostForeignReasonDriverNotLocated"],
            TurboBoostForeignRemovalReason.SourceAnalysisIncomplete => text["TurboBoostForeignReasonSourceAnalysisIncomplete"],
            TurboBoostForeignRemovalReason.BaselineAnalysisIncomplete => text["TurboBoostForeignReasonBaselineAnalysisIncomplete"],
            TurboBoostForeignRemovalReason.BaselineContainsUnlock => text["TurboBoostForeignReasonBaselineContainsUnlock"],
            TurboBoostForeignRemovalReason.BaselineImageMismatch => text["TurboBoostForeignReasonBaselineImageMismatch"],
            TurboBoostForeignRemovalReason.VolumeLayoutMismatch => text["TurboBoostForeignReasonVolumeLayoutMismatch"],
            TurboBoostForeignRemovalReason.ComplexTopologyChange => text["TurboBoostForeignReasonComplexTopologyChange"],
            TurboBoostForeignRemovalReason.InjectionGroupContainsNonForeignFiles => text["TurboBoostForeignReasonInjectionGroupContainsNonForeignFiles"],
            TurboBoostForeignRemovalReason.BaselineContradiction => text["TurboBoostForeignReasonBaselineContradiction"],
            TurboBoostForeignRemovalReason.BaselineTopologyEvidenceInsufficient => text["TurboBoostForeignReasonBaselineTopologyEvidenceInsufficient"],
            TurboBoostForeignRemovalReason.BaselineByteAuthorizationRequired => text["TurboBoostForeignReasonBaselineByteAuthorizationRequired"],
            TurboBoostForeignRemovalReason.MutationPlannerRejected => text["TurboBoostForeignReasonMutationPlannerRejected"],
            _ => text["TurboBoostForeignActionRequiresReview"]
        };
    }

    private string TurboBoostForeignProposedActionText(
        TurboBoostUnlockModule module,
        TurboBoostForeignRemovalPlan plan)
    {
        if (module.Disposition == TurboBoostUnlockModuleDisposition.Retained)
        {
            return text["TurboBoostForeignActionKeep"];
        }
        if (module.Disposition != TurboBoostUnlockModuleDisposition.Foreign)
        {
            return text["TurboBoostForeignActionRequiresReview"];
        }

        return plan.Operation switch
        {
            TurboBoostForeignRemovalOperation.RemoveInjectedFfs => text["TurboBoostForeignActionRemoveInjectedFfs"],
            TurboBoostForeignRemovalOperation.RestoreBaselineFfs => text["TurboBoostForeignActionRestoreBaselineFfs"],
            _ => text["TurboBoostForeignActionRequiresReview"]
        };
    }

    private Button CreateForeignUnlockRemovalButton(TurboBoostForeignRemovalPlan plan)
    {
        var button = new Button
        {
            Content = text["TurboBoostForeignRemoveButton"],
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = plan.CanExecute && plan.Operation == TurboBoostForeignRemovalOperation.RemoveInjectedFfs,
            Tag = plan
        };
        button.Click += RemoveTurboBoostForeignUnlock;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            button,
            text["TurboBoostForeignRemoveButton"]);
        return button;
    }

    private async void RemoveTurboBoostForeignUnlock(object sender, RoutedEventArgs args)
    {
        _ = args;
        if (sender is not Button { Tag: TurboBoostForeignRemovalPlan plan } ||
            !plan.CanExecute ||
            plan.Operation != TurboBoostForeignRemovalOperation.RemoveInjectedFfs ||
            operation is not null ||
            activeImage is not BiosImage sourceImage)
        {
            return;
        }

        TurboBoostUnlockModule[] matches = sourceImage.TurboBoostUnlock.ForeignUnlockModules
            .Where(module => PlanTargetsModule(plan, module))
            .ToArray();
        if (matches.Length != 1)
        {
            ShowOperationNotice(
                UiOperationKind.RemovingForeignUnlock,
                text["Error"],
                text[OperationError.TurboBoostForeignRemovalUnsupported],
                InfoBarSeverity.Error);
            return;
        }
        TurboBoostUnlockModule module = matches[0];
        string family = module.Families.Count == 0
            ? text["TurboBoostUnknownFamily"]
            : string.Join(text["InlineListSeparator"], module.Families);

        string destination = temporary.NewBiosPath(TemporaryBiosArtifact.ForeignUnlockRemoval);
        await RunOperation(async token =>
        {
            BiosImage updated = await Task.Run(
                () => TurboBoostForeignUnlockImageUpdater.RemoveInjectedFfsFileAsync(
                    sourceImage.FilePath,
                    destination,
                    plan,
                    token),
                token);
            ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost);
            SetNotice(
                TurboBoostNoticeBar,
                text["TurboBoostForeignRemovalCompletedTitle"],
                string.Format(
                    text.Culture,
                    text["TurboBoostForeignRemovalCompletedMessage"],
                    family,
                    module.FileGuid,
                    updated.Sha256),
                InfoBarSeverity.Success);
        }, UiOperationKind.RemovingForeignUnlock);
    }

    private InfoBar TurboBoostStatusNotice(TurboBoostUnlockStatus status) => status switch
    {
        TurboBoostUnlockStatus.Detected => Notice(
            text["TurboBoostDetectedTitle"],
            text["TurboBoostDetectedMessage"],
            InfoBarSeverity.Warning),
        TurboBoostUnlockStatus.Possible => Notice(
            text["TurboBoostPossibleTitle"],
            text["TurboBoostPossibleMessage"],
            InfoBarSeverity.Warning),
        TurboBoostUnlockStatus.NotDetected => Notice(
            text["TurboBoostNotDetectedTitle"],
            text["TurboBoostNotDetectedMessage"],
            InfoBarSeverity.Warning),
        _ => Notice(
            text["TurboBoostInconclusiveTitle"],
            text["TurboBoostInconclusiveMessage"],
            InfoBarSeverity.Warning)
    };

    private void ShowTurboBoostCpuPatches(StackPanel technical, TurboBoostUnlockReport report)
    {
        StackPanel card = Card(technical, string.Format(
            text.Culture,
            text["CountTitleFormat"],
            text["TurboBoostCpuPatches"],
            report.Microcodes.Count));

        IntelMicrocodeInfo[] target = report.XeonE5V3CpuPatches.ToArray();
        if (target.Length != 0)
        {
            card.Children.Add(Notice(
                text["TurboBoostCpuPatchRecommendationTitle"],
                string.Format(text.Culture, text["TurboBoostCpuPatchRecommendation"], target.Length),
                InfoBarSeverity.Warning));
        }
        else
        {
            card.Children.Add(Notice(
                text["TurboBoostCpuPatchNotFoundTitle"],
                text["TurboBoostCpuPatchNotFound"],
                InfoBarSeverity.Informational));
        }

        if (report.Microcodes.Count == 0)
        {
            card.Children.Add(Label(text["TurboBoostNoMicrocodes"]));
            return;
        }

        var list = new StackPanel
        {
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutCertificateListSpacing)
        };
        card.Children.Add(list);
        foreach (IntelMicrocodeInfo microcode in report.Microcodes)
        {
            list.Children.Add(MicrocodeItem(microcode, report.CpuPatchRemovalPlans));
        }
    }

    private Border MicrocodeItem(IntelMicrocodeInfo microcode, IReadOnlyList<CpuPatchRemovalPlan> plans)
    {
        var content = new StackPanel
        {
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutCertificateItemSpacing)
        };
        bool isTarget = TurboBoostUnlockReport.IsXeonE5V3TurboUnlockCpuPatch(microcode);
        content.Children.Add(new TextBlock
        {
            Text = string.Format(
                text.Culture,
                text["TurboBoostMicrocodeHeaderFormat"],
                ShortCpuId(microcode.ProcessorSignature),
                microcode.ProcessorFlags,
                microcode.UpdateRevision),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        content.Children.Add(Label(string.Format(
            text.Culture,
            text["TurboBoostMicrocodeDetailsFormat"],
            FullCpuId(microcode.ProcessorSignature),
            FormatMicrocodeDate(microcode),
            microcode.Size,
            microcode.Offset,
            microcode.FileGuid,
            microcode.FileOffset,
            microcode.Sha256)));

        if (isTarget)
        {
            CpuPatchRemovalPlan? plan = plans.FirstOrDefault(item =>
                item.PatchOffset == microcode.Offset &&
                string.Equals(item.PatchSha256, microcode.Sha256, StringComparison.Ordinal));
            if (plan is not null)
            {
                string planText = plan.CanApply
                    ? text["TurboBoostRemovalReady"]
                    : text["TurboBoostRemovalUnsupported"];
                string fitText = plan.FitOffset >= 0
                    ? $"0x{plan.FitOffset:X}"
                    : text["TurboBoostRemovalFitAbsent"];
                content.Children.Add(Label(string.Format(
                    text.Culture,
                    text["TurboBoostRemovalPlanFormat"],
                    planText,
                    plan.RelativePatchOffset,
                    plan.FileSize,
                    fitText,
                    plan.FitMicrocodeEntryCount)));
                AddRow(
                    content,
                    text["TurboBoostRemovalReason"],
                    text["CpuPatchRemovalReason" + plan.Reason]);

            }
        }

        return new Border
        {
            Style = UiResources.Get<Style>(UiResourceKeys.UefiDriverBorderStyle),
            Child = content
        };
    }

    private string TurboBoostCpuPatchRemovalStatusText(TurboBoostUnlockReport report)
    {
        int targetCount = report.XeonE5V3CpuPatches.Count;
        if (targetCount == 0)
        {
            return text["TurboBoostCpuPatchRemovalStatusRemoved"];
        }

        int readyCount = report.RemovableXeonE5V3CpuPatchCount;
        if (readyCount == targetCount)
        {
            return text["TurboBoostCpuPatchRemovalStatusPresentReady"];
        }
        if (readyCount > 0)
        {
            return text["TurboBoostCpuPatchRemovalStatusPresentPartial"];
        }
        return text["TurboBoostCpuPatchRemovalStatusPresentBlocked"];
    }

    private void ShowTurboBoostFindings(StackPanel technical, TurboBoostUnlockReport report, bool nestedDxe = false)
    {
        StackPanel card = Card(technical, string.Format(
            text.Culture,
            text["CountTitleFormat"],
            text["TurboBoostFindings"],
            report.Findings.Count));
        if (report.Findings.Count == 0)
        {
            card.Children.Add(Label(text["TurboBoostNoFindings"]));
            return;
        }

        var list = new StackPanel
        {
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutCertificateListSpacing)
        };
        if (nestedDxe)
        {
            card.Children.Add(Label(text["TurboBoostNestedDxeOffsets"]));
        }
        card.Children.Add(list);
        foreach (TurboBoostUnlockFinding finding in report.Findings)
        {
            var content = new StackPanel
            {
                Spacing = UiResources.Get<double>(UiResourceKeys.LayoutCertificateItemSpacing)
            };
            string family = string.IsNullOrWhiteSpace(finding.Family) ? text["TurboBoostUnknownFamily"] : finding.Family;
            content.Children.Add(new TextBlock
            {
                Text = family,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
            content.Children.Add(Label(string.Format(
                text.Culture,
                text["TurboBoostFindingDetailsFormat"],
                TurboBoostEvidenceText(finding.Evidence),
                finding.FileGuid?.ToString() ?? text["Unknown"],
                finding.VolumeOffset is long volume ? $"0x{volume:X}" : text["Unknown"],
                finding.FileOffset is long file ? $"0x{file:X}" : text["Unknown"],
                finding.Sha256)));
            if (finding.RelevantMsrs.Count != 0)
            {
                AddRow(content, text["TurboBoostRelevantMsrs"], string.Join(text["InlineListSeparator"], finding.RelevantMsrs));
            }
            string[] familyMarkers = finding.MarkerHits
                .Where(marker => !IsEmbeddedTurboBoostDiagnostic(marker))
                .ToArray();
            if (familyMarkers.Length != 0)
            {
                AddRow(content, text["TurboBoostMarkers"], string.Join(text["InlineListSeparator"], familyMarkers));
            }
            list.Children.Add(new Border
            {
                Style = UiResources.Get<Style>(UiResourceKeys.UefiDriverBorderStyle),
                Child = content
            });
        }

        string[] embeddedDiagnostics = report.Findings
            .SelectMany(finding => finding.MarkerHits)
            .Where(IsEmbeddedTurboBoostDiagnostic)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        if (embeddedDiagnostics.Length != 0)
        {
            var diagnostics = new StackPanel
            {
                Spacing = UiResources.Get<double>(UiResourceKeys.LayoutCertificateItemSpacing)
            };
            diagnostics.Children.Add(new TextBlock
            {
                Text = text["TurboBoostEmbeddedDiagnosticsExplanation"],
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
            foreach (string diagnostic in embeddedDiagnostics)
            {
                diagnostics.Children.Add(new TextBlock
                {
                    Text = diagnostic,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
            }

            card.Children.Add(new Expander
            {
                Header = Label(string.Format(
                    text.Culture,
                    text["CountTitleFormat"],
                    text["TurboBoostEmbeddedDiagnosticsTitle"],
                    embeddedDiagnostics.Length)),
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = diagnostics
            });
        }
    }

    private static bool IsEmbeddedTurboBoostDiagnostic(string value) =>
        value.StartsWith("Failure -", StringComparison.Ordinal) ||
        value.StartsWith("Success -", StringComparison.Ordinal);

    private string YesNo(bool value) => text[value ? "Yes" : "No"];

    private string TurboBoostStatusText(TurboBoostUnlockStatus status) => text["TurboBoostStatus" + status];

    private string TurboBoostEvidenceText(TurboBoostUnlockEvidenceKind evidence) => text["TurboBoostEvidence" + evidence];

    private string FormatMicrocodeDate(IntelMicrocodeInfo microcode) =>
        microcode.Date is DateOnly value
            ? value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : string.Format(CultureInfo.InvariantCulture, "0x{0:X8}", microcode.DateRaw);

    private static string ShortCpuId(uint signature) => (signature & 0xFFFF).ToString("X4", CultureInfo.InvariantCulture);

    private static string FullCpuId(uint signature) => signature.ToString("X8", CultureInfo.InvariantCulture);
}
