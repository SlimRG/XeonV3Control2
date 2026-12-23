using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private void ShowRamDetails(BiosImage image)
    {
        RamResults.Children.Clear();
        RamNoticeBar.IsOpen = false;
        if (image.FilePath is not { Length: > 0 } path || !File.Exists(path))
        {
            SetNotice(RamNoticeBar, text["Error"], text["NotAvailable"], InfoBarSeverity.Error);
            return;
        }
        byte[] source = File.ReadAllBytes(path);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(source)), image.Sha256, StringComparison.Ordinal))
        {
            SetNotice(RamNoticeBar, text["Error"], text[OperationError.OutputVerification], InfoBarSeverity.Error);
            return;
        }
        MemoryTimingReport report;
        try
        {
            report = MemoryTimingAnalyzer.Analyze(source);
        }
        catch (Exception error)
        {
            SetNotice(RamNoticeBar, text["Error"], LocalizedErrorMessage(error), InfoBarSeverity.Error);
            return;
        }

        StackPanel controls = Card(RamResults, text["RamControlsTitle"]);
        IReadOnlyDictionary<string, byte[]> nvram = AmiNvram.ReadVariables(source, image);
        nvram.TryGetValue("IntelSetup", out byte[]? setup);
        if (report.Controls.Count == 0)
        {
            controls.Children.Add(Label(text["RamControlsNone"]));
        }
        foreach (MemoryTimingControl control in report.Controls)
        {
            string value = $"0x{control.QuestionId:X4} / 0x{control.FormId:X4} / " +
                $"{control.StoreName}+0x{control.Offset:X}";
            if (control.Hidden) value += " / " + (control.SuppressPatchable
                ? text["RamPatchable"] : text["RamHidden"]);
            if (setup is not null && control.Offset + control.Width <= setup.Length)
            {
                uint raw = 0;
                for (int index = 0; index < control.Width; ++index)
                    raw |= (uint)setup[control.Offset + index] << (8 * index);
                value += $" / {text["RamCurrent"]} " +
                    (raw == 0 ? text["RamAuto"] : raw.ToString(text.Culture));
            }
            AddRow(controls, control.Prompt, value);
        }

        StackPanel unlock = Card(RamResults, text["RamUnlockTitle"]);
        AddRow(unlock, text["RamTimingMenu"],
            report.TimingOverridePresent ? text["RamPresent"] : text["RamAbsent"]);
        foreach (string finding in report.Findings) unlock.Children.Add(Label(finding));
        MemoryTimingUnlockPlan unlockPlan;
        try
        {
            unlockPlan = MemoryTimingUnlock.Plan(source);
        }
        catch (Exception error)
        {
            unlockPlan = new(false, LocalizedErrorMessage(error), 0, []);
        }
        var action = new Button
        {
            Content = text["RamUnlockAction"],
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = unlockPlan.CanApply
        };
        action.Click += async (_, _) =>
        {
            try
            {
                byte[] unlocked = MemoryTimingUnlock.Apply(source);
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                string? path = SystemFileSaveDialog.PickFile(hwnd,
                    $"ram-unlocked-{DateTime.Now:yyyyMMdd-HHmmss}.bin", text["BiosImageFilter"], ".bin");
                if (path is null) return;
                File.WriteAllBytes(path, unlocked);
                AddRow(unlock, text["RamUnlockedSaved"], path);
            }
            catch (Exception error)
            {
                SetNotice(RamNoticeBar, text["Error"], LocalizedErrorMessage(error), InfoBarSeverity.Error);
            }
        };
        unlock.Children.Add(action);
        var write = new Button
        {
            Content = text["RamUnlockWrite"],
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = unlockPlan.CanApply
        };
        write.Click += async (_, _) =>
        {
            try
            {
                await FlashUnlockedRamAsync(source, MemoryTimingUnlock.Apply(source));
            }
            catch (Exception error)
            {
                SetNotice(RamNoticeBar, text["Error"], LocalizedErrorMessage(error), InfoBarSeverity.Error);
            }
        };
        unlock.Children.Add(write);
        unlock.Children.Add(Label(unlockPlan.CanApply
            ? text["RamUnlockReady"] : text["RamUnlockPending"]));
        if (!unlockPlan.CanApply && !report.TimingOverridePresent)
            unlock.Children.Add(Label(text["RamUnlockNothing"]));

        StackPanel more = Card(RamResults, text["RamMoreTitle"]);
        foreach (string line in text["RamMoreList"].Split('\n'))
            more.Children.Add(Label(line.TrimEnd('\r')));

        ShowSystemMemory();
        ShowSpdModules();
        ShowNumaTopology();
        ShowMemoryStability();
    }

    private void ShowSpdModules()
    {
        StackPanel card = Card(RamResults, text["RamSpdTitle"]);
        card.Children.Add(Label(text["RamSpdHint"]));
        var open = new Button
        {
            Content = text["RamSpdOpen"],
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var details = new StackPanel { Spacing = 4 };
        open.Click += (_, _) =>
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            string? path = SystemFileOpenDialog.PickSingleFile(hwnd, [new("SPD dump", [".bin", ".spd", ".rom"])]);
            if (path is null) return;
            details.Children.Clear();
            SpdModule? module = SpdParser.Parse(File.ReadAllBytes(path));
            if (module is null)
            {
                details.Children.Add(Label(text["RamSpdInvalid"]));
                return;
            }
            AddRow(details, "SPD", module.Standard);
            AddRow(details, text["RamManufacturer"], module.Manufacturer);
            AddRow(details, text["RamPartNumber"], module.PartNumber);
            AddRow(details, text["RamDeviceSize"], $"{module.CapacityMb:N0} MB");
            AddRow(details, text["RamRanks"], module.Ranks.ToString(text.Culture));
            AddRow(details, "DRAM", module.DramManufacturer);
            AddRow(details, "Timings", module.TimingText);
        };
        card.Children.Add(open);
        card.Children.Add(details);
    }

    private void ShowSystemMemory()
    {
        StackPanel card = Card(RamResults, text["RamSystemTitle"]);
        byte[]? table = SmbiosTableReader.Read();
        if (table is null)
        {
            card.Children.Add(Label(text["RamNoSmbios"]));
            return;
        }
        SmbiosMemoryReport memory = SmbiosMemory.Parse(table);
        AddRow(card, text["RamTotalSize"], $"{memory.TotalSizeMb:N0} MB");
        AddRow(card, text["RamEccMode"], memory.ErrorCorrection switch
        {
            5 => text["RamEccSingle"],
            6 => text["RamEccMulti"],
            3 or 4 or 0 => text["RamEccNone"],
            _ => string.Format(text.Culture, text["RamEccOther"], memory.ErrorCorrection)
        });
        if (memory.Devices.Count == 0) card.Children.Add(Label(text["RamNoSmbios"]));
        foreach (SmbiosMemoryDevice device in memory.Devices)
        {
            string identity = $"{device.Manufacturer} {device.PartNumber}".Trim();
            string speed = device.ConfiguredSpeedMt != 0
                ? $"{device.ConfiguredSpeedMt} MT/s"
                : text["RamRunningUnknown"];
            if (device.SpeedMt != 0 && device.SpeedMt != device.ConfiguredSpeedMt)
                speed += " " + string.Format(text.Culture, text["RamModuleMax"], device.SpeedMt);
            card.Children.Add(Label($"{device.Locator}: {device.SizeMb:N0} MB / {speed}" +
                (device.EccCapable ? " / ECC" : string.Empty) +
                (identity.Length != 0 ? $" / {identity}" : string.Empty)));
        }
    }

    private void ShowNumaTopology()
    {
        StackPanel card = Card(RamResults, text["RamNumaTitle"]);
        IReadOnlyList<NumaNode> nodes = NumaTopologyReader.Read();
        if (nodes.Count == 0)
        {
            card.Children.Add(Label(text["RamNumaNone"]));
            return;
        }
        foreach (NumaNode node in nodes)
        {
            AddRow(card, string.Format(text.Culture, text["RamNumaNode"], node.Node),
                $"{text["RamNumaCpus"]}: {node.ProcessorCount} (0x{node.ProcessorMask:X})");
        }
    }

    private void ShowMemoryStability()
    {
        StackPanel card = Card(RamResults, text["RamStabilityTitle"]);
        card.Children.Add(Label(text["RamStabilityHint"]));
        var run = new Button
        {
            Content = text["RamStabilityRun"],
            HorizontalAlignment = HorizontalAlignment.Left
        };
        TextBlock status = Label(string.Empty);
        run.Click += async (_, _) =>
        {
            run.IsEnabled = false;
            status.Text = text["RamStabilityRunning"];
            try
            {
                MemoryTestResult result = await Task.Run(() => MemoryTester.Run(new byte[128 * 1024 * 1024]));
                status.Text = string.Format(text.Culture, text["RamStabilityResult"],
                    result.Errors, result.Passes, result.MegabytesPerSecond);
            }
            catch (OutOfMemoryException)
            {
                status.Text = text["RamStabilityNoMemory"];
            }
            finally
            {
                run.IsEnabled = true;
            }
        };
        card.Children.Add(run);
        card.Children.Add(status);
    }

    private async Task FlashUnlockedRamAsync(byte[] currentImage, byte[] unlocked)
    {
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            string? destination = SystemFileSaveDialog.PickFile(hwnd,
                $"spi-backup-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bin",
                text["BiosImageFilter"], ".bin");
            if (string.IsNullOrWhiteSpace(destination)) return;
            await RunOperation(async token =>
            {
                RamNoticeBar.IsOpen = false;
                using var gate = new Semaphore(1, 1, ApplicationIdentity.SpiReadSemaphoreName);
                if (!gate.WaitOne(0))
                {
                    throw new IOException(OperationError.SpiBusy);
                }
                try
                {
                    var reporter = new Progress<double>(value =>
                        Progress.Value = value * UiDesign.ProgressPercentageScale);
                    VerifiedFirmwareDump backup = await Task.Run(async () =>
                    {
                        using var driver = ThrottleStopDriver.Open(cancellationToken: token);
                        return await VerifiedDump.CreateAsync(new X99SpiReader(driver), destination, reporter, token,
                            requiredScope: FirmwareReadScope.FullSpi);
                    }, token);
                    // Keep the verified recovery file available throughout confirmation and flashing.
                    using FileStream backupLock = File.OpenRead(backup.Image.FilePath);
                    byte[] backupBytes = await BiosImageLoader.ReadVerifiedBytesAsync(backup.Image, token);
                    if (!backupBytes.AsSpan().SequenceEqual(currentImage))
                    {
                        throw new IOException(OperationError.FlashSourceChanged);
                    }
                    string backupPath = backup.Image.FilePath;
                    SetNotice(RamNoticeBar, text["IntelMeCleanSaved"], backupPath, InfoBarSeverity.Success);
                    var dialog = new ContentDialog
                    {
                        Title = text["RamUnlockWrite"],
                        Content = new TextBlock
                        {
                            Text = string.Format(text.Culture, text["RamFlashConfirm"], backupPath),
                            TextWrapping = TextWrapping.Wrap,
                            IsTextSelectionEnabled = true
                        },
                        PrimaryButtonText = text["RamUnlockWrite"],
                        CloseButtonText = text["Cancel"],
                        DefaultButton = ContentDialogButton.Close
                    };
                    if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
                    token.ThrowIfCancellationRequested();
                    await BiosImageLoader.ReadVerifiedBytesAsync(backup.Image, token);
                    Progress.Value = 0;
                    FirmwareFlashResult result = await Task.Run(() =>
                    {
                        using var driver = ThrottleStopDriver.Open(cancellationToken: token);
                        return new X99SpiFlasher(driver).FlashBios(
                            unlocked, BiosImageLoader.Analyze(unlocked), reporter, token);
                    }, token);
                    SetNotice(RamNoticeBar, text["Completed"],
                        string.Format(text.Culture, text["RamFlashCompleted"], result.ChangedSectors,
                            result.BiosSha256, backupPath), InfoBarSeverity.Success);
                }
                finally
                {
                    gate.Release();
                }
            }, UiOperationKind.FlashingRamImage);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.FlashingRamImage, error);
        }
    }
}
