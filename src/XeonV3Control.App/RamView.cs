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
        unlock.Children.Add(Label(unlockPlan.CanApply
            ? text["RamUnlockReady"] : text["RamUnlockPending"]));
        if (!unlockPlan.CanApply && !report.TimingOverridePresent)
            unlock.Children.Add(Label(text["RamUnlockNothing"]));

        StackPanel more = Card(RamResults, text["RamMoreTitle"]);
        foreach (string line in text["RamMoreList"].Split('\n'))
            more.Children.Add(Label(line.TrimEnd('\r')));

        ShowSystemMemory();
        ShowNumaTopology();
        ShowMemoryStability();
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
            card.Children.Add(Label($"{device.Locator}: {device.SizeMb:N0} MB / {device.EffectiveSpeedMt} MT/s" +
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
}
