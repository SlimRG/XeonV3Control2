using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowTpmOverview(TpmFirmwareReport report)
    {
        StackPanel card = Card(Results, text["TpmOverview"]);
        AddRow(card, text["TpmFirmwareStatus"], TpmFirmwareStatusText(report.Status));
        var button = new Button
        {
            Content = IconText(UiGlyphs.Navigate, text["OpenTpm"]),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        button.Click += (_, _) => NavigateTo(WorkspacePage.Tpm);
        AutomationProperties.SetName(button, text["OpenTpm"]);
        card.Children.Add(button);
    }

    private void ShowTpmDetails(TpmFirmwareReport report)
    {
        TpmResults.Children.Clear();
        StackPanel firmware = Card(TpmResults, text["TpmFirmwareInfo"]);
        AddRow(firmware, text["TpmFirmwareStatus"], TpmFirmwareStatusText(report.Status));
        AddRow(firmware, text["TpmTransport"], report.Descriptor.Transport switch
        {
            TpmTransportHint.Lpc => "LPC",
            TpmTransportHint.Spi => "SPI",
            _ => text["NotAvailable"]
        });

        StackPanel instructions = Card(TpmResults, text["TpmAh52Title"]);
        instructions.Children.Add(Label(text["TpmAh52Prerequisite"]));
        instructions.Children.Add(Label(text["TpmAh52Instructions"]));
    }

    private string TpmFirmwareStatusText(TpmFirmwareSupportStatus status) => text["TpmFirmwareStatus" + status];
}
