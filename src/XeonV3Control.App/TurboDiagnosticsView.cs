using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.Storage.Streams;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;
using Color = System.Drawing.Color;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void RenderEngineDiagnostics(BiosImage image)
    {
        TurboDiagnostics.Children.Clear();

        BootDiagnostics? diagnostics = BootDiagnostics.Read();
        StackPanel boot = Card(TurboDiagnostics, text["DiagnosticsBootTitle"]);
        if (diagnostics is null)
        {
            boot.Children.Add(Label(text["DiagnosticsBootMissing"]));
        }
        else
        {
            boot.Children.Add(Label(text["DiagnosticsBootSaved"]));
            Image? qr = QrImage(diagnostics.Text, out int dimension, out string? qrError);
            if (qr is null)
            {
                boot.Children.Add(Label(text["DiagnosticsQrFailed"] + " " + qrError));
            }
            else
            {
                qr.HorizontalAlignment = HorizontalAlignment.Left;
                boot.Children.Add(qr);
                boot.Children.Add(Label(string.Format(text.Culture, text["DiagnosticsQrSize"], dimension)));
            }
            boot.Children.Add(new Expander
            {
                Header = text["DiagnosticsText"],
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new TextBlock
                {
                    Text = diagnostics.Text,
                    FontFamily = new FontFamily("Consolas"),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            });
        }

        StackPanel options = Card(TurboDiagnostics, text["DiagnosticsOptions"]);
        EngineUpdateChoices choices = EngineUpdateLibrary.PackagesFor(image.IntelEngineFirmware.Family);
        AddRow(options, text["IntelMeFamily"], EngineFamilyText(image.IntelEngineFirmware.Family));
        AddRow(options, text["IntelMeVersion"], image.IntelEngineFirmware.Version ?? text["NotAvailable"]);
        string updates = string.Join(", ", choices.Sps.Select(package => "SPS " + package.Version)
            .Concat(choices.Me.Select(package => "ME " + package.Version)));
        AddRow(options, text["DiagnosticsUpdates"], updates.Length != 0 ? updates : text["NotAvailable"]);
        AddRow(options, text["DiagnosticsBootVariable"],
            diagnostics is null ? text["NotAvailable"] : "OK");
    }

    /// <summary>Renders the QR code as a PNG-backed image; null when generation fails.</summary>
    private Image? QrImage(string value, out int dimension, out string? error)
    {
        dimension = 0;
        error = null;
        try
        {
            using var generator = new QRCodeGenerator();
            using QRCodeData data = generator.CreateQrCode(value, QRCodeGenerator.ECCLevel.L);
            dimension = data.ModuleMatrix.Count;
            bool dark = Root.ActualTheme == ElementTheme.Dark;
            Color modules = dark ? Color.FromArgb(230, 230, 230) : Color.Black;
            Color background = dark ? Color.Black : Color.White;
            byte[] png = new PngByteQRCode(data).GetGraphic(6, modules, background);
            var stream = new InMemoryRandomAccessStream();
            // The Stream wrapper owns no resources of its own, but disposing it
            // also closes the underlying random-access stream, so it is not disposed.
            Stream output = stream.AsStreamForWrite();
            output.Write(png);
            output.Flush();
            stream.Seek(0);
            var bitmap = new BitmapImage();
            bitmap.SetSource(stream);
            return new Image { Source = bitmap, Width = 200, Height = 200, Stretch = Stretch.Uniform };
        }
        catch (Exception failure)
        {
            dimension = 0;
            error = $"{failure.GetType().Name}: {failure.Message}";
            return null;
        }
    }
}
