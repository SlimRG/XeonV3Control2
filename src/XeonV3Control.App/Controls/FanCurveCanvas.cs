using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using XeonV3Control.Core;

namespace XeonV3Control.App;

/// <summary>
/// Graphical editor for a fan curve. Geometry, hit-testing and validation live
/// in <see cref="FanCurveEditor"/>; this control only draws and forwards input.
/// </summary>
internal sealed class FanCurveCanvas : Canvas
{
    private const double HandleRadius = 12;
    internal static Windows.UI.Color CurveColor => Colors.SeaGreen;
    internal static Windows.UI.Color CriticalColor => Colors.IndianRed;
    private readonly FanCurveEditor editor;
    private int? dragging;

    public FanCurveCanvas(FanCurveEditor editor)
    {
        this.editor = editor ?? throw new ArgumentNullException(nameof(editor));
        Background = new SolidColorBrush(Colors.Transparent);
        SizeChanged += (_, _) => Redraw();
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += OnReleased;
        PointerCaptureLost += (_, _) => dragging = null;
    }

    public event Action<FanCurve>? CurveChanged;

    public FanCurveEditor Editor => editor;

    private void Redraw()
    {
        Children.Clear();
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        var grid = new SolidColorBrush(Colors.Gray) { Opacity = 0.25 };
        for (int duty = 0; duty <= 100; duty += 25)
        {
            double y = height * (1 - duty / 100.0);
            Children.Add(new Line { X1 = 0, Y1 = y, X2 = width, Y2 = y, Stroke = grid, StrokeThickness = 1 });
        }

        var line = new Polyline { Stroke = new SolidColorBrush(CurveColor), StrokeThickness = 2.5 };
        foreach (FanCurvePoint point in editor.Curve.Points)
        {
            (double x, double y) = editor.Plot(point, width, height);
            line.Points.Add(new Point(x, y));
        }
        Children.Add(line);

        var critical = new Line
        {
            X1 = width * editor.Curve.CriticalTemperature / FanCurveEditor.MaximumTemperature,
            Y1 = 0, X2 = width * editor.Curve.CriticalTemperature / FanCurveEditor.MaximumTemperature, Y2 = height,
            Stroke = new SolidColorBrush(CriticalColor), StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 3 }
        };
        Children.Add(critical);

        for (int i = 0; i < editor.Curve.Points.Count; i++)
        {
            (double x, double y) = editor.Plot(editor.Curve.Points[i], width, height);
            var handle = new Ellipse
            {
                Width = 10, Height = 10, Fill = new SolidColorBrush(CurveColor),
                Stroke = new SolidColorBrush(Colors.White), StrokeThickness = 1.5
            };
            SetLeft(handle, x - handle.Width / 2);
            SetTop(handle, y - handle.Height / 2);
            Children.Add(handle);

            var number = new TextBlock
            {
                Text = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                TextAlignment = TextAlignment.Center,
                IsHitTestVisible = false,
                Width = 20
            };
            SetLeft(number, Math.Clamp(x - number.Width / 2, 0, Math.Max(0, width - number.Width)));
            SetTop(number, Math.Clamp(y < 26 ? y + 7 : y - 26, 0, Math.Max(0, height - 22)));
            Children.Add(number);
        }
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        Point position = e.GetCurrentPoint(this).Position;
        dragging = editor.HitTest(position.X, position.Y, ActualWidth, ActualHeight, HandleRadius);
        if (dragging is not null) CapturePointer(e.Pointer);
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (dragging is not int index) return;
        Point position = e.GetCurrentPoint(this).Position;
        int temperature = (int)Math.Round(position.X * FanCurveEditor.MaximumTemperature / ActualWidth);
        int duty = (int)Math.Round((1 - position.Y / ActualHeight) * FanCurve.MaximumDuty);
        if (!editor.Move(index, temperature, duty)) return;
        Redraw();
        CurveChanged?.Invoke(editor.Curve);
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (dragging is null) return;
        dragging = null;
        ReleasePointerCapture(e.Pointer);
    }
}
