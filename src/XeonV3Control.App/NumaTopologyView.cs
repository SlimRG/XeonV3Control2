using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private Task? numaProfileRender;

    private void ShowNumaProfile(StackPanel parent, BiosImage image)
    {
        StackPanel topology = Card(parent, text["NumaTopologyTitle"]);
        topology.Loaded += RenderProfile;

        void RenderProfile(object sender, RoutedEventArgs args)
        {
            topology.Loaded -= RenderProfile;
            if (ReferenceEquals(activeImage, image))
                numaProfileRender = RenderNumaProfileAsync(topology, image);
        }
    }

    private async Task RenderNumaProfileAsync(StackPanel topology, BiosImage image)
    {
        bool systemDump = IsVerifiedNumaSource(image);

        NumaTopologyReport? report = null;
        int packages = 0;
        try
        {
            byte[] bytes = await BiosImageLoader.ReadVerifiedBytesAsync(image);
            if (systemDump)
                packages = await Task.Run(ReadNumaPackageCount);
            report = await Task.Run(() => NumaTopologyProfile.Inspect(bytes, image, packages));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            AppLog.Error(error);
        }

        if (!ReferenceEquals(activeImage, image))
            return;
        AddRow(topology, text["NumaTopologyNuma"], report?.Numa ?? text["NotAvailable"]);
        AddRow(topology, text["NumaTopologyCod"], report?.Cod ?? text["NotAvailable"]);
        AddRow(topology, text["NumaTopologyEarlySnoop"], report?.EarlySnoop ?? text["NotAvailable"]);
        AddRow(topology, text["NumaTopologyHomeSnoop"], report?.HomeSnoop ?? text["NotAvailable"]);
        if (report?.StoredSettings == true)
            topology.Children.Add(Label(text["NumaTopologyStored"]));
        else if (report?.Numa is not null || report?.Cod is not null || report?.EarlySnoop is not null ||
            report?.HomeSnoop is not null)
            topology.Children.Add(Label(text["NumaTopologyDefaults"]));

        bool canPrepare = systemDump && report is { CanPrepare: true } &&
            NumaTopologyProfile.SupportsPackageCount(packages);
        bool singleSocket = report?.Profile == NumaTopologyProfileKind.SingleSocket;
        string status = report switch
        {
            { Configured: true, Profile: NumaTopologyProfileKind.SingleSocket } => "NumaTopologyConfiguredSingle",
            { Configured: true } => "NumaTopologyConfigured",
            _ when !systemDump => "NumaTopologySystemDump",
            _ when canPrepare && singleSocket => "NumaTopologyNoteSingle",
            _ when canPrepare => "NumaTopologyNote",
            _ when report is { StoredSettings: true, Profile: null } => "NumaTopologyPackageCount",
            _ => NumaTopologyProfile.Unsupported
        };
        topology.Children.Add(Label(text[status]));
        if (!canPrepare)
            return;

        var prepare = new Button
        {
            Content = text[singleSocket ? "NumaTopologyApplySingle" : "NumaTopologyApply"],
            HorizontalAlignment = HorizontalAlignment.Left
        };
        prepare.Click += async (_, _) =>
        {
            if (operation is not null || !IsVerifiedNumaSource(image))
                return;
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.NumaTopologyProfile);
                BiosImage updated = await Task.Run(() => NumaTopologyProfile.PrepareFileAsync(
                    image, destination, ReadNumaPackageCount(), token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost);
                SetNotice(TurboBoostNoticeBar, text["Completed"],
                    text[singleSocket ? "NumaTopologyConfiguredSingle" : "NumaTopologyConfigured"],
                    InfoBarSeverity.Success);
            }, UiOperationKind.PreparingNumaTopology);
        };
        topology.Children.Add(prepare);
    }

    private bool IsVerifiedNumaSource(BiosImage image) =>
        ReferenceEquals(activeImage, image) && activeSource == ImageSourceKind.FullSpi &&
        activeDumpRegions.Any(region => region is { Kind: FlashRegionKind.BIOS, Readable: true });

    private static int ReadNumaPackageCount()
    {
        try
        {
            return XeonPackageAffinity.Topology().Length;
        }
        catch (Exception error) when (error is Win32Exception or InvalidDataException or IOException or NotSupportedException)
        {
            AppLog.Error(error);
            return 0;
        }
    }
}
