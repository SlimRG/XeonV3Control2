using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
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
        await Capture(TurboDiagnosticsTab, "turbo-diagnostics");
        await Capture(TurboPerformanceTab, "turbo-performance");
        var benchmarkLabels = TurboTabElements().OfType<TextBlock>().Select(label => label.Text).ToHashSet();
        string[] measurements = ["TurboBenchmarkL3Latency", "TurboBenchmarkRamBandwidth",
            "TurboBenchmarkRamLatency", "TurboBenchmarkGame"];
        if (measurements.Any(key => !benchmarkLabels.Contains(text[key])))
            throw new IOException("TurboBoost benchmark rows are incomplete.");
        TurboTabs.SelectedItem = TurboOverviewTab;
    }
}
