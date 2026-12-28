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

        ShowMemoryInventory(image);
        ShowMemoryTimings(source, image, report);
        ShowNumaTopology(source, image);
        ShowMemoryMap();
        ShowMemoryUnlock(source, image, report);
        ShowMemoryStability();
    }

    private void ShowMemoryInventory(BiosImage image)
    {
        StackPanel inventory = Card(RamResults, text["RamInventoryTitle"]);
        BoardMemoryAvailability availability = MemoryBoardGate.Evaluate(image, X99HostProbe.IsX99Host());
        if (availability == BoardMemoryAvailability.Available)
        {
            ShowSmbiosInventory(inventory);
            ShowLiveSpdRead(inventory, image);
        }
        else
        {
            string reasonKey = availability == BoardMemoryAvailability.UnsupportedImage
                ? "RamBoardInfoUnavailableImage"
                : "RamBoardInfoUnavailableHost";
            inventory.Children.Add(Label(text[reasonKey]));
        }
        ShowSpdDumpFallback(inventory);
    }

    private void ShowSmbiosInventory(StackPanel inventory)
    {
        inventory.Children.Add(Label(text["RamSystemTitle"]));
        byte[]? table = SmbiosTableReader.Read();
        if (table is null)
        {
            inventory.Children.Add(Label(text["RamNoSmbios"]));
            return;
        }
        SmbiosMemoryReport memory = SmbiosMemory.Parse(table);
        AddRow(inventory, text["RamTotalSize"], $"{memory.TotalSizeMb:N0} MB");
        AddRow(inventory, text["RamEccMode"], MemoryEccText(memory.ErrorCorrection));
        string[] speeds = memory.Devices.Select(device => device.EffectiveSpeedMt)
            .Where(speed => speed > 0).Distinct().Order().Select(speed => $"{speed} MT/s").ToArray();
        AddRow(inventory, text["RamFrequency"], speeds.Length == 0
            ? text["NotAvailable"] : string.Join(text["InlineListSeparator"], speeds));
        if (memory.Devices.Count == 0)
        {
            inventory.Children.Add(Label(text["RamNoSmbios"]));
            return;
        }
        foreach (SmbiosMemoryChannelGroup group in SmbiosMemoryTopology.Group(memory.Devices))
        {
            string socket = group.Socket is int socketNumber
                ? socketNumber.ToString(text.Culture)
                : text["RamUnknown"];
            string channel = group.ChannelKnown ? group.Channel : text["RamUnknown"];
            inventory.Children.Add(Label(string.Format(text.Culture, text["RamChannelGroupFormat"], socket, channel)));
            foreach (SmbiosMemorySlot slot in group.Slots)
            {
                string locator = string.IsNullOrWhiteSpace(slot.Locator) ? text["NotAvailable"] : slot.Locator;
                string bank = string.IsNullOrWhiteSpace(slot.BankLocator) ? text["NotAvailable"] : slot.BankLocator;
                string heading = string.Format(text.Culture, text["RamSlotLocatorFormat"], locator, bank);
                AddRow(inventory, heading, MemoryDeviceText(slot.Device));
            }
        }
    }

    private string MemoryEccText(byte errorCorrection) => errorCorrection switch
    {
        5 => text["RamEccSingle"],
        6 => text["RamEccMulti"],
        3 or 4 or 0 => text["RamEccNone"],
        _ => string.Format(text.Culture, text["RamEccOther"], errorCorrection)
    };

    private string MemoryDeviceText(SmbiosMemoryDevice device)
    {
        string speed = device.ConfiguredSpeedMt != 0
            ? $"{device.ConfiguredSpeedMt} MT/s"
            : text["RamRunningUnknown"];
        if (device.SpeedMt != 0 && device.SpeedMt != device.ConfiguredSpeedMt)
        {
            speed += " " + string.Format(text.Culture, text["RamModuleMax"], device.SpeedMt);
        }
        string value = $"{device.SizeMb:N0} MB / {speed}";
        string memoryType = MemoryTypeName(device.MemoryType);
        if (memoryType.Length != 0) value += " / " + memoryType;
        value += " / " + text[device.EccCapable ? "RamEccTag" : "RamNonEccTag"];
        string identity = $"{device.Manufacturer} {device.PartNumber}".Trim();
        if (identity.Length != 0)
        {
            value += " / " + identity;
        }
        return value;
    }

    private string MemoryTypeName(byte memoryType) => memoryType switch
    {
        0x18 => "DDR3",
        0x1A => "DDR4",
        0x22 => "DDR5",
        0 or 2 => string.Empty,
        _ => string.Format(text.Culture, text["RamMemoryTypeFormat"], memoryType)
    };

    private void ShowLiveSpdRead(StackPanel inventory, BiosImage image)
    {
        inventory.Children.Add(Label(text["RamSpdSection"]));
        inventory.Children.Add(Label(text["RamSpdLiveHint"]));
        var results = new StackPanel { Spacing = 4 };
        var read = new Button
        {
            Content = text["RamSpdLiveRead"],
            HorizontalAlignment = HorizontalAlignment.Left
        };
        read.Click += async (_, _) =>
        {
            if (operation is not null || !ReferenceEquals(activeImage, image))
            {
                return;
            }
            await RunOperation(async token =>
            {
                SmbusSpdReport report = await Task.Run(() =>
                {
                    using var driver = ThrottleStopDriver.OpenForSmbus(token);
                    return SmbusSpdReader.ReadAll(driver, token);
                }, token);
                if (!ReferenceEquals(activeImage, image))
                {
                    return;
                }
                results.Children.Clear();
                RenderSpdReport(results, report);
                int found = report.Modules.Count(module => module.Success);
                if (found == 0)
                {
                    SetNotice(RamNoticeBar, text["Completed"], text["RamSpdNoModules"], InfoBarSeverity.Warning);
                }
                else
                {
                    SetNotice(RamNoticeBar, text["Completed"],
                        string.Format(text.Culture, text["RamSpdLiveSuccess"], found), InfoBarSeverity.Success);
                }
            }, UiOperationKind.ReadingMemorySpd);
        };
        inventory.Children.Add(read);
        inventory.Children.Add(results);
    }

    private void RenderSpdReport(StackPanel host, SmbusSpdReport report)
    {
        foreach (SmbusSpdResult module in report.Modules.Where(module => module.Success))
        {
            if (module.Module is not { } parsed)
            {
                continue;
            }
            host.Children.Add(Label(string.Format(text.Culture, text["RamSpdFoundAtFormat"], module.Address)));
            RenderSpdModuleDetails(host, parsed, module.Address);
            host.Children.Add(Label(text["RamSpdSlotMappingUnknown"]));
        }
        foreach (SmbusSpdResult failure in report.Modules.Where(module => !module.Success))
        {
            AddRow(host, string.Format(text.Culture, text["RamSpdAddressFormat"], failure.Address),
                text[SpdErrorKey(failure.Error)]);
        }
    }

    private static string SpdErrorKey(SmbusSpdError error) => error switch
    {
        SmbusSpdError.NoDevice => "RamSpdErrNoDevice",
        SmbusSpdError.Busy => "RamSpdErrBusy",
        SmbusSpdError.Timeout => "RamSpdErrTimeout",
        SmbusSpdError.DeviceError => "RamSpdErrDevice",
        SmbusSpdError.BusError => "RamSpdErrBus",
        SmbusSpdError.Failed => "RamSpdErrFailed",
        SmbusSpdError.UnsupportedSpd => "RamSpdErrUnsupported",
        _ => "RamSpdErrInvalid"
    };

    private void ShowSpdDumpFallback(StackPanel inventory)
    {
        inventory.Children.Add(Label(text["RamSpdDumpSection"]));
        inventory.Children.Add(Label(text["RamSpdHint"]));
        var open = new Button
        {
            Content = text["RamSpdOpen"],
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var details = new StackPanel { Spacing = 4 };
        open.Click += (_, _) =>
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            string? path = SystemFileOpenDialog.PickSingleFile(hwnd,
                [new(text["RamSpdDumpSection"], [".bin", ".spd", ".rom"])]);
            if (path is null)
            {
                return;
            }
            details.Children.Clear();
            SpdModule? module;
            try
            {
                module = SpdParser.Parse(File.ReadAllBytes(path));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                SetNotice(RamNoticeBar, text["Error"], LocalizedErrorMessage(error), InfoBarSeverity.Error);
                return;
            }
            if (module is null)
            {
                details.Children.Add(Label(text["RamSpdInvalid"]));
                return;
            }
            RenderSpdModuleDetails(details, module, null);
        };
        inventory.Children.Add(open);
        inventory.Children.Add(details);
    }

    private void RenderSpdModuleDetails(StackPanel host, SpdModule module, byte? address)
    {
        if (address is byte smbusAddress)
        {
            AddRow(host, text["RamSpdAddress"], $"0x{smbusAddress:X2}");
        }
        AddRow(host, text["RamSpdStandard"], module.Standard);
        AddRow(host, text["RamSpdModuleType"], module.ModuleType);
        AddRow(host, text["RamManufacturer"], module.Manufacturer);
        AddRow(host, text["RamDramManufacturer"], module.DramManufacturer);
        AddRow(host, text["RamPartNumber"], module.PartNumber);
        AddRow(host, text["RamDeviceSize"], $"{module.CapacityMb:N0} MB");
        AddRow(host, text["RamRanks"], module.Ranks.ToString(text.Culture));
        AddRow(host, text["RamSpdEcc"], text[module.Ecc ? "RamSpdEccPresent" : "RamSpdEccAbsent"]);
        AddRow(host, text["RamSpdTimings"], module.TimingText);
    }

    private void ShowMemoryTimings(byte[] source, BiosImage image, MemoryTimingReport report)
    {
        StackPanel timings = Card(RamResults, text["RamTimingsTitle"]);
        timings.Children.Add(Label(text["RamTrainedTimingsUnavailable"]));
        AddRow(timings, text["RamTimingMenu"],
            report.TimingOverridePresent ? text["RamPresent"] : text["RamAbsent"]);
        if (report.Controls.Count == 0)
        {
            timings.Children.Add(Label(text["RamControlsNone"]));
            return;
        }
        IReadOnlyDictionary<string, byte[]>? nvram = null;
        try
        {
            nvram = AmiNvram.ReadVariables(source, image);
        }
        catch (Exception error)
        {
            AppLog.Error(error);
        }
        byte[]? setup = null;
        nvram?.TryGetValue("IntelSetup", out setup);
        foreach (MemoryTimingControl control in report.Controls)
        {
            string value = $"0x{control.QuestionId:X4} / 0x{control.FormId:X4} / " +
                $"{control.StoreName}+0x{control.Offset:X}";
            if (control.Hidden)
            {
                value += " / " + (control.SuppressPatchable ? text["RamPatchable"] : text["RamHidden"]);
            }
            if (setup is not null && control.Offset + control.Width <= setup.Length)
            {
                uint raw = 0;
                for (int index = 0; index < control.Width; ++index)
                {
                    raw |= (uint)setup[control.Offset + index] << (8 * index);
                }
                value += $" / {text["RamCurrent"]} " + (raw == 0 ? text["RamAuto"] : raw.ToString(text.Culture));
            }
            else
            {
                value += $" / {text["RamCurrent"]} {text["NotAvailable"]}";
            }
            AddRow(timings, control.Prompt, value);
        }
    }

    private void ShowNumaTopology(byte[] source, BiosImage image)
    {
        StackPanel card = Card(RamResults, text["RamNumaTitle"]);
        BoardMemoryAvailability availability = MemoryBoardGate.Evaluate(image, X99HostProbe.IsX99Host());
        if (availability != BoardMemoryAvailability.Available)
        {
            string reasonKey = availability == BoardMemoryAvailability.UnsupportedImage
                ? "RamBoardInfoUnavailableImage"
                : "RamBoardInfoUnavailableHost";
            card.Children.Add(Label(text[reasonKey]));
            return;
        }
        IReadOnlyList<NumaNode> nodes = NumaTopologyReader.Read();
        if (nodes.Count == 0)
        {
            card.Children.Add(Label(text["RamNumaNone"]));
        }
        foreach (NumaNode node in nodes)
        {
            string processors = $"{text["RamNumaCpus"]}: {node.ProcessorCount} (0x{node.ProcessorMask:X})";
            if (node.AvailableMemoryBytes is ulong available)
            {
                processors += $" / {text["RamNumaMemory"]}: {available / (1024.0 * 1024.0):N0} MB";
            }
            AddRow(card, string.Format(text.Culture, text["RamNumaNode"], node.Node), processors);
        }
        NumaTopologyReport? profile = null;
        try
        {
            profile = NumaTopologyProfile.Inspect(source, image, 0);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        {
            AppLog.Error(error);
        }
        if (profile is { StoredSettings: true })
        {
            card.Children.Add(Label(text["RamNumaProfileSection"]));
            string absent = text["RamNumaProfileAbsent"];
            AddRow(card, "NUMA", profile.Numa ?? absent);
            AddRow(card, "Cluster-on-Die (COD)", profile.Cod ?? absent);
            AddRow(card, "Early Snoop", profile.EarlySnoop ?? absent);
            AddRow(card, "Home Snoop", profile.HomeSnoop ?? absent);
        }
    }

    private void ShowMemoryMap()
    {
        StackPanel card = Card(RamResults, text["RamMemoryMapTitle"]);
        card.Children.Add(Label(text["RamMemoryMapHint"]));
        IReadOnlyList<MemoryMapRange> ranges = SystemMemoryMapReader.Read();
        if (ranges.Count == 0)
        {
            card.Children.Add(Label(text["RamMemoryMapNone"]));
            return;
        }
        card.Children.Add(Label(string.Format(text.Culture, text["RamMemoryMapCount"], ranges.Count)));
        foreach (MemoryMapRange range in ranges.Take(64))
        {
            card.Children.Add(Label(string.Format(text.Culture, text["RamMemoryMapRangeFormat"],
                range.Start, range.EndExclusive, range.Length / (1024.0 * 1024.0))));
        }
    }

    private void ShowMemoryUnlock(byte[] source, BiosImage image, MemoryTimingReport report)
    {
        StackPanel unlock = Card(RamResults, text["RamUnlockTitle"]);
        AddRow(unlock, text["RamTimingMenu"],
            report.TimingOverridePresent ? text["RamPresent"] : text["RamAbsent"]);
        MemoryTimingUnlockPlan unlockPlan;
        try
        {
            unlockPlan = MemoryTimingUnlock.Plan(source);
        }
        catch (Exception error)
        {
            AppLog.Error(error);
            unlockPlan = new(false, string.Empty, 0, []);
        }
        bool canApply = unlockPlan.CanApply && IsVerifiedRamSource(image);
        if (unlockPlan.CanApply && !canApply)
        {
            unlock.Children.Add(Label(text["RamUnlockNeedsFullImage"]));
        }
        else if (canApply)
        {
            unlock.Children.Add(Label(text["RamUnlockReady"]));
        }
        else if (report.TimingOverridePresent)
        {
            unlock.Children.Add(Label(text["RamUnlockPending"]));
        }
        else
        {
            unlock.Children.Add(Label(text["RamUnlockNothing"]));
        }
        var action = new Button
        {
            Content = text["RamUnlockAction"],
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = canApply
        };
        action.Click += async (_, _) =>
        {
            if (operation is not null || !IsVerifiedRamSource(image))
            {
                return;
            }
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.RamTimingUnlock);
                BiosImage updated = await Task.Run(
                    () => MemoryTimingUnlock.PrepareFileAsync(image, destination, token), token);
                if (!ReferenceEquals(activeImage, image))
                {
                    return;
                }
                ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Ram);
                SetNotice(RamNoticeBar, text["Completed"], text["RamUnlockedActive"], InfoBarSeverity.Success);
            }, UiOperationKind.PreparingRamTimingUnlock);
        };
        unlock.Children.Add(action);
    }

    private bool IsVerifiedRamSource(BiosImage image) =>
        ReferenceEquals(activeImage, image) && image.Kind == ImageKind.IntelSpiImage && image.Issues.Count == 0;

    private readonly List<string> ramStabilityHistory = [];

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
        var history = new StackPanel { Spacing = 2 };
        foreach (string previous in ramStabilityHistory)
        {
            TextBlock line = Label(previous);
            line.Opacity = UiResources.Get<double>(UiResourceKeys.LayoutSecondaryTextOpacity);
            history.Children.Add(line);
        }
        run.Click += async (_, _) =>
        {
            run.IsEnabled = false;
            status.Text = text["RamStabilityRunning"];
            try
            {
                MemoryTestResult result = await Task.Run(() => MemoryTester.Run(new byte[128 * 1024 * 1024]));
                string summary = string.Format(text.Culture, text["RamStabilityResult"],
                    result.Errors, result.Passes, result.MegabytesPerSecond);
                status.Text = summary;
                ramStabilityHistory.Insert(0,
                    $"{DateTime.Now.ToString("g", text.Culture)} — {summary}");
                if (ramStabilityHistory.Count > 5) ramStabilityHistory.RemoveRange(5, ramStabilityHistory.Count - 5);
                history.Children.Clear();
                foreach (string previous in ramStabilityHistory)
                {
                    TextBlock line = Label(previous);
                    line.Opacity = UiResources.Get<double>(UiResourceKeys.LayoutSecondaryTextOpacity);
                    history.Children.Add(line);
                }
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
        if (ramStabilityHistory.Count != 0)
        {
            card.Children.Add(Label(text["RamStabilityHistory"]));
            card.Children.Add(history);
        }
    }
}
