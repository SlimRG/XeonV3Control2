using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowTpmOverview(TpmFirmwareReport report, Panel host)
    {
        StackPanel card = Card(host, text["TpmOverview"]);
        AddRowWithHelp(card, text["TpmFirmwareStatus"], TpmFirmwareStatusText(report.Status), text["TpmFirmwareHelp"]);
        var button = new Button
        {
            Content = OverviewActionContent(text["OpenTpm"]),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        button.Click += (_, _) => NavigateTo(WorkspacePage.Tpm);
        AutomationProperties.SetName(button, text["OpenTpm"]);
        card.Children.Add(button);
    }

    private void ShowTpmDetails(TpmFirmwareReport report)
    {
        TpmResults.Children.Clear();
        int revision = ++tpmSystemStatusRevision;
        StackPanel firmware = Card(TpmResults, text["TpmFirmwareInfo"]);
        AddRow(firmware, text["TpmFirmwareStatus"], TpmFirmwareStatusText(report.Status));
        AddRow(firmware, text["TpmTransport"], report.Descriptor.Transport switch
        {
            TpmTransportHint.Lpc => "LPC",
            TpmTransportHint.Spi => "SPI",
            _ => text["NotAvailable"]
        });
        SetHelpTooltip((TextBlock)firmware.Children[0], text["TpmFirmwareHelp"]);

        StackPanel computer = Card(TpmResults, text["TpmCurrentComputerTitle"]);
        computer.Name = "TpmCurrentComputer";
        SetHelpTooltip((TextBlock)computer.Children[0], text["TpmCurrentComputerHelp"]);
        var rows = new StackPanel
        {
            Name = "TpmCurrentComputerStatus",
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutDynamicCardSpacing)
        };
        AddRow(rows, text["TpmWindowsStatus"], text["TpmChecking"]);
        AddRow(rows, text["BitLockerStatusTitle"], text["TpmChecking"]);
        computer.Children.Add(rows);
        _ = RefreshTpmComputerStatusAsync(computer, rows, revision);

        ShowTpmAh52Isolation(TpmResults);
        ShowTpmSocketMap(TpmResults);
    }

    private void ShowTpmAh52Isolation(Panel host)
    {
        var content = new StackPanel
        {
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutDynamicCardSpacing)
        };
        content.Children.Add(Label(text["TpmAh52Prerequisite"]));
        content.Children.Add(Label(text["TpmAh52Instructions"]));

        var pictures = new Grid { Name = "TpmAh52Pictures" };
        pictures.Children.Add(TpmAh52Picture(TpmAh52CpuDiagram(), text["TpmAh52CpuViewCaption"]));
        pictures.Children.Add(TpmAh52Picture(TpmAh52RowDiagram(text["TpmAh52PadLabel"]),
            text["TpmAh52PadCloseupCaption"]));
        UseResponsiveCards(pictures, UiResources.Get<double>(UiResourceKeys.LayoutOverviewCardMinWidth), maxColumns: 2);
        content.Children.Add(pictures);

        host.Children.Add(new Expander
        {
            Header = Label(text["TpmAh52Title"]),
            Content = content,
            IsExpanded = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        });
    }

    private static Border TpmAh52Picture(Canvas drawing, string caption)
    {
        var panel = new StackPanel { Spacing = UiResources.Get<double>(UiResourceKeys.LayoutCertificateItemSpacing) };
        panel.Children.Add(new Viewbox
        {
            Child = drawing,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            MaxWidth = 360,
            HorizontalAlignment = HorizontalAlignment.Left
        });
        panel.Children.Add(Label(caption));
        return new Border
        {
            Style = UiResources.Get<Style>(UiResourceKeys.CardBorderStyle),
            Padding = new Thickness(12),
            Child = panel
        };
    }

    private static Canvas TpmAh52CpuDiagram()
    {
        double width = 2 * SocketInset + 85 * SocketColumnPitch;
        double height = 2 * SocketInset + 57 * SocketRowPitch;
        var canvas = new Canvas { Width = width, Height = height };
        AutomationProperties.SetAccessibilityView(canvas, AccessibilityView.Raw);
        var outline = new Rectangle
        {
            Width = width,
            Height = height,
            RadiusX = 8,
            RadiusY = 8,
            Style = UiResources.Get<Style>("TpmSocketOutlineStyle")
        };
        canvas.Children.Add(outline);
        canvas.Children.Add(new Polygon
        {
            Points = new PointCollection
            {
                new Windows.Foundation.Point(9, 9),
                new Windows.Foundation.Point(9, 31),
                new Windows.Foundation.Point(31, 9)
            },
            Style = UiResources.Get<Style>("TpmSocketMarkerStyle")
        });

        static Point CpuCenter(SocketContact contact) => new(
            SocketInset + contact.Column * SocketColumnPitch,
            SocketInset + (57 - contact.Row) * SocketRowPitch);

        SocketContact[] contacts = SocketContacts.Value;
        DrawSocketContacts(canvas, contacts, CpuCenter, 1.8);
        SocketContact target = contacts.Single(contact => contact.Name == "AH52");
        Point point = CpuCenter(target);
        var accent = new Ellipse
        {
            Width = 10,
            Height = 10,
            Style = UiResources.Get<Style>("TpmDiagramPadSelectedStyle")
        };
        Canvas.SetLeft(accent, point.X - accent.Width / 2);
        Canvas.SetTop(accent, point.Y - accent.Height / 2);
        canvas.Children.Add(accent);
        var ring = new Ellipse
        {
            Width = 18,
            Height = 18,
            Style = UiResources.Get<Style>("TpmSocketSelectionStyle"),
            StrokeThickness = 2
        };
        Canvas.SetLeft(ring, point.X - ring.Width / 2);
        Canvas.SetTop(ring, point.Y - ring.Height / 2);
        canvas.Children.Add(ring);
        AddDiagramNumber(canvas, "7", 1, point.Y - 9);
        AddDiagramNumber(canvas, "14", point.X - 7, point.Y - 25);
        return canvas;
    }

    private static Canvas TpmAh52RowDiagram(string padLabel)
    {
        SocketContact[] row = SocketContacts.Value
            .Where(contact => 57 - contact.Row == 51)
            .OrderBy(contact => contact.Column).ToArray();
        int target = Array.FindIndex(row, contact => contact.Name == "AH52");
        if (row.Length != 43 || target != 13)
        {
            throw new InvalidDataException("LGA2011-3 CPU underside pad 14 in row 7 is not AH52.");
        }
        var canvas = new Canvas { Width = 380, Height = 108 };
        AutomationProperties.SetAccessibilityView(canvas, AccessibilityView.Raw);
        var normal = UiResources.Get<Style>("TpmDiagramPadStyle");
        var accent = UiResources.Get<Style>("TpmDiagramPadSelectedStyle");
        double Step(int index) => 18 + index * 8.2;
        for (int index = 0; index < row.Length; index++)
        {
            double x = Step(index);
            var pad = new Ellipse
            {
                Width = index == target ? 9 : 5.5,
                Height = index == target ? 9 : 5.5,
                Style = index == target ? accent : normal
            };
            Canvas.SetLeft(pad, x - pad.Width / 2);
            Canvas.SetTop(pad, 42 - pad.Height / 2);
            canvas.Children.Add(pad);
        }
        double targetX = Step(target);
        var ring = new Ellipse
        {
            Width = 18,
            Height = 18,
            Style = UiResources.Get<Style>("TpmSocketSelectionStyle"),
            StrokeThickness = 2
        };
        Canvas.SetLeft(ring, targetX - ring.Width / 2);
        Canvas.SetTop(ring, 42 - ring.Height / 2);
        canvas.Children.Add(ring);
        AddDiagramNumber(canvas, "1", 8, 17);
        AddDiagramNumber(canvas, "14", targetX - 7, 17);
        var label = new TextBlock
        {
            Text = padLabel,
            Width = 132,
            TextAlignment = TextAlignment.Center,
            FontSize = 12
        };
        Canvas.SetLeft(label, targetX - 66);
        Canvas.SetTop(label, 68);
        canvas.Children.Add(label);
        return canvas;
    }

    private static void AddDiagramNumber(Canvas canvas, string value, double x, double y)
    {
        var label = new TextBlock { Text = value, FontSize = 12, Width = 22, TextAlignment = TextAlignment.Center };
        Canvas.SetLeft(label, x);
        Canvas.SetTop(label, y);
        canvas.Children.Add(label);
    }

    private async Task RefreshTpmComputerStatusAsync(StackPanel card, StackPanel rows, int revision)
    {
        WindowsTpmReport tpmReport;
        BitLockerProtectionStatus bitLocker;
        try
        {
            (tpmReport, bitLocker) = await Task.Run(() =>
                (windowsTpmStatusProvider(), bitLockerStatusProvider()));
        }
        catch (Exception error)
        {
            AppLog.Error(error);
            tpmReport = new(WindowsTpmState.Unavailable);
            bitLocker = BitLockerProtectionStatus.Unknown;
        }

        if (revision != tpmSystemStatusRevision || currentPage != WorkspacePage.Tpm ||
            !TpmResults.Children.OfType<Border>().Any(border => ReferenceEquals(border.Child, card)))
        {
            return;
        }

        rows.Children.Clear();
        AddRowWithHelp(rows, text["TpmWindowsStatus"], TpmWindowsStatusText(tpmReport), text["TpmWindowsStatusHelp"]);
        AddRowWithHelp(rows, text["BitLockerStatusTitle"], BitLockerStatusText(bitLocker),
            text["BitLockerProtectionHelp"]);
    }

    private string TpmFirmwareStatusText(TpmFirmwareSupportStatus status) => text["TpmFirmwareStatus" + status];

    private string TpmWindowsStatusText(WindowsTpmReport report)
    {
        string specification = (report.SpecificationVersion ?? string.Empty).Split(',')[0].Trim();
        return report.State switch
        {
            WindowsTpmState.UnsupportedHost => text["TpmWindowsUnsupportedHost"],
            WindowsTpmState.Unavailable => text["TpmWindowsUnavailable"],
            WindowsTpmState.NotFound => text["TpmWindowsNotFound"],
            WindowsTpmState.Disabled => text["TpmWindowsDisabled"],
            WindowsTpmState.NotReady => text["TpmWindowsNotReady"],
            WindowsTpmState.Ready when specification.Length > 0 =>
                string.Format(text.Culture, text["TpmWindowsReadyFormat"], specification),
            WindowsTpmState.Ready => text["TpmWindowsReady"],
            _ => text["TpmWindowsUnavailable"]
        };
    }

    private string BitLockerStatusText(BitLockerProtectionStatus status) => status switch
    {
        BitLockerProtectionStatus.Encrypted => text["BitLockerEncrypted"],
        BitLockerProtectionStatus.NotEncrypted => text["BitLockerNotEncrypted"],
        _ => text["BitLockerUnknown"]
    };
}
