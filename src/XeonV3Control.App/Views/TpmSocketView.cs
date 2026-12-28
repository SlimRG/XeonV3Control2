using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private const double SocketColumnPitch = 5;
    private const double SocketRowPitch = 8.66;
    private const double SocketInset = 20;
    private const double SocketHitRadius = 5;
    private static readonly Lazy<SocketContact[]> SocketContacts = new(LoadSocketContacts);

    private enum SocketContactKind { Ground, Power, Interface, Other }

    private sealed record SocketContact(int Column, int Row, string Name, string Signal, SocketContactKind Kind)
    {
        public Point Center => new(SocketInset + Column * SocketColumnPitch, SocketInset + Row * SocketRowPitch);
    }

    private void ShowTpmSocketMap(Panel parent)
    {
        StackPanel card = Card(parent, text["TpmSocketTitle"]);
        card.Name = "TpmSocketMap";
        card.Children.Add(Label(text["TpmSocketTopView"]));
        card.Children.Add(Label(text["TpmSocketScope"]));

        SocketContact[] contacts = SocketContacts.Value;
        var query = new TextBox
        {
            Header = text["TpmSocketContact"],
            PlaceholderText = text["TpmSocketContactExample"],
            MaxLength = 8
        };
        var find = new Button { Content = text["TpmSocketFind"], HorizontalAlignment = HorizontalAlignment.Left };
        var suggestions = new StackPanel
        {
            Name = "TpmSocketSuggestions",
            Spacing = 4,
            Visibility = Visibility.Collapsed
        };
        TextBlock selection = Label(text["TpmSocketSelect"]);
        selection.Name = "TpmSocketSelection";
        AutomationProperties.SetLiveSetting(selection, AutomationLiveSetting.Polite);

        var detail = new Canvas { Width = 208, Height = 144 };
        var zoom = new Viewbox
        {
            Child = detail,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAccessibilityView(zoom, AccessibilityView.Raw);

        var tools = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Top,
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutDynamicCardSpacing),
            Children = { query, find, suggestions, selection, zoom }
        };
        foreach (SocketContactKind kind in new[]
                 { SocketContactKind.Ground, SocketContactKind.Power, SocketContactKind.Interface })
        {
            var dot = new Ellipse { Width = 10, Height = 10, Fill = SocketContactBrush(kind) };
            AutomationProperties.SetAccessibilityView(dot, AccessibilityView.Raw);
            tools.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing),
                Children = { dot, Label(text["TpmSocket" + kind]) }
            });
        }

        // The staggered grid matches the top view in Intel 330786-003, figure 8.
        var canvas = new Canvas
        {
            Width = 2 * SocketInset + 85 * SocketColumnPitch,
            Height = 2 * SocketInset + 57 * SocketRowPitch,
            Background = new SolidColorBrush(Colors.Transparent)
        };
        var outline = new Rectangle
        {
            Width = canvas.Width,
            Height = canvas.Height,
            Style = UiResources.Get<Style>("TpmSocketOutlineStyle"),
            RadiusX = 8,
            RadiusY = 8,
            IsHitTestVisible = false
        };
        canvas.Children.Add(outline);
        canvas.Children.Add(new Polygon
        {
            Points = new PointCollection
            {
                new(9, canvas.Height - 22), new(9, canvas.Height - 9), new(22, canvas.Height - 9)
            },
            Style = UiResources.Get<Style>("TpmSocketMarkerStyle"),
            IsHitTestVisible = false
        });
        DrawSocketContacts(canvas, contacts, contact => contact.Center, 1.8);
        Ellipse highlight = SocketSelectionRing(10);
        highlight.Visibility = Visibility.Collapsed;
        canvas.Children.Add(highlight);
        var overview = new Viewbox
        {
            Child = canvas,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetAccessibilityView(overview, AccessibilityView.Raw);

        var layout = new Grid { Children = { tools, overview } };
        UseResponsiveCards(layout, UiResources.Get<double>(UiResourceKeys.LayoutOverviewCardMinWidth), maxColumns: 2);
        card.Children.Add(layout);
        card.Children.Add(Label(text["TpmSocketSource"]));

        find.Click += (_, _) => FindContact();
        query.TextChanged += (_, _) => ShowSuggestions();
        query.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            FindContact();
            args.Handled = true;
        };
        canvas.Tapped += (_, args) =>
        {
            SocketContact? contact = HitSocketContact(contacts, args.GetPosition(canvas));
            if (contact is null) return;
            query.Text = contact.Name;
            SelectContact(contact);
            args.Handled = true;
        };

        static string Normalize(string value) => new(value.Where(character =>
            !char.IsWhiteSpace(character) && character is not ('-' or '_')).ToArray());

        IEnumerable<SocketContact> Matches(string input, int limit)
        {
            string term = Normalize(input);
            if (term.Length == 0) return [];
            return contacts.Where(contact =>
                    Normalize(contact.Name).Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    Normalize(contact.Signal).Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    Normalize(text["TpmSocket" + contact.Kind]).Contains(term, StringComparison.OrdinalIgnoreCase))
                .OrderBy(contact => Normalize(contact.Name).StartsWith(term, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(contact => contact.Column).ThenBy(contact => contact.Row)
                .Take(limit);
        }

        void ShowSuggestions()
        {
            suggestions.Children.Clear();
            List<SocketContact> matches = Matches(query.Text, 9).ToList();
            if (matches.Count == 0 || query.Text.Trim().Length == 0)
            {
                suggestions.Visibility = Visibility.Collapsed;
                return;
            }
            foreach (SocketContact contact in matches)
            {
                var item = new Button
                {
                    Content = string.Format(text.Culture, text["TpmSocketSelectionFormat"],
                        contact.Name, contact.Signal, text["TpmSocket" + contact.Kind]),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left
                };
                item.Click += (_, _) =>
                {
                    query.Text = contact.Name;
                    SelectContact(contact);
                };
                suggestions.Children.Add(item);
            }
            suggestions.Visibility = Visibility.Visible;
        }

        void FindContact()
        {
            string term = Normalize(query.Text);
            SocketContact? exact = contacts.FirstOrDefault(contact =>
                string.Equals(Normalize(contact.Name), term, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                SelectContact(exact);
                return;
            }
            List<SocketContact> matches = Matches(query.Text, 9).ToList();
            if (matches.Count == 1)
            {
                SelectContact(matches[0]);
                return;
            }
            if (matches.Count > 1)
            {
                ShowSuggestions();
                selection.Text = string.Format(text.Culture, text["TpmSocketMultipleMatchesFormat"], matches.Count);
                highlight.Visibility = Visibility.Collapsed;
                zoom.Visibility = Visibility.Collapsed;
                return;
            }
            SelectContact(null);
        }

        void SelectContact(SocketContact? contact)
        {
            if (contact is null)
            {
                selection.Text = text["TpmSocketNotFound"];
                highlight.Visibility = Visibility.Collapsed;
                zoom.Visibility = Visibility.Collapsed;
                return;
            }
            suggestions.Visibility = Visibility.Collapsed;

            selection.Text = string.Format(text.Culture, text["TpmSocketSelectionFormat"],
                contact.Name, contact.Signal, text["TpmSocket" + contact.Kind]);
            MoveSocketRing(highlight, contact.Center);
            highlight.Visibility = Visibility.Visible;

            Point center = contact.Center;
            detail.Children.Clear();
            IEnumerable<SocketContact> neighbors = contacts.Where(item =>
                Math.Abs(item.Column - contact.Column) <= 5 && Math.Abs(item.Row - contact.Row) <= 2);
            DrawSocketContacts(detail, neighbors, item => new Point(
                detail.Width / 2 + (item.Center.X - center.X) * 3.5,
                detail.Height / 2 + (item.Center.Y - center.Y) * 3.5), 5);
            Ellipse ring = SocketSelectionRing(20);
            MoveSocketRing(ring, new Point(detail.Width / 2, detail.Height / 2));
            detail.Children.Add(ring);
            zoom.Visibility = Visibility.Visible;
        }
    }

    private static SocketContact[] LoadSocketContacts()
    {
        using Stream stream = typeof(MainWindow).Assembly.GetManifestResourceStream("XeonV3Control.Lga2011-3.socket.tsv")
            ?? throw new InvalidDataException("Missing LGA2011-3 socket data.");
        using var reader = new StreamReader(stream);
        var contacts = new List<SocketContact>();
        while (reader.ReadLine() is string line)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            string[] cells = line.Split('\t');
            contacts.Add(new SocketContact(
                int.Parse(cells[0], CultureInfo.InvariantCulture), int.Parse(cells[1], CultureInfo.InvariantCulture),
                cells[2], cells[3], Enum.Parse<SocketContactKind>(cells[4])));
        }
        return contacts.ToArray();
    }

    private static Brush SocketContactBrush(SocketContactKind kind) =>
        new SolidColorBrush(kind switch
        {
            SocketContactKind.Power => ColorHelper.FromArgb(255, 189, 113, 21),
            SocketContactKind.Interface => Colors.SteelBlue,
            _ => Colors.Gray
        });

    private static void DrawSocketContacts(Canvas canvas, IEnumerable<SocketContact> contacts,
        Func<SocketContact, Point> place, double radius)
    {
        foreach (IGrouping<SocketContactKind, SocketContact> group in contacts.GroupBy(contact => contact.Kind))
        {
            var dots = new GeometryGroup();
            foreach (SocketContact contact in group)
            {
                dots.Children.Add(new EllipseGeometry { Center = place(contact), RadiusX = radius, RadiusY = radius });
            }
            canvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = dots,
                Fill = SocketContactBrush(group.Key),
                IsHitTestVisible = false
            });
        }
    }

    private static SocketContact? HitSocketContact(IEnumerable<SocketContact> contacts, Point position)
    {
        double nearest = SocketHitRadius * SocketHitRadius;
        SocketContact? hit = null;
        foreach (SocketContact contact in contacts)
        {
            double dx = contact.Center.X - position.X;
            double dy = contact.Center.Y - position.Y;
            double distance = dx * dx + dy * dy;
            if (distance >= nearest) continue;
            nearest = distance;
            hit = contact;
        }
        return hit;
    }

    private static Ellipse SocketSelectionRing(double size) => new()
    {
        Width = size,
        Height = size,
        Style = UiResources.Get<Style>("TpmSocketSelectionStyle"),
        StrokeThickness = 2,
        IsHitTestVisible = false
    };

    private static void MoveSocketRing(Ellipse ring, Point center)
    {
        Canvas.SetLeft(ring, center.X - ring.Width / 2);
        Canvas.SetTop(ring, center.Y - ring.Height / 2);
    }

    private async Task VerifyTpmSocketMapAsync(string smokeDirectory)
    {
        ContentScroller.ChangeView(null, 0d, null, true);
        string overviewPath = System.IO.Path.Combine(smokeDirectory, "tpm-overview.png");
        File.WriteAllBytes(overviewPath, []);
        await UiSmoke.CaptureAsync(Root, overviewPath);

        var card = TpmResults.Children.OfType<Border>().Select(item => item.Child).OfType<StackPanel>()
            .Single(item => item.Name == "TpmSocketMap");
        Grid layout = card.Children.OfType<Grid>().Single();
        var tools = (StackPanel)layout.Children[0];
        TextBox query = tools.Children.OfType<TextBox>().Single();
        Button find = tools.Children.OfType<Button>().Single();
        StackPanel suggestions = tools.Children.OfType<StackPanel>().Single(item => item.Name == "TpmSocketSuggestions");
        TextBlock selection = tools.Children.OfType<TextBlock>().Single();
        Viewbox zoom = tools.Children.OfType<Viewbox>().Single();
        SocketContact control = SocketContacts.Value.Single(contact => contact.Name == "E55");
        if (control.Signal != "PE1A_RX_DN[3]" || control.Column != 4 || control.Row != 3 ||
            HitSocketContact(SocketContacts.Value, control.Center) != control)
        {
            throw new IOException("LGA2011-3 socket map orientation or pointer hit test is invalid.");
        }

        query.Text = "ZZ99";
        await InvokeAnalysisControlAsync(find);
        if (selection.Text != text["TpmSocketNotFound"] || zoom.Visibility != Visibility.Collapsed)
        {
            throw new IOException("Socket map does not handle an unavailable contact.");
        }
        query.Text = " e55 ";
        await InvokeAnalysisControlAsync(find);
        if (!selection.Text.Contains(control.Name, StringComparison.Ordinal) ||
            !selection.Text.Contains(control.Signal, StringComparison.Ordinal) || zoom.Visibility != Visibility.Visible)
        {
            throw new IOException("Socket map lookup or magnified selection is unavailable.");
        }
        query.Text = "txt_agent";
        await InvokeAnalysisControlAsync(find);
        if (!selection.Text.Contains("AH52", StringComparison.Ordinal) ||
            !selection.Text.Contains("TXT_AGENT", StringComparison.Ordinal))
        {
            throw new IOException("Socket map does not find TXT_AGENT / AH52.");
        }
        query.Text = "PE1A";
        await Task.Delay(100);
        Root.UpdateLayout();
        if (suggestions.Visibility != Visibility.Visible || suggestions.Children.Count < 2)
        {
            throw new IOException("Socket map partial search suggestions are unavailable.");
        }

        double top = card.TransformToVisual(ContentPanel).TransformPoint(new Point()).Y;
        ContentScroller.ChangeView(null, Math.Clamp(top, 0d, ContentScroller.ScrollableHeight), null, true);
        string screenshot = System.IO.Path.Combine(smokeDirectory, "tpm-socket.png");
        File.WriteAllBytes(screenshot, []);
        await UiSmoke.CaptureAsync(Root, screenshot);

        ElementTheme previousTheme = Root.RequestedTheme;
        try
        {
            Root.RequestedTheme = ElementTheme.Light;
            string lightPath = System.IO.Path.Combine(smokeDirectory, "tpm-socket-light.png");
            File.WriteAllBytes(lightPath, []);
            await UiSmoke.CaptureAsync(Root, lightPath);
        }
        finally
        {
            Root.RequestedTheme = previousTheme;
        }
    }
}
