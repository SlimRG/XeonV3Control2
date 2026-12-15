using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private const string TurboComparisonValue = "TurboBoostComparisonV1";
    private TurboBoostComparison? turboComparison;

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
        if (comparison.Before is not null) AddRow(panel, text["TurboBefore"], BenchmarkDate(comparison.Before));
        if (comparison.After is not null) AddRow(panel, text["TurboAfter"], BenchmarkDate(comparison.After));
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
                    string hardware = BenchmarkHardwareKey();
                    var progress = new Progress<double>(value =>
                    {
                        if (!token.IsCancellationRequested && currentOperationKind == UiOperationKind.MeasuringTurboBoostComparison)
                            Progress.Value = value * UiDesign.ProgressPercentageScale;
                    });
                    TurboBoostBenchmarkResult measured = await Task.Run(() => TurboBoostBenchmark.RunAsync(progress, token), token);
                    token.ThrowIfCancellationRequested();
                    var measurement = new TurboBoostMeasurement(hardware, RuntimeInformation.FrameworkDescription, measured);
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

    private string BenchmarkDate(TurboBoostMeasurement? measurement) => measurement is null ? text["NotAvailable"] :
        $"{measurement.Result.MeasuredAt.ToLocalTime().ToString("g", text.Culture)} · {measurement.Result.LogicalProcessors.ToString("N0", text.Culture)}";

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
        return table;

        void AddScore(string key, Func<TurboBoostBenchmarkResult, TurboBoostBenchmarkScore?> select)
        {
            TurboBoostBenchmarkScore? before = comparison.Before is { } first ? select(first.Result) : null;
            TurboBoostBenchmarkScore? after = comparison.After is { } second ? select(second.Result) : null;
            double? gain = comparison.CanCompare ? TurboBoostComparison.GainPercent(before, after) : null;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            AddCell(0, text[key]);
            AddCell(1, Score(before), before);
            AddCell(2, Score(after), after);
            AddCell(3, gain is double percent ? percent.ToString("+0.0;-0.0;0.0", text.Culture) + "%" : "—");
        }

        string Score(TurboBoostBenchmarkScore? score) =>
            score is null ? "—" : (score.IterationsPerSecond / 1_000_000d).ToString("N2", text.Culture);

        void AddCell(int column, string value, TurboBoostBenchmarkScore? score = null)
        {
            int row = table.RowDefinitions.Count - 1;
            var cell = Label(value);
            if (column != 0) cell.TextAlignment = TextAlignment.Right;
            if (score is not null)
            {
                string detail = string.Format(text.Culture, text["TurboBoostBenchmarkScore"],
                    score.IterationsPerSecond / 1_000_000d, score.SpreadPercent / 100d);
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
