using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.Storage.Streams;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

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
            Image? qr = QrImage(diagnostics.Text, out int dimension);
            if (qr is null)
            {
                boot.Children.Add(Label(text["DiagnosticsQrFailed"]));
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
    private static Image? QrImage(string value, out int dimension)
    {
        dimension = 0;
        try
        {
            using var generator = new QRCodeGenerator();
            using QRCodeData data = generator.CreateQrCode(value, QRCodeGenerator.ECCLevel.L);
            dimension = data.ModuleMatrix.Count;
            byte[] png = new PngByteQRCode(data).GetGraphic(6);
            var stream = new InMemoryRandomAccessStream();
            using (Stream output = stream.AsStreamForWrite())
            {
                output.Write(png);
                output.Flush();
            }
            var bitmap = new BitmapImage();
            bitmap.SetSource(stream);
            return new Image { Source = bitmap, Width = 240, Height = 240, Stretch = Stretch.Uniform };
        }
        catch (Exception)
        {
            dimension = 0;
            return null;
        }
    }
}
