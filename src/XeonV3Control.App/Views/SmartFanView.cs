using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private string SmartFanStatusText(SmartFanStatus status) => status switch
    {
        SmartFanStatus.Installed => text["SmartFanInstalled"],
        SmartFanStatus.Available => text["SmartFanAvailable"],
        SmartFanStatus.Conflict => text["SmartFanConflict"],
        _ => text["SmartFanUnsupported"]
    };

    private static bool SmartFanNeedsS3InstallWarning(BiosImage image) =>
        image.Personalization.SmartFan == SmartFanStatus.Available &&
        image.SleepSupport.State == PlatformSleepSupport.Supported;

    private void ShowSmartFanCard(SmartFanStatus status)
    {
        StackPanel card = Card(PersonalizationResults, text["SmartFanTitle"]);
        AddRow(card, text["Status"], SmartFanStatusText(status));
        if (status is not (SmartFanStatus.Available or SmartFanStatus.Installed) ||
            activeImage is not BiosImage image) return;

        if (SmartFanNeedsS3InstallWarning(image))
            card.Children.Add(Notice(text["SmartFanTitle"], text["SmartFanS3NotInstalledWarning"],
                InfoBarSeverity.Warning));
        card.Children.Add(Label(text["SmartFanScope"]));
        bool install = status == SmartFanStatus.Available;
        string action = text[install ? "SmartFanInstall" : "SmartFanRemove"];
        var actionButton = new Button
        {
            Content = action,
            HorizontalAlignment = install ? HorizontalAlignment.Left : HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(actionButton, action);
        actionButton.Click += async (_, _) => await ChangeSmartFanAsync(image, install);
        if (install)
        {
            card.Children.Add(actionButton);
            return;
        }

        // The curve is editable only after the module is installed in the image.
        FanCurve curve = FanCurve.Create([new(30, 20), new(45, 35), new(60, 50), new(75, 70), new(85, 85)], 90);
        if (image.FilePath is string path && File.Exists(path))
        {
            try
            {
                if (SmartFanImageUpdater.TryReadCurve(File.ReadAllBytes(path), image, out FanCurve stored))
                    curve = stored;
            }
            catch (IOException) { }
        }
        var editor = new FanCurveEditor(curve);
        var chart = new FanCurveCanvas(editor) { Height = 160 };
        AutomationProperties.SetName(chart, text["SmartFanChartAxes"]);
        card.Children.Add(Label(text["SmartFanChartAxes"]));
        card.Children.Add(chart);
        card.Children.Add(FanCurveLegend(FanCurveCanvas.CurveColor, text["SmartFanChartCurve"], dashed: false));
        card.Children.Add(FanCurveLegend(FanCurveCanvas.CriticalColor,
            string.Format(text.Culture, text["SmartFanChartCritical"], editor.Curve.CriticalTemperature), dashed: true));
        var points = new Grid { Name = "SmartFanCurvePoints" };
        foreach (FanCurvePoint point in editor.Curve.Points)
        {
            points.Children.Add(Label(string.Empty));
        }
        UseResponsiveCards(points, minCardWidth: 152, maxColumns: 5);
        void UpdatePoints(FanCurve current)
        {
            for (int i = 0; i < current.Points.Count; i++)
            {
                FanCurvePoint point = current.Points[i];
                ((TextBlock)points.Children[i]).Text = string.Format(text.Culture, text["SmartFanChartPoint"],
                    i + 1, point.Temperature, point.Duty);
            }
        }
        UpdatePoints(editor.Curve);
        chart.CurveChanged += UpdatePoints;
        card.Children.Add(points);
        var save = new Button
        {
            Content = text["SmartFanSaveCurve"],
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(save, text["SmartFanSaveCurve"]);
        save.Click += async (_, _) => await SaveFanCurveAsync(image, editor);
        var actions = new Grid
        {
            Name = "SmartFanCurveActions",
            ColumnSpacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing)
        };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.Children.Add(save);
        Grid.SetColumn(actionButton, 1);
        actions.Children.Add(actionButton);
        card.Children.Add(actions);
    }

    private static StackPanel FanCurveLegend(Windows.UI.Color color, string caption, bool dashed)
    {
        var swatch = new Line
        {
            X2 = 24,
            StrokeThickness = 2,
            Stroke = new SolidColorBrush(color),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (dashed)
        {
            swatch.StrokeDashArray = new DoubleCollection { 4, 3 };
        }
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { swatch, Label(caption) } };
    }

    private async Task ChangeSmartFanAsync(BiosImage image, bool install)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image)) return;
        try
        {
            if (install)
            {
                var dialog = new ContentDialog
                {
                    Title = text["SmartFanTitle"],
                    Content = Label(text["SmartFanScope"]),
                    PrimaryButtonText = text["SmartFanInstall"],
                    CloseButtonText = text["Cancel"],
                    DefaultButton = ContentDialogButton.Close
                };
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary ||
                    operation is not null || !ReferenceEquals(activeImage, image)) return;
            }

            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.UefiDriverUpdate);
                BiosImage updated = await Task.Run(() => SmartFanImageUpdater.SetInstalledAsync(
                    image.FilePath, destination, image.Sha256, install, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Personalization);
                SetNotice(PersonalizationNoticeBar, text["Completed"],
                    text[install ? "SmartFanInstalledMessage" : "SmartFanRemovedMessage"], InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingSmartFan);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.UpdatingSmartFan, error);
        }
    }

    private async Task SaveFanCurveAsync(BiosImage image, FanCurveEditor editor)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image)) return;
        try
        {
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.UefiDriverUpdate);
                BiosImage updated = await Task.Run(() => SmartFanImageUpdater.SetCurveAsync(
                    image.FilePath, destination, image.Sha256, editor.Curve, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Personalization);
                SetNotice(PersonalizationNoticeBar, text["Completed"],
                    text["SmartFanCurveSaved"], InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingSmartFan);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.UpdatingSmartFan, error);
        }
    }

    private void CheckSmartFanCard()
    {
        StackPanel card = PersonalizationResults.Children.OfType<Border>()
            .Select(border => border.Child).OfType<StackPanel>()
            .Single(panel => panel.Children.FirstOrDefault() is TextBlock title && title.Text == text["SmartFanTitle"]);
        SmartFanStatus status = activeImage?.Personalization.SmartFan ?? SmartFanStatus.Unsupported;
        bool expectS3Warning = activeImage is BiosImage active && SmartFanNeedsS3InstallWarning(active);
        bool hasS3Warning = card.Children.OfType<InfoBar>().Any(notice =>
            notice.Severity == InfoBarSeverity.Warning &&
            string.Equals(NoticeMessage(notice), text["SmartFanS3NotInstalledWarning"], StringComparison.Ordinal));
        if (hasS3Warning != expectS3Warning)
            throw new IOException("SmartFan S3 warning must appear only when S3 is present without the module.");
        Grid? actions = card.Children.OfType<Grid>().SingleOrDefault(grid => grid.Name == "SmartFanCurveActions");
        bool hasChart = card.Children.OfType<FanCurveCanvas>().Any();
        if (status == SmartFanStatus.Available)
        {
            Button? install = card.Children.OfType<Button>().SingleOrDefault();
            if (install is not { IsEnabled: true } || !Equals(install.Content, text["SmartFanInstall"]) ||
                hasChart || actions is not null || card.Children.OfType<Button>().Count() != 1)
            {
                throw new IOException("SmartFan must be installed before the curve becomes editable.");
            }
            return;
        }
        if (status != SmartFanStatus.Installed)
        {
            if (hasChart || actions is not null || card.Children.OfType<Button>().Any())
            {
                throw new IOException("Unavailable SmartFan must not expose curve or action buttons.");
            }
            return;
        }

        Button[] actionButtons = actions?.Children.OfType<Button>().ToArray() ?? [];
        Button? save = actionButtons.SingleOrDefault(button => Equals(button.Content, text["SmartFanSaveCurve"]));
        Button? remove = actionButtons.SingleOrDefault(button => Equals(button.Content, text["SmartFanRemove"]));
        if (!hasChart || actions is null || actionButtons.Length != 2 || save is null || remove is not { IsEnabled: true } ||
            actions.ColumnDefinitions.Count != 2)
        {
            throw new IOException("Installed SmartFan must show the curve and a single row of Save/Remove buttons.");
        }
        FanCurveEditor editor = card.Children.OfType<FanCurveCanvas>().Single().Editor;
        Grid points = card.Children.OfType<Grid>().Single(item => item.Name == "SmartFanCurvePoints");
        var expected = editor.Curve.Points.Select((point, index) => string.Format(text.Culture,
            text["SmartFanChartPoint"], index + 1, point.Temperature, point.Duty));
        if (!points.Children.OfType<TextBlock>().Select(label => label.Text).SequenceEqual(expected))
        {
            throw new IOException("SmartFan point labels do not match the editable curve.");
        }
    }
}
