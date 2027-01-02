using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;
using ZXing;
using ZXing.Common;
using Color = System.Drawing.Color;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private const int QrPixelsPerModule = 2;

    private void RenderEngineDiagnostics(BiosImage image)
    {
        _ = image;
        TurboDiagnostics.Children.Clear();

        BootDiagnostics? diagnostics = BootDiagnostics.Read();
        StackPanel system = Card(TurboDiagnostics, text["DiagnosticsBootTitle"]);
        system.Name = "DiagnosticsSystemCard";
        if (diagnostics?.Text is not { Length: > 0 } bootText)
        {
            system.Children.Add(Label(text["DiagnosticsBootMissing"]));
        }
        else
        {
            if (QrImage(bootText, out int dimension, out string? qrError) is { } qr)
            {
                qr.HorizontalAlignment = HorizontalAlignment.Left;
                system.Children.Add(qr);
                system.Children.Add(Label(string.Format(text.Culture, text["DiagnosticsQrSize"], dimension)));
            }
            else
            {
                system.Children.Add(Label(text["DiagnosticsQrFailed"] + " " + qrError));
            }
            system.Children.Add(Label(text["DiagnosticsBootSaved"]));
            system.Children.Add(DiagnosticTextBox(bootText));
        }

        StackPanel manual = Card(TurboDiagnostics, text["DiagnosticsManualTitle"]);
        manual.Name = "DiagnosticsManualCard";
        var drop = new Border
        {
            Name = "DiagnosticsQrDropTarget",
            AllowDrop = true,
            Style = UiResources.Get<Style>(UiResourceKeys.CardBorderStyle),
            Padding = new Thickness(12),
            Child = Label(text["DiagnosticsQrDropHint"])
        };
        drop.DragOver += (_, args) =>
        {
            if (args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                args.AcceptedOperation = DataPackageOperation.Copy;
            }
        };
        drop.Drop += async (_, args) =>
        {
            DataPackageOperation operation = args.AcceptedOperation;
            _ = operation;
            var deferral = args.GetDeferral();
            try
            {
                IReadOnlyList<IStorageItem> items = await args.DataView.GetStorageItemsAsync();
                if (items.Count == 1 && items[0] is Windows.Storage.StorageFile file &&
                    !string.IsNullOrWhiteSpace(file.Path))
                {
                    await LoadDiagnosticsQrFileAsync(file.Path);
                }
            }
            catch (Exception error)
            {
                AppLog.Error(error);
                ShowDiagnosticsQrError("DiagnosticsQrReadFailed");
            }
            finally
            {
                deferral.Complete();
            }
        };
        manual.Children.Add(drop);
        var paste = new Button
        {
            Content = text["DiagnosticsPasteImage"],
            HorizontalAlignment = HorizontalAlignment.Left
        };
        paste.Click += async (_, _) =>
        {
            try
            {
                DataPackageView content = Clipboard.GetContent();
                if (!content.Contains(StandardDataFormats.Bitmap))
                {
                    ShowDiagnosticsQrError("DiagnosticsQrClipboardEmpty");
                    return;
                }
                RandomAccessStreamReference reference = await content.GetBitmapAsync();
                using IRandomAccessStreamWithContentType stream = await reference.OpenReadAsync();
                await DecodeDiagnosticsQrAsync(stream);
            }
            catch (Exception error)
            {
                AppLog.Error(error);
                ShowDiagnosticsQrError("DiagnosticsQrReadFailed");
            }
        };
        manual.Children.Add(paste);
        if (importedDiagnosticsText is not null)
        {
            var clear = new Button
            {
                Content = text["DiagnosticsRemoveImage"],
                HorizontalAlignment = HorizontalAlignment.Left
            };
            clear.Click += (_, _) =>
            {
                importedDiagnosticsText = null;
                TurboBoostNoticeBar.IsOpen = false;
                if (activeImage is BiosImage active) RenderEngineDiagnostics(active);
            };
            manual.Children.Add(clear);
            manual.Children.Add(Label(text["DiagnosticsPhotoSaved"]));
            manual.Children.Add(DiagnosticTextBox(importedDiagnosticsText));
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

    private Expander DiagnosticTextBox(string reportText) => new()
    {
        Header = text["DiagnosticsText"],
        IsExpanded = true,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Content = new TextBlock
        {
            Text = TurboDiagnosticsFormatter.FormatText(reportText),
            FontFamily = new FontFamily("Consolas"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        }
    };

    private void ShowDiagnosticsQrError(string messageKey)
    {
        SetNotice(TurboBoostNoticeBar, text["Error"], text[messageKey], InfoBarSeverity.Error);
    }

    private async Task LoadDiagnosticsQrFileAsync(string path)
    {
        try
        {
            using Stream file = File.OpenRead(path);
            using var stream = file.AsRandomAccessStream();
            await DecodeDiagnosticsQrAsync(stream);
        }
        catch (Exception error)
        {
            AppLog.Error(error);
            ShowDiagnosticsQrError("DiagnosticsQrReadFailed");
        }
    }

    private async Task DecodeDiagnosticsQrAsync(IRandomAccessStream stream)
    {
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
        uint sourceWidth = decoder.PixelWidth;
        uint sourceHeight = decoder.PixelHeight;
        if (sourceWidth == 0 || sourceHeight == 0)
        {
            throw new InvalidDataException("Diagnostics QR image is empty.");
        }
        double scale = Math.Min(1d, 2048d / Math.Max(sourceWidth, sourceHeight));
        uint width = (uint)Math.Max(1, Math.Round(sourceWidth * scale));
        uint height = (uint)Math.Max(1, Math.Round(sourceHeight * scale));
        var transform = new BitmapTransform { ScaledWidth = width, ScaledHeight = height };
        PixelDataProvider pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        byte[] raw = pixels.DetachPixelData();
        var source = new RGBLuminanceSource(raw, (int)width, (int)height, RGBLuminanceSource.BitmapFormat.BGRA32);
        var reader = new BarcodeReaderGeneric
        {
            Options = new DecodingOptions
            {
                PossibleFormats = [BarcodeFormat.QR_CODE],
                TryHarder = true,
                TryInverted = true
            }
        };
        Result? decoded = reader.Decode(source);
        if (decoded?.Text is not { Length: > 0 } report)
        {
            throw new InvalidDataException("QR code was not found.");
        }
        if (TurboCompactDiagnostics.LooksCompact(report) &&
            !TurboCompactDiagnostics.TryExpand(report, out _))
        {
            throw new InvalidDataException("Compact diagnostics payload is invalid.");
        }
        importedDiagnosticsText = report;
        TurboBoostNoticeBar.IsOpen = false;
        if (activeImage is BiosImage active)
        {
            RenderEngineDiagnostics(active);
        }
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
            byte[] png = new PngByteQRCode(data).GetGraphic(QrPixelsPerModule, modules, background);
            var stream = new InMemoryRandomAccessStream();
            Stream output = stream.AsStreamForWrite();
            output.Write(png);
            output.Flush();
            stream.Seek(0);
            var bitmap = new BitmapImage();
            bitmap.SetSource(stream);
            // Keep natural pixel dimensions: resampling a 2-pixel module to a
            // smaller fixed DIP box blurs module edges and hurts QR readability.
            return new Image { Source = bitmap, Stretch = Stretch.None };
        }
        catch (Exception failure)
        {
            dimension = 0;
            error = $"{failure.GetType().Name}: {failure.Message}";
            return null;
        }
    }
}
