using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private async Task VerifyWorkspaceSmokeAsync(string outputDirectory, string imagePath)
    {
        await LoadFileAsync(imagePath);
        if (activeImage is not BiosImage original)
            throw new IOException("Image workflow failed: " + NoticeMessage(StatusBar));

        NavigateTo(WorkspacePage.TurboBoost);
        if (!TurboBoostSetupImageUpdater.IsPrepared(original))
            await MutateTurboCheckDriverAsync(TurboCheckDriverRequest.EnsureCurrent);
        if (!await VerifyManualUndervoltSaveAsync(original, outputDirectory))
            throw new IOException("Workspace smoke requires an image eligible for manual Undervolt without confirmation.");
        await VerifyWorkspaceExportAsync(outputDirectory);
    }

    private async Task<bool> VerifyManualUndervoltSaveAsync(BiosImage original, string outputDirectory)
    {
        if (activeImage is not BiosImage before ||
            TurboTabElements().OfType<Button>().SingleOrDefault(button =>
                button.Name == "TurboUndervoltSaveButton") is not { IsEnabled: true } save)
            return false;

        UndervoltProfile? installed = TurboBoostUnlockImageUpdater.InstalledUndervolt(before);
        if (manualPowerCut ||
            installed is { Enabled: true } oldProfile && !HasCommonOffsets(oldProfile))
            return false; // These configurations require interactive confirmations.

        TurboTabs.SelectedItem = TurboSettingsTab;
        await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
        Root.UpdateLayout();
        NumberBox core = TurboTabElements().OfType<NumberBox>()
            .Single(box => Equals(box.Header, text["UndervoltManualCore"]));
        NumberBox cache = TurboTabElements().OfType<NumberBox>()
            .Single(box => Equals(box.Header, text["UndervoltManualCache"]));
        NumberBox sa = TurboTabElements().OfType<NumberBox>()
            .Single(box => Equals(box.Header, text["UndervoltManualSa"]));
        int newCore = core.Value == -20 ? -25 : -20;
        UndervoltProfile expected = UndervoltProfile.CreateManual(installed, newCore, (int)cache.Value, (int)sa.Value);
        core.Value = newCore;
        await InvokeAnalysisControlAsync(save);
        await WaitForSmokeOperationAsync(() => !ReferenceEquals(activeImage, before));
        if (activeImage is not BiosImage updated || updated.Sha256 == before.Sha256 ||
            TurboBoostUnlockImageUpdater.InstalledUndervolt(updated) != expected ||
            File.Exists(Path.Combine(outputDirectory, "exported.bin")))
            throw new IOException("Manual Undervolt save did not update only the workspace image.");
        _ = await BiosImageLoader.ReadVerifiedBytesAsync(original);
        return true;
    }

    private async Task VerifyWorkspaceExportAsync(string outputDirectory)
    {
        NavigateTo(WorkspacePage.Save);
        Root.UpdateLayout();
        Button[] actions = SaveResults.Children.OfType<Border>()
            .Select(card => card.Child).OfType<StackPanel>()
            .SelectMany(panel => panel.Children.OfType<Button>()).ToArray();
        if (SavePage.Visibility != Visibility.Visible || !ReferenceEquals(ShellNavigation.SelectedItem, SaveNavigationItem) ||
            actions.SingleOrDefault(button => button.Name == "SaveBiosImageButton") is not { IsEnabled: true } export ||
            activeImage is not BiosImage imageToExport ||
            !actions.Any(button => button.Name == "FlashBiosButton" && !button.IsEnabled))
        {
            throw new IOException("Save page must expose file export and a BIOS flash action disabled during smoke tests.");
        }
        string exported = Path.Combine(outputDirectory, "exported.bin");
        if (File.Exists(exported)) throw new IOException("Unexpected firmware export before invoking Save.");
        await InvokeAnalysisControlAsync(export);
        await WaitForSmokeOperationAsync(() => File.Exists(exported));
        _ = await BiosImageLoader.ReadVerifiedBytesAsync(imageToExport with { FilePath = exported });
    }

    private async Task WaitForSmokeOperationAsync(Func<bool> completed)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(25);
        while (operation is not null || !completed())
        {
            if (DateTime.UtcNow >= deadline)
                throw new IOException("The invoked workspace save or export did not complete.");
            await Task.Delay(50);
        }
    }

    private void CheckTurboPowerLimitControls(TurboPowerLimits limits)
    {
        NumberBox[] boxes = TurboTabElements().OfType<NumberBox>().ToArray();
        NumberBox pl1 = boxes.Single(box => Equals(box.Header, text["TurboPowerLimitPl1"]));
        NumberBox pl2 = boxes.Single(box => Equals(box.Header, text["TurboPowerLimitPl2"]));
        Button apply = TurboTabElements().OfType<Button>()
            .Single(button => Equals(button.Content, text["TurboPowerLimitsApply"]));
        if (pl1.Value != limits.Pl1Watts || pl2.Value != limits.Pl2Watts || apply.IsEnabled)
            throw new IOException("The PL1 and PL2 controls must show the opened image defaults.");
    }

    private IEnumerable<FrameworkElement> TurboTabElements()
    {
        // Collapsed disclosures and inactive tabs are absent from the visual tree.
        static IEnumerable<FrameworkElement> Visit(FrameworkElement element)
        {
            yield return element;
            IEnumerable<FrameworkElement> children = element switch
            {
                Panel panel => panel.Children.OfType<FrameworkElement>(),
                Border { Child: FrameworkElement child } => [child],
                Expander { Content: FrameworkElement content } => [content],
                _ => []
            };
            foreach (FrameworkElement child in children.SelectMany(Visit)) yield return child;
        }
        return new[] { TurboBoostResults, TurboSettings, TurboPerformance, TurboDiagnostics }.SelectMany(Visit);
    }

    private async Task CheckTurboTabsAsync()
    {
        if (smokeDirectory is null || TurboTabs.TabItems.Count != 4) throw new IOException("TurboBoost tabs missing.");
        async Task Capture(TabViewItem tab, string name)
        {
            TurboTabs.SelectedItem = tab;
            ContentScroller.ChangeView(null, 0, null, true);
            string path = Path.Combine(smokeDirectory, name + ".png");
            File.WriteAllBytes(path, []);
            await UiSmoke.CaptureAsync(Root, path);
            if (!ReferenceEquals(TurboTabs.SelectedItem, tab) || tab.Content is not StackPanel { ActualWidth: > 0 })
                throw new IOException($"TurboBoost tab did not render: {name}");
        }

        await Capture(TurboOverviewTab, "turbo-overview");
        ComboBox tStatesPolicy = TurboTabElements().OfType<ComboBox>()
            .Single(combo => Equals(combo.Header, text["TurboBoostTStates"]));
        ComboBox powerPolicy = TurboTabElements().OfType<ComboBox>()
            .Single(combo => Equals(combo.Header, text["TurboBoostPowerTechnology"]));
        NumberBox iccMaxPolicy = TurboTabElements().OfType<NumberBox>()
            .Single(box => Equals(box.Header, text["TurboBoostIccMax"]));
        if (tStatesPolicy.Items.Count != 2 ||
            !Equals(tStatesPolicy.Items[0], text["TurboBoostTStatesDisable"]) ||
            !Equals(tStatesPolicy.Items[1], text["TurboBoostTStatesEnable"]) ||
            tStatesPolicy.SelectedIndex != 0 ||
            powerPolicy.Items.Count != 3 ||
            !Equals(powerPolicy.Items[0], text["TurboBoostPowerDisable"]) ||
            !Equals(powerPolicy.Items[1], text["TurboBoostPowerEnergyEfficient"]) ||
            !Equals(powerPolicy.Items[2], text["TurboBoostPowerCustom"]) ||
            powerPolicy.SelectedIndex != 2 || iccMaxPolicy.Value != 2048)
        {
            throw new IOException("TurboBoost preparation policies do not show the concrete default values.");
        }
        Expander legend = TurboBoostResults.Children.OfType<Expander>().First();
        legend.IsExpanded = true;
        Root.UpdateLayout();
        // The Diagnostics tab adds its QR image, so only require the four legend icons.
        if (TurboTabElements().OfType<Image>().Count(image =>
            image.Source is BitmapImage { PixelWidth: > 0, PixelHeight: > 0 }) < 4)
            throw new IOException("Boot legend is incomplete.");
        legend.IsExpanded = false;
        Expander technical = TurboBoostResults.Children.OfType<Expander>()
            .Single(expander => Equals(expander.Header, text["TurboTechnical"]));
        technical.IsExpanded = true;
        Root.UpdateLayout();
        await Task.Yield();
        await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds * 2);
        await (numaProfileRender ?? throw new IOException("NUMA profile card did not load."));
        var technicalLabels = TurboTabElements().OfType<TextBlock>().Select(label => label.Text).ToHashSet();
        if (!technicalLabels.Contains(text["NumaTopologyTitle"]) ||
            !technicalLabels.Contains(text["NumaTopologyEarlySnoop"]) ||
            !technicalLabels.Contains(text["NumaTopologyUnsupported"]) ||
            TurboTabElements().OfType<Button>().Any(button =>
                Equals(button.Content, text["NumaTopologyApply"]) ||
                Equals(button.Content, text["NumaTopologyApplySingle"])))
        {
            throw new IOException("NUMA profile card is incomplete or allows preparation without an active IntelSetup record.");
        }
        technical.IsExpanded = false;
        await Capture(TurboSettingsTab, "turbo-settings");
        if (TurboTabElements().OfType<TextBlock>().Any(label => label.Text == text["TurboS3Title"]))
        {
            throw new IOException("The S3 Undervolt recovery card must not be rendered because S3 is embedded automatically.");
        }
        await Capture(TurboDiagnosticsTab, "turbo-diagnostics");
        if (TurboDiagnostics.Children.Count == 0 ||
            TurboDiagnostics.Children[0] is not Border { Child: StackPanel system } ||
            system.Name != "DiagnosticsSystemCard" ||
            TurboDiagnostics.Children.Count < 2 ||
            TurboDiagnostics.Children[1] is not Border { Child: StackPanel manual } ||
            manual.Name != "DiagnosticsManualCard" ||
            TurboTabElements().OfType<StackPanel>().Any(panel => panel.Name == "DiagnosticsFormatted") ||
            !system.Children.OfType<Image>().Any() &&
                !system.Children.OfType<TextBlock>().Any(label => label.Text == text["DiagnosticsBootMissing"]))
        {
            throw new IOException("Diagnostics must show system QR/diagnostics first and a separate manual QR card below.");
        }
        await Capture(TurboPerformanceTab, "turbo-performance");
        var benchmarkLabels = TurboTabElements().OfType<TextBlock>().Select(label => label.Text).ToHashSet();
        string[] measurements = ["TurboBenchmarkL3Latency", "TurboBenchmarkRamBandwidth",
            "TurboBenchmarkRamLatency", "TurboBenchmarkGame"];
        if (measurements.Any(key => !benchmarkLabels.Contains(text[key])))
            throw new IOException("TurboBoost benchmark rows are incomplete.");
        if (!TurboTabElements().OfType<TextBlock>().Any(label =>
                label.Name == "TurboTelemetry" && label.Text.Contains(text["TurboPowerLimitsHelp"], StringComparison.Ordinal)))
            throw new IOException("TurboBoost telemetry must explain PL1 and PL2.");
        TurboTabs.SelectedItem = TurboOverviewTab;
    }
}
