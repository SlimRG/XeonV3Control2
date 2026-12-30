using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowSaveDetails(BiosImage image)
    {
        StackPanel save = Card(SaveResults, text["SaveImage"]);
        AddRow(save, text["Sha256"], image.Sha256);
        if (activeOriginalSource == ImageSourceKind.PartialSpi)
        {
            string unavailable = string.Join(text["InlineListSeparator"], activeDumpRegions
                .Where(region => !region.Readable)
                .Select(region => text["Region" + region.Kind]));
            string details = unavailable.Length == 0
                ? text["PartialSpiWarning"]
                : string.Format(text.Culture, text["PartialSpiWarningWithRegions"], unavailable);
            save.Children.Add(Notice(text["PartialSpiTitle"], details, InfoBarSeverity.Warning));
        }
        else if (activeOriginalSource == ImageSourceKind.BiosRegion)
        {
            save.Children.Add(Notice(text["Source"], text["NoRegionsBiosRegion"], InfoBarSeverity.Informational));
        }
        save.Children.Add(Label(text["SaveImageHint"]));
        var saveButton = new Button
        {
            Content = text["SaveImageButton"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = UiResources.Get<Style>(UiResourceKeys.SecondaryActionButtonStyle)
        };
        saveButton.Click += SaveActiveImage;
        save.Children.Add(saveButton);
    }

    private async void SaveActiveImage(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (activeImage is not BiosImage image || operation is not null)
        {
            return;
        }
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            string baseName = Path.GetFileNameWithoutExtension(activeInputPath ?? image.FilePath);
            string? destination = SystemFileSaveDialog.PickFile(hwnd, baseName + "-modified.bin", text["BiosImageFilter"], ".bin");
            if (string.IsNullOrWhiteSpace(destination) || operation is not null || !ReferenceEquals(activeImage, image))
            {
                return;
            }
            if (IsSourceImagePath(image, destination))
            {
                SetNotice(SaveNoticeBar, text["Completed"], text["SaveSameFileMessage"], InfoBarSeverity.Informational);
                return;
            }
            await RunOperation(async token =>
            {
                await SaveVerifiedAsync(image, destination, token);
                SetNotice(SaveNoticeBar, text["Completed"],
                    string.Format(text.Culture, text["SaveCompletedMessage"], destination), InfoBarSeverity.Success);
            }, UiOperationKind.SavingImage);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private bool IsSourceImagePath(BiosImage image, string destination)
    {
        string full = Path.GetFullPath(destination);
        return string.Equals(full, Path.GetFullPath(image.FilePath), StringComparison.OrdinalIgnoreCase) ||
            (activeInputPath is { Length: > 0 } input &&
             string.Equals(full, Path.GetFullPath(input), StringComparison.OrdinalIgnoreCase));
    }

    private static async Task SaveVerifiedAsync(BiosImage image, string destination, CancellationToken token)
    {
        byte[] bytes = await BiosImageLoader.ReadVerifiedBytesAsync(image, token);
        string full = Path.GetFullPath(destination);
        string partial = full + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await output.WriteAsync(bytes, token);
                await output.FlushAsync(token);
                output.Flush(true);
            }
            await using (var verify = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(verify, token));
                if (!string.Equals(hash, image.Sha256, StringComparison.Ordinal))
                {
                    throw new IOException(OperationError.OutputVerification);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(partial))
            {
                try { File.Delete(partial); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AppLog.Error(error); }
            }
        }
    }
}
