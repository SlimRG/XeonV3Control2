using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    }
}
