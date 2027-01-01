using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private bool IsLiveSystemDump =>
        activeOriginalSource is ImageSourceKind.FullSpi or ImageSourceKind.PartialSpi or ImageSourceKind.BiosRegion;

    private static byte[]? ReadVariable(string name, string guid) =>
        FirmwareVariableReader.Read(name, guid, 4096);

    private void ShowNvUnlockCard(BiosImage image)
    {
        NvUnlockReport report = NvUnlockImageUpdater.Inspect(image);
        StackPanel card = Card(DriversResults, text["NvUnlockTitle"]);
        card.Children.Add(Label(text["NvUnlockDescription"]));

        if (report.BlockReason is { } blocked)
        {
            string key = blocked is NvUnlockImageUpdater.IncompleteReason or NvUnlockImageUpdater.ConflictReason
                ? blocked : "NvUnlockReasonUnknown";
            card.Children.Add(Notice(string.Empty, text.Keys.Contains(key) ? text[key] : text["NvUnlockReasonUnknown"],
                InfoBarSeverity.Warning));
            return;
        }

        if (!report.Installed)
        {
            card.Children.Add(Label(text["NvUnlockNotInstalled"]));
            var install = new Button
            {
                Content = text["NvUnlockInstall"],
                HorizontalAlignment = HorizontalAlignment.Left,
                Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle)
            };
            AutomationProperties.SetName(install, text["NvUnlockInstall"]);
            install.Click += async (_, _) => await InstallNvUnlockAsync(image);
            card.Children.Add(install);
            return;
        }

        NvUnlockInstallation installation = report.Modules[0];
        AddRow(card, text["Status"], text[report.IsCurrent ? "NvUnlockAlreadyCurrent" : "NvUnlockReasonUnknown"]);
        AddRow(card, text["UefiDriverIdentity"], string.Format(text.Culture, text["UefiDriverIdentityFormat"],
            installation.Driver.FileGuid, installation.Driver.VolumeOffset, installation.Driver.FileOffset,
            installation.Driver.Sha256));

        string? exitReason = NvUnlockNvux2.ReadExitReason(ReadVariable);
        if (!string.IsNullOrEmpty(exitReason))
        {
            AddRow(card, text["NvUnlockStatusLabel"], exitReason);
        }
        string? fail = NvUnlockNvux2.ReadFailureCounter(ReadVariable);
        if (!string.IsNullOrEmpty(fail))
        {
            AddRow(card, text["NvUnlockAttemptsLabel"], fail);
        }

        if (IsLiveSystemDump)
        {
            card.Children.Add(Label(text["NvUnlockInstalledInDump"]));
            var configure = new Button
            {
                Content = text["NvUnlockConfigureSystem"],
                HorizontalAlignment = HorizontalAlignment.Left,
                Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle)
            };
            AutomationProperties.SetName(configure, text["NvUnlockConfigureSystem"]);
            configure.Click += async (_, _) => await ShowSystemSetupWizardAsync(image);
            card.Children.Add(configure);

            var disable = new Button { Content = text["SetupWizardDisable"], HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(disable, text["SetupWizardDisable"]);
            disable.Click += async (_, _) => await DisarmResidentConfigAsync();
            card.Children.Add(disable);
        }
        else
        {
            card.Children.Add(Notice(string.Empty, text["NvUnlockSaveFlashHint"], InfoBarSeverity.Informational));
        }

        if (report.CanRemove)
        {
            var remove = new Button { Content = text["NvUnlockRemove"], HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(remove, text["NvUnlockRemove"]);
            remove.Click += async (_, _) => await RemoveNvUnlockAsync(image);
            card.Children.Add(remove);
        }
    }

    private async Task InstallNvUnlockAsync(BiosImage image)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image)) return;
        try
        {
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.UefiDriverUpdate);
                BiosImage updated = await Task.Run(() => NvUnlockImageUpdater.InstallFileAsync(
                    image.FilePath, destination, image.Sha256, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Drivers);
                ShowOperationNotice(UiOperationKind.UpdatingUefiDriver, text["NvUnlockInstalledTitle"],
                    text["NvUnlockInstalledMessage"], InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingUefiDriver);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private async Task RemoveNvUnlockAsync(BiosImage image)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image)) return;
        try
        {
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.UefiDriverUpdate);
                BiosImage updated = await Task.Run(() => NvUnlockImageUpdater.RemoveFileAsync(
                    image.FilePath, destination, image.Sha256, token), token);
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Drivers);
                ShowOperationNotice(UiOperationKind.UpdatingUefiDriver, text["Completed"],
                    text["NvUnlockRemoveDone"], InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingUefiDriver);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private async Task DisarmResidentConfigAsync()
    {
        if (operation is not null || !IsLiveSystemDump) return;
        try
        {
            await RunOperation(token =>
            {
                token.ThrowIfCancellationRequested();
                string braced = "{" + NvUnlockNvux2.VendorGuid.ToUpperInvariant() + "}";
                DeleteRequiredGpuVariable(NvUnlockNvux2.ArmVariable, braced);
                DeleteRequiredGpuVariable(NvUnlockNvux2.FailVariable, braced);
                ShowOperationNotice(UiOperationKind.UpdatingUefiDriver, text["Completed"],
                    text["SetupWizardDisableDone"], InfoBarSeverity.Success);
                return Task.CompletedTask;
            }, UiOperationKind.UpdatingUefiDriver);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private static string? DeleteGpuVariable(string name, string guid) =>
        FirmwareVariableWriter.DeleteVerified(name, guid, out string error) ? null : error;

    private static void DeleteRequiredGpuVariable(string name, string guid)
    {
        if (DeleteGpuVariable(name, guid) is { } error)
            throw new IOException("NvUnlockNvramUpdateFailed") { Data = { [name] = error } };
    }

    private sealed record SetupTarget(string Label, ConfigVolumeInfo? Volume, StorageFreeExtent? Extent);

    private async Task ShowSystemSetupWizardAsync(BiosImage image)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image) || !IsLiveSystemDump) return;
        try
        {
            IReadOnlyList<ConfigVolumeInfo> volumes = ResidentSystemService.EnumerateFat32Volumes();
            IReadOnlyList<StorageFreeExtent> extents;
            try
            {
                extents = ResidentSystemService.FindFreeExtents().Where(extent => !extent.IsSystemDisk).ToArray();
            }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException or System.Text.Json.JsonException)
            {
                extents = [];
            }

            var targets = new List<SetupTarget>();
            foreach (ConfigVolumeInfo volume in volumes)
            {
                targets.Add(new(string.Format(text.Culture, text["SetupWizardVolumeOption"],
                    volume.DriveLetter, volume.Label, volume.FreeBytes / (1024 * 1024)), volume, null));
            }
            foreach (StorageFreeExtent extent in extents)
            {
                targets.Add(new(string.Format(text.Culture, text["SetupWizardCreateOption"],
                    extent.Disk.Number, extent.Disk.Model,
                    Math.Min(ResidentSystemService.PreferredConfigPartitionBytes, extent.SizeBytes) / (1024 * 1024)), null, extent));
            }

            if (targets.Count == 0)
            {
                await ShowDialogAsync(new ContentDialog
                {
                    Title = text["SetupWizardTitle"],
                    Content = Label(text["SetupWizardNoTargets"]),
                    CloseButtonText = text["Close"]
                });
                return;
            }

            var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (SetupTarget target in targets) combo.Items.Add(target.Label);
            combo.SelectedIndex = 0;
            var familyBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (string family in NvUnlockAssetTool.SupportedFamilies)
                familyBox.Items.Add(text["NvUnlockFamily" + family]);
            familyBox.SelectedIndex = 0;
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(Label(text["SetupWizardPrompt"]));
            content.Children.Add(combo);
            content.Children.Add(Label(text["SetupWizardFamilyLabel"]));
            content.Children.Add(familyBox);
            content.Children.Add(Notice(string.Empty, text["SetupWizardBitLockerWarning"], InfoBarSeverity.Warning));

            var dialog = new ContentDialog
            {
                Title = text["SetupWizardTitle"],
                Content = content,
                PrimaryButtonText = text["SetupWizardPrimary"],
                CloseButtonText = text["Cancel"],
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary ||
                operation is not null || !ReferenceEquals(activeImage, image) || !IsLiveSystemDump) return;
            SetupTarget selected = targets[Math.Max(0, combo.SelectedIndex)];
            string selectedFamily = NvUnlockAssetTool.SupportedFamilies[Math.Max(0, familyBox.SelectedIndex)];

            await RunOperation(async token =>
            {
                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    using NvUnlockGeneratedAssets generated = NvUnlockAssetTool.Generate(selectedFamily, token);
                    token.ThrowIfCancellationRequested();
                    string root = selected.Volume is { } volume
                        ? volume.RootPath
                        : ResidentSystemService.CreateFat32ConfigPartition(selected.Extent!);
                    token.ThrowIfCancellationRequested();
                    string braced = "{" + NvUnlockNvux2.VendorGuid.ToUpperInvariant() + "}";
                    DeleteRequiredGpuVariable(NvUnlockNvux2.ArmVariable, braced);
                    NvUnlockProvisionedVolume provisioned = NvUnlockNvux2.PrepareVolume(root, generated.Directory);
                    NvUnlockNvux2.Authorize(provisioned,
                        write => FirmwareVariableWriter.WriteVerified(write.Name, write.Guid, write.Data,
                            write.Attributes, out string error) ? null : error,
                        DeleteGpuVariable, token);
                }, token);
                ShowOperationNotice(UiOperationKind.UpdatingUefiDriver, text["SetupWizardDoneTitle"],
                    text["SetupWizardDoneMessage"], InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingUefiDriver);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private void AddReBarSystemControls(StackPanel host, BiosImage image, ReBarReport report)
    {
        ReBarSystemReport system = ReBarSystemConfigurator.Inspect(image, IsLiveSystemDump, ReadVariable);
        if (!system.IsAvailable) return;

        var card = new StackPanel { Spacing = 4 };
        card.Children.Add(Label(text["ReBarSystemTitle"]));
        AddRow(card, text["ReBarSystemModule"], $"{system.Project} {system.Version}");
        string stateText = system.State.Present
            ? system.State.Enabled
                ? (system.State.ReBarState is { } state
                    ? text["ReBarSystemStateEnabled"] + " — " + ReBarSystemConfigurator.ReBarStateDescription(state)
                    : text["ReBarSystemStateEnabled"])
                : text["ReBarSystemStateDisabled"]
            : text["ReBarSystemStateUnknown"];
        AddRow(card, text["ReBarSystemState"], stateText);

        if (system.Reason is { } reason)
        {
            card.Children.Add(Notice(string.Empty, text[reason], InfoBarSeverity.Informational));
            host.Children.Add(card);
            return;
        }

        ComboBox? sizeBox = null;
        if (system.Module == ReBarModule.ReBarUefi)
        {
            sizeBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 220 };
            foreach (int value in ReBarSystemConfigurator.ReBarStateValues.Where(value => value != 0))
                sizeBox.Items.Add($"{ReBarSystemConfigurator.ReBarStateDescription(value)} ({value})");
            int current = system.State.ReBarState is { } currentState && currentState != 0 ? currentState : 10;
            int index = ReBarSystemConfigurator.ReBarStateValues.Where(value => value != 0).ToList().IndexOf(current);
            sizeBox.SelectedIndex = index >= 0 ? index : 1;
            card.Children.Add(Label(text["ReBarSystemSizeLabel"]));
            card.Children.Add(sizeBox);
        }
        else
        {
            card.Children.Add(Label(text["ReBarSystemNvStrapsHint"]));
        }

        var apply = new Button
        {
            Content = text["ReBarSystemEnable"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle)
        };
        AutomationProperties.SetName(apply, text["ReBarSystemEnable"]);
        apply.Click += async (_, _) =>
        {
            int selectedSize = sizeBox is null ? 1 :
                ReBarSystemConfigurator.ReBarStateValues.Where(value => value != 0).ElementAt(Math.Max(0, sizeBox.SelectedIndex));
            await ApplyReBarSystemStateAsync(image, system.Module!.Value, selectedSize);
        };
        card.Children.Add(apply);

        if (system.State.Enabled)
        {
            var off = new Button { Content = text["ReBarSystemDisable"], HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(off, text["ReBarSystemDisable"]);
            off.Click += async (_, _) => await ApplyReBarSystemStateAsync(image, system.Module!.Value, 0);
            card.Children.Add(off);
        }
        host.Children.Add(card);
    }

    private async Task ApplyReBarSystemStateAsync(BiosImage image, ReBarModule module, int stateValue)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image)) return;
        try
        {
            var dialog = new ContentDialog
            {
                Title = text["ReBarSystemTitle"],
                Content = Label(text["ReBarSystemConfirm"]),
                PrimaryButtonText = text["ReBarSystemEnable"],
                CloseButtonText = text["Cancel"],
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary ||
                operation is not null || !ReferenceEquals(activeImage, image)) return;

            ReBarVariableWrite write;
            try
            {
                write = ReBarSystemConfigurator.BuildWrite(module, stateValue);
            }
            catch (InvalidDataException)
            {
                ShowOperationNotice(UiOperationKind.UpdatingUefiDriver, text["Error"],
                    text["ReBarSystemUnsupportedModule"], InfoBarSeverity.Warning);
                return;
            }

            await RunOperation(token =>
            {
                token.ThrowIfCancellationRequested();
                if (!FirmwareVariableWriter.WriteVerified(write.Name, write.Guid, write.Data, write.Attributes, out string error))
                    throw new InvalidDataException(text["ReBarSystemWriteFailed"] + " (" + error + ")");
                ShowOperationNotice(UiOperationKind.UpdatingUefiDriver, text["ReBarSystemDoneTitle"],
                    text["ReBarSystemDoneMessage"], InfoBarSeverity.Success);
                return Task.CompletedTask;
            }, UiOperationKind.UpdatingUefiDriver);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }
}
