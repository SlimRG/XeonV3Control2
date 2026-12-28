using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowBootLegend(StackPanel panel)
    {
        foreach (string status in new[] { "Disabled", "Good", "Warning", "Failed" })
        {
            var bitmap = new BitmapImage();
            using Stream resource = typeof(MainWindow).Assembly.GetManifestResourceStream($"TurboBoot.Badge{status}.png")
                ?? throw new InvalidDataException(status);
            using var stream = resource.AsRandomAccessStream();
            bitmap.SetSource(stream);
            var icon = new Image { Source = bitmap, Width = bitmap.PixelWidth / 2d };
            var row = new Grid { ColumnSpacing = panel.Spacing };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(icon);
            TextBlock caption = Label(text["TurboBadge" + status]);
            caption.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(caption, 1);
            row.Children.Add(caption);
            panel.Children.Add(row);
        }
        panel.Children.Add(Label(text["TurboBadgeS3"]));
    }

    private void AddCpuStateReader(BiosImage image, Panel cardHost)
    {
        StackPanel overview = Card(cardHost, text["TurboComputer"]);
        overview.Children.Add(Label(text["TurboBoostLiveHelp"]));
        StackPanel sleep = Card(TurboPerformance, text["TurboSleep"]);
        var current = TurboSection();
        var comparison = TurboSection();
        overview.Children.Add(current);
        sleep.Children.Add(comparison);
        foreach (StackPanel host in new[] { overview, sleep })
        {
            var read = new Button { Content = text["UndervoltRead"], IsEnabled = settingsPersistenceEnabled };
            read.Click += ReadState;
            host.Children.Add(read);
        }

        void Render()
        {
            current.Children.Clear();
            comparison.Children.Clear();
            comparison.Children.Add(Label(text["TurboSleepHint"]));
            if (latestCpuState is not { } sample)
            {
                current.Children.Add(Label(text["TurboClockHint"]));
                return;
            }
            if (sample.SleepCycle != completedSleepCycles)
            {
                foreach (StackPanel host in new[] { current, comparison })
                    host.Children.Add(Notice(text["UndervoltReadTitle"], text["UndervoltWakeReadRequired"], InfoBarSeverity.Warning));
                AddCpuSnapshot(comparison, sample, text["TurboBeforeSleep"]);
                return;
            }

            AddCpuSnapshot(current, sample, text["UndervoltReadTitle"]);
            current.Children.Add(Label(text["TurboClockHint"]));
            if (preSleepCpuState is not { } previous)
            {
                AddCpuSnapshot(comparison, sample, text["TurboBeforeSleep"]);
                return;
            }
            bool comparable = previous.IsComplete && sample.IsComplete &&
                previous.Readings.Select(r => r.PackageId).SequenceEqual(sample.Readings.Select(r => r.PackageId));
            bool matched = comparable && previous.Readings.Zip(sample.Readings).All(pair => pair.First.SameSettings(pair.Second));
            string verdict = !comparable ? "UndervoltWakeReadIncomplete" :
                matched ? "UndervoltWakeReadMatch" : "UndervoltWakeReadChanged";
            comparison.Children.Add(Notice(text["TurboSleep"], text[verdict],
                matched ? InfoBarSeverity.Success : InfoBarSeverity.Warning));
            AddCpuSnapshot(comparison, previous, text["TurboBeforeSleep"]);
            AddCpuSnapshot(comparison, sample, text["TurboAfterSleep"]);
        }

        async void ReadState(object sender, RoutedEventArgs args)
        {
            if (operation is not null || !settingsPersistenceEnabled || !ReferenceEquals(activeImage, image)) return;
            await RunOperation(async token =>
            {
                uint cycle = completedSleepCycles;
                var readings = await Task.Run(() => UndervoltSearch.ReadCurrent(token), token);
                token.ThrowIfCancellationRequested();
                if (cycle != completedSleepCycles) return;
                if (latestCpuState is { } previous && previous.SleepCycle != cycle)
                    preSleepCpuState = cycle - previous.SleepCycle == 1 ? previous : null;
                latestCpuState = new CpuStateSnapshot(DateTimeOffset.Now, cycle, readings);
                Render();
            }, UiOperationKind.TuningUndervolt);
        }

        refreshCpuStateReadings = Render;
        Render();
    }

    private void AddCpuSnapshot(StackPanel host, CpuStateSnapshot snapshot, string title)
    {
        string Offset(double? offset) => offset is { } measured
            ? string.Format(text.Culture, text["TurboMv"], measured) : text["UndervoltReadOffsetUnavailable"];

        AddRow(host, title, snapshot.Captured.ToString("G", text.Culture));
        for (int index = 0; index < snapshot.Readings.Length; index++)
        {
            var reading = snapshot.Readings[index];
            string ratios = reading.Ratios is { } limits
                ? string.Format(text.Culture, text["UndervoltReadRatios"],
                    limits.RatioForActiveCores(1), limits.RatioForActiveCores(limits.ReportedCoreCount),
                    text[limits.OverrideEnabled ? "UndervoltReadOverrideOn" : "UndervoltReadOverrideOff"])
                : text["UndervoltReadRatiosUnavailable"];
            string clock = reading.ActiveRatio is double multiplier
                ? string.Format(text.Culture, text["TurboClock"], multiplier, multiplier / 10)
                : text["TurboClockMissing"];
            AddRow(host, $"CPU{reading.PackageId}", string.Join(Environment.NewLine, clock, ratios,
                string.Format(text.Culture, text["TurboMeasuredOffsets"], Offset(reading.CoreMv), Offset(reading.CacheMv), Offset(reading.SaMv))));
        }
    }
}
