using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace XeonV3Control.Core;

/// <summary>
/// Generates NVIDIA unlock assets with the official nv-uefi-unlocker maker
/// (bundled assets-x86_64-windows.exe + make-usbroot.ps1). Requires network on first use.
/// </summary>
public sealed class NvUnlockGeneratedAssets : IDisposable
{
    private readonly string root;
    public string Directory { get; }

    internal NvUnlockGeneratedAssets(string root, string directory)
    {
        this.root = root;
        Directory = directory;
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(root))
                System.IO.Directory.Delete(root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public static class NvUnlockAssetTool
{
    public static readonly IReadOnlyList<string> SupportedFamilies = ["40", "30", "20", "16"];

    public static NvUnlockGeneratedAssets Generate(string family, CancellationToken token = default)
    {
        if (!SupportedFamilies.Contains(family, StringComparer.Ordinal))
            throw new ArgumentOutOfRangeException(nameof(family));

        string root = Path.Combine(Path.GetTempPath(), "xeonv3-nvuu-" + Guid.NewGuid().ToString("N"));
        string tool = Path.Combine(root, "tool");
        string output = Path.Combine(root, "out");
        string work = Path.Combine(root, "work");
        Directory.CreateDirectory(tool);
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(work);
        try
        {
            string assets = Path.Combine(tool, "assets-x86_64-windows.exe");
            string script = Path.Combine(tool, "make-usbroot.ps1");
            string boot = Path.Combine(tool, "BOOTX64.EFI");
            Extract("XeonV3NvUu.assets.exe", assets);
            Extract("XeonV3NvUu.make-usbroot.ps1", script);
            Extract("XeonV3NvUu.BOOTX64.EFI", boot);

            var start = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string arg in new[]
                     {
                         "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-Family", family, "-Out", output, "-Work", work,
                         "-AssetsExe", assets, "-BootEfi", boot,
                         "-NoInstallPrompt", "-Quiet", "-SkipGspCheck"
                     })
            {
                start.ArgumentList.Add(arg);
            }

            using Process process = Process.Start(start)
                ?? throw new InvalidOperationException("NvUnlockAssetToolUnavailable");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(token);
            Task<string> stderr = process.StandardError.ReadToEndAsync(token);
            if (!process.WaitForExit(20 * 60 * 1000))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw new TimeoutException("NvUnlockAssetToolTimeout");
            }
            string outputText = stdout.GetAwaiter().GetResult();
            string errorText = stderr.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
                throw new InvalidOperationException("NvUnlockAssetToolFailed: " + Tail(errorText + "\n" + outputText));
            if (!Directory.EnumerateFiles(output, "booter_load_*.bin", SearchOption.TopDirectoryOnly).Any() ||
                !Directory.EnumerateFiles(output, "*.bin", SearchOption.TopDirectoryOnly).Any())
                throw new InvalidDataException("NvUnlockAssetsMissing");
            return new NvUnlockGeneratedAssets(root, output);
        }
        catch
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void Extract(string resource, string destination)
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)
            ?? throw new InvalidDataException("NvUnlockAssetResourceMissing: " + resource);
        using var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.CopyTo(file);
    }

    private static string Tail(string text)
    {
        text = text.Trim();
        return text.Length <= 1200 ? text : text[^1200..];
    }
}
