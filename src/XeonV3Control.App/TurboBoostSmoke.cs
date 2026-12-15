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
        return new[] { TurboBoostResults, TurboSettings, TurboPerformance }.SelectMany(Visit);
    }

    private async Task CheckTurboTabsAsync()
    {
        if (smokeDirectory is null || TurboTabs.TabItems.Count != 3) throw new IOException("TurboBoost tabs missing.");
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
        if (TurboTabElements().OfType<Image>().Count(image =>
            image.Source is BitmapImage { PixelWidth: > 0, PixelHeight: > 0 }) != 4)
            throw new IOException("Boot legend is incomplete.");
        legend.IsExpanded = false;
        await Capture(TurboSettingsTab, "turbo-settings");
        ComboBox mode = TurboTabElements().OfType<ComboBox>().Single(box => Equals(box.Header, text["TurboDisplayMode"]));
        ComboBox duration = TurboTabElements().OfType<ComboBox>().Single(box => Equals(box.Header, text["TurboDuration"]));
        int original = mode.SelectedIndex;
        foreach (int index in new[] { 1, 0, 1, original })
        {
            mode.SelectedIndex = index;
            if ((duration.Visibility == Visibility.Visible) != (index == 0) ||
                bootAppearance.Compact != (index == 1))
                throw new IOException("Invalid boot duration visibility.");
        }
        await Capture(TurboPerformanceTab, "turbo-performance");
        TurboTabs.SelectedItem = TurboOverviewTab;
    }
}
