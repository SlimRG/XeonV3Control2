using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private const string TurboComparisonValue = "TurboBoostComparisonV1";
    private TurboBoostComparison? turboComparison;
    private string? turboTelemetrySummary;

    private TurboBoostComparison ReadTurboComparison()
    {
        if (turboComparison is not null) return turboComparison;
        if (settingsPersistenceEnabled)
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(ApplicationIdentity.SettingsRegistryPath);
                if (key?.GetValue(TurboComparisonValue) is string json &&
                    JsonSerializer.Deserialize<TurboBoostComparison>(json) is { } saved)
                {
                    turboComparison = new(saved.Before is { IsValid: true } ? saved.Before : null,
                        saved.After is { IsValid: true } ? saved.After : null);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or JsonException)
            {
                AppLog.Error(error);
            }
        }
        return turboComparison ??= new(null, null);
    }

    private void SaveTurboComparison(TurboBoostComparison comparison)
    {
        if (settingsPersistenceEnabled)
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(ApplicationIdentity.SettingsRegistryPath, writable: true)
                ?? throw new IOException(OperationError.SettingsStorage);
            key.SetValue(TurboComparisonValue, JsonSerializer.Serialize(comparison), RegistryValueKind.String);
        }
        turboComparison = comparison;
    }

    private static string BenchmarkHardwareKey()
    {
        // Registry data belongs to this Windows installation; include the enumerated CPU model/identity.
        using RegistryKey root = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor")
            ?? throw new InvalidDataException(OperationError.TurboBoostBenchmarkInvalid);
        var processors = new List<string>();
        foreach (string name in root.GetSubKeyNames().OrderBy(value => value, StringComparer.Ordinal))
        {
            using RegistryKey? cpu = root.OpenSubKey(name);
            if (cpu is null || cpu.GetValue("ProcessorNameString") is not string model || cpu.GetValue("Identifier") is not string id)
                throw new InvalidDataException(OperationError.TurboBoostBenchmarkInvalid);
            processors.Add(model.Trim() + "|" + id);
        }
        if (processors.Count == 0) throw new InvalidDataException(OperationError.TurboBoostBenchmarkInvalid);
        return string.Join(";", processors);
    }

    private void ShowTurboBoostComparison()
    {
        StackPanel card = Card(TurboPerformance, text["TurboCompareTitle"]);
        var panel = new StackPanel { Spacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing) };
        card.Children.Add(panel);
        RenderTurboBoostComparison(panel);
    }

    private void RenderTurboBoostComparison(StackPanel panel)
    {
        panel.Children.Clear();
        panel.Children.Add(Label(text["TurboCompareHint"]));
        TurboBoostComparison comparison = ReadTurboComparison();
        panel.Children.Add(ComparisonTable(comparison));
        panel.Children.Add(Label(text["TurboScoreUnits"]));
        panel.Children.Add(Label(text["TurboBenchmarkExtendedHint"]));
        if (comparison.Before is not null) AddRow(panel, text["TurboBefore"], BenchmarkDate(comparison.Before));
        if (comparison.After is not null) AddRow(panel, text["TurboAfter"], BenchmarkDate(comparison.After));
        string powerLimitsHelp = text["TurboPowerLimitsHelp"];
        string TelemetryText(string? readings) => string.IsNullOrEmpty(readings)
            ? powerLimitsHelp
            : readings + "\n" + powerLimitsHelp;

        var telemetry = Label(TelemetryText(turboTelemetrySummary));
        telemetry.Name = "TurboTelemetry";
        panel.Children.Add(telemetry);
        if (comparison.Before is not null && comparison.After is not null && !comparison.CanCompare)
            panel.Children.Add(Notice(text["TurboCompareTitle"], text["TurboCompareMismatch"], InfoBarSeverity.Warning));
        else if (!comparison.CanCompare)
            panel.Children.Add(Label(text["TurboCompareMissing"]));
        Grid actions = TurboActions();
        panel.Children.Add(actions);
        foreach (bool before in new[] { true, false })
        {
            string label = text[before ? "TurboCompareBefore" : "TurboCompareAfter"];
            var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            button.Click += async (_, _) =>
            {
                if (operation is not null) return;
                await RunOperation(async token =>
                {
                    using var sampleCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    IProgress<string> sampleProgress = new Progress<string>(value =>
                    {
                        if (!token.IsCancellationRequested) telemetry.Text = TelemetryText(value);
                    });
                    Task<string?> sampler = Task.Run(async () =>
                    {
                        try
                        {
                            using ThrottleStopDriver driver = ThrottleStopDriver.Open(cancellationToken: sampleCts.Token);
                            var reader = new CpuTelemetryReader(driver);
                            string last = string.Empty;
                            while (!sampleCts.IsCancellationRequested)
                            {
                                last = FormatTelemetry(reader.Read());
                                sampleProgress.Report(last);
                                await Task.Delay(750, sampleCts.Token);
                            }
                            return last;
                        }
                        catch (OperationCanceledException)
                        {
                            return null;
                        }
                        catch (Exception error)
                        {
                            AppLog.Error(error);
                            return null;
                        }
                    }, CancellationToken.None);
                    TurboBoostBenchmarkResult measured;
                    string hardware = BenchmarkHardwareKey();
                    try
                    {
                        var progress = new Progress<double>(value =>
                        {
                            if (!token.IsCancellationRequested && currentOperationKind == UiOperationKind.MeasuringTurboBoostComparison)
                                Progress.Value = value * UiDesign.ProgressPercentageScale;
                        });
                        measured = await TurboBoostBenchmarkWindows.RunAsync(progress, token);
                    }
                    finally
                    {
                        sampleCts.Cancel();
                    }
                    string? telemetryResult = await sampler;
                    if (!string.IsNullOrWhiteSpace(telemetryResult))
                    {
                        turboTelemetrySummary = telemetryResult;
                        telemetry.Text = TelemetryText(telemetryResult);
                    }
                    token.ThrowIfCancellationRequested();
                    string runtime = $"{RuntimeInformation.FrameworkDescription} | {RuntimeInformation.OSDescription} | {RuntimeInformation.ProcessArchitecture}";
                    var measurement = new TurboBoostMeasurement(hardware, runtime, measured);
                    if (!measurement.IsValid) throw new InvalidDataException(OperationError.TurboBoostBenchmarkInvalid);
                    TurboBoostComparison previous = ReadTurboComparison();
                    SaveTurboComparison(before ? previous with { Before = measurement } : previous with { After = measurement });
                    RenderTurboBoostComparison(panel);
                    SetNotice(TurboBoostNoticeBar, text["Completed"], text["TurboCompareSaved"], InfoBarSeverity.Success);
                }, UiOperationKind.MeasuringTurboBoostComparison);
            };
            Grid.SetColumn(button, before ? 0 : 1);
            actions.Children.Add(button);
        }
    }

    private string FormatTelemetry(IReadOnlyList<CpuTelemetryPackage> samples) =>
        string.Join(" · ", samples.Select(sample => string.Format(text.Culture, text["TurboTelemetryFormat"],
            $"CPU{sample.PackageId}",
            sample.TemperatureC?.ToString(text.Culture) ?? "—",
            sample.PowerWatts?.ToString("0", text.Culture) ?? "—",
            sample.Pl1Watts?.ToString("0", text.Culture) ?? "—",
            sample.Pl2Watts?.ToString("0", text.Culture) ?? "—")));

    private string BenchmarkDate(TurboBoostMeasurement measurement)
    {
        TurboBoostBenchmarkResult result = measurement.Result;
        string date = string.Format(text.Culture, text["TurboBenchmarkDate"],
            result.MeasuredAt.ToLocalTime().ToString("g", text.Culture), result.WorkloadVersion, result.LogicalProcessors);
        if (result.ElapsedMilliseconds is int elapsed)
            date += " · " + string.Format(text.Culture, text["TurboBenchmarkDuration"], elapsed / 1_000d);
        if (result.Topology is { } topology)
        {
            date += "\n" + string.Format(text.Culture, text["TurboBenchmarkTopology"], topology.Packages, topology.NumaNodes);
            if (result.Memory is not null && topology.MemoryTarget is { } memory)
            {
                date += " · " + string.Format(text.Culture, text["TurboBenchmarkPinned"], memory.Group, memory.Cpu,
                    Size(memory.L3WorkingSetBytes), Size(memory.RamWorkingSetBytes));
            }
        }
        return date;

        string Size(int bytes) => bytes == 0 ? "—" : (bytes / 1_048_576d).ToString("N2", text.Culture);
    }

    private Grid ComparisonTable(TurboBoostComparison comparison)
    {
        var table = new Grid
        {
            RowSpacing = UiResources.Get<double>(UiResourceKeys.LayoutDynamicCardSpacing),
            ColumnSpacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing)
        };
        string[] headings = [text["TurboTest"], text["TurboBefore"], text["TurboAfter"], text["TurboGain"]];
        for (int column = 0; column < headings.Length; column++)
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(column == 0 ? 2 : 1, GridUnitType.Star) });
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int column = 0; column < headings.Length; column++) AddCell(column, headings[column]);

        AddScore("TurboBoostScalarSingle", result => result.ScalarSingle);
        AddScore("TurboBoostScalarMulti", result => result.ScalarMulti);
        AddScore("TurboBoostAvx2Single", result => result.Avx2Single);
        AddScore("TurboBoostAvx2Multi", result => result.Avx2Multi);
        AddMetric("TurboBenchmarkL3Latency", result => result.Memory?.L3LatencyNs, comparison.CanCompareMemory, lowerIsBetter: true);
        AddMetric("TurboBenchmarkRamBandwidth", result => result.Memory?.RamReadGbps, comparison.CanCompareMemory);
        AddMetric("TurboBenchmarkRamLatency", result => result.Memory?.RamLatencyNs, comparison.CanCompareMemory, lowerIsBetter: true);
        AddMetric("TurboBenchmarkGame", result => result.GameStepsPerSecond, comparison.CanCompare);
        return table;

        void AddScore(string key, Func<TurboBoostBenchmarkResult, TurboBoostBenchmarkScore?> select)
        {
            TurboBoostBenchmarkScore? before = comparison.Before is { } first ? select(first.Result) : null;
            TurboBoostBenchmarkScore? after = comparison.After is { } second ? select(second.Result) : null;
            double? gain = comparison.CanCompare ? TurboBoostComparison.GainPercent(before, after) : null;
            AddRowCells(key, Score(before), Score(after), gain, ScoreDetail(before), ScoreDetail(after));
        }

        void AddMetric(string key, Func<TurboBoostBenchmarkResult, TurboBoostBenchmarkMetric?> select,
            bool comparable, bool lowerIsBetter = false)
        {
            TurboBoostBenchmarkMetric? before = comparison.Before is { } first ? select(first.Result) : null;
            TurboBoostBenchmarkMetric? after = comparison.After is { } second ? select(second.Result) : null;
            double? gain = comparable ? TurboBoostComparison.GainPercent(before, after, lowerIsBetter) : null;
            AddRowCells(key, FormatValue(before?.Value), FormatValue(after?.Value), gain,
                MetricDetail(before), MetricDetail(after));
        }

        void AddRowCells(string key, string before, string after, double? gain, string? beforeDetail, string? afterDetail)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            AddCell(0, text[key]);
            AddCell(1, before, beforeDetail);
            AddCell(2, after, afterDetail);
            AddCell(3, gain is double percent ? percent.ToString("+0.0;-0.0;0.0", text.Culture) + "%" : "—");
        }

        string FormatValue(double? value) => value?.ToString("N2", text.Culture) ?? "—";
        string Score(TurboBoostBenchmarkScore? score) => FormatValue(score?.IterationsPerSecond / 1_000_000d);
        string? ScoreDetail(TurboBoostBenchmarkScore? score) => score is null ? null :
            string.Format(text.Culture, text["TurboBoostBenchmarkScore"],
                score.IterationsPerSecond / 1_000_000d, score.SpreadPercent / 100d);
        string? MetricDetail(TurboBoostBenchmarkMetric? metric) => metric is null ? null :
            string.Format(text.Culture, text["TurboBenchmarkMetricSpread"], metric.SpreadPercent / 100d);

        void AddCell(int column, string value, string? detail = null)
        {
            int row = table.RowDefinitions.Count - 1;
            var cell = Label(value);
            if (column != 0) cell.TextAlignment = TextAlignment.Right;
            if (detail is not null)
            {
                ToolTipService.SetToolTip(cell, detail);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(cell, detail);
            }
            if (row != 0 && column != 0)
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cell, $"{headings[column]} · {value}");
            Grid.SetColumn(cell, column);
            Grid.SetRow(cell, row);
            table.Children.Add(cell);
        }
    }
}
