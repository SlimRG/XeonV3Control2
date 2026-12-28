using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using XeonV3Control.Core;

namespace CollectionHarness;

/// <summary>
/// Per-file offline pipeline: open -> analyze -> S3 detect -> TurboBoost prepare ->
/// install Unlock DXE (test undervolt profile) -> install S3 PEIM -> remove S3 PEIM ->
/// remove Unlock DXE. Originals are only ever read; every artifact lands in the work
/// directory and the original is re-hashed at the end.
/// </summary>
internal static class Pipeline
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static async Task<FileResult> ProcessGroupAsync(
        string sha,
        IReadOnlyList<CollectionFile> group,
        string artifactDir,
        string resultsRoot,
        Options options,
        CancellationToken token)
    {
        CollectionFile first = group[0];
        Directory.CreateDirectory(artifactDir);

        var stages = new List<StageResult>();
        string finalStatus = "Failed";
        string? failureStage = null;
        string? failureReason = null;
        string container = Path.GetExtension(first.Path).ToLowerInvariant();
        bool isPackage = FirmwarePackageLoader.IsPackagePath(first.Path);
        string sniffed = SniffContainer(first.Path, deep: !isPackage);
        bool extensionSupported = FirmwarePackageLoader.HasSupportedInputExtension(first.Path);
        int candidateCount = 0;
        string? imageKind = null;
        long imageSize = 0;
        bool s3Profile = false;
        string? s3Block = null;
        string s3State = "Unknown";
        string? prepareReason = null;
        bool prepareCanExecute = false;
        string currentPath = first.Path;
        string currentSha = first.Sha256;
        BiosImage image;
        long totalStart = Stopwatch.GetTimestamp();

        async Task<FileResult> Finish(string final, string? fStage, string? fReason)
        {
            string after = ComputeSha256(first.Path);
            FileResult result = new(
                sha,
                group.Select(g => g.RelativePath).OrderBy(p => p, StringComparer.Ordinal).ToArray(),
                first.Manufacturer, first.Model, first.BiosVersion,
                container, sniffed, extensionSupported, isPackage, candidateCount, imageKind, imageSize,
                s3Profile, s3Block, s3State, prepareReason, prepareCanExecute,
                stages.ToArray(), final, fStage, fReason,
                first.Sha256, after,
                string.Equals(first.Sha256, after, StringComparison.Ordinal),
                Stopwatch.GetElapsedTime(totalStart).Milliseconds);
            await File.WriteAllTextAsync(
                Path.Combine(resultsRoot, sha + ".json"),
                JsonSerializer.Serialize(result, JsonOptions), token);
            if (!options.KeepArtifacts)
            {
                try { Directory.Delete(artifactDir, recursive: true); }
                catch (IOException) { /* keep on disk pressure */ }
            }
            return result;
        }

        // ---------- open ----------
        var sw = Stopwatch.StartNew();
        try
        {
            if (isPackage)
            {
                FirmwarePackageInspection package = await FirmwarePackageLoader.InspectAsync(first.Path, token);
                candidateCount = package.Candidates.Count;
                if (package.Candidates.Count == 0)
                    throw new InvalidDataException(OperationError.PackageNoBiosImage);

                FirmwarePackageCandidate selected = package.Candidates
                    .OrderByDescending(c => c.ConfidenceScore)
                    .ThenBy(c => c.LogicalPath, StringComparer.Ordinal)
                    .First();
                currentPath = Path.Combine(artifactDir, "00-source.bin");
                await File.WriteAllBytesAsync(currentPath, selected.Data.ToArray(), token);
                image = await BiosImageLoader.LoadValidatedAsync(currentPath, token);
                if (!string.Equals(image.Sha256, selected.Image.Sha256, StringComparison.Ordinal))
                    throw new IOException(OperationError.OutputVerification);
            }
            else
            {
                currentPath = first.Path;
                image = await BiosImageLoader.LoadValidatedAsync(currentPath, token);
            }

            sw.Stop();
            currentSha = image.Sha256;
            imageKind = image.Kind.ToString();
            imageSize = image.Size;
            stages.Add(new StageResult("open", "ok", null, sw.ElapsedMilliseconds, currentSha));
            finalStatus = "Opened";
        }
        catch (Exception e)
        {
            sw.Stop();
            failureStage = "open";
            failureReason = Describe(e);
            stages.Add(new StageResult("open", "failed", failureReason, sw.ElapsedMilliseconds, null));
            return await Finish("Failed", failureStage, failureReason);
        }

        // ---------- detect (S3) ----------
        sw.Restart();
        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(currentPath, token);
            s3Profile = TurboBoostUnlockImageUpdater.HasS3ResumeProfile(image);
            s3State = image.TurboS3Resume.ToString();
            s3Block = TurboS3ResumeImageUpdater.Diagnose(bytes, image).ToString();
            sw.Stop();
            stages.Add(new StageResult("detect", "ok", s3Block, sw.ElapsedMilliseconds, null));
        }
        catch (Exception e)
        {
            sw.Stop();
            stages.Add(new StageResult("detect", "failed", Describe(e), sw.ElapsedMilliseconds, null));
        }

        // ---------- prepare ----------
        sw.Restart();
        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(currentPath, token);
            TurboBoostSetupPlan plan = TurboBoostSetupImageUpdater.Plan(bytes, image, token);
            prepareReason = plan.Reason;
            prepareCanExecute = plan.CanExecute;
            if (plan.CanExecute)
            {
                byte[] output = TurboBoostSetupImageUpdater.Apply(bytes, plan, token);
                string prepared = Path.Combine(artifactDir, "01-prepared.bin");
                await File.WriteAllBytesAsync(prepared, output, token);
                image = await BiosImageLoader.LoadValidatedAsync(prepared, token);
                currentPath = prepared;
                currentSha = image.Sha256;
                sw.Stop();
                stages.Add(new StageResult("prepare", "ok", null, sw.ElapsedMilliseconds, currentSha));
                finalStatus = "Prepared";
            }
            else
            {
                sw.Stop();
                stages.Add(new StageResult("prepare", "blocked", prepareReason, sw.ElapsedMilliseconds, null));
            }
        }
        catch (Exception e)
        {
            sw.Stop();
            failureStage = "prepare";
            failureReason = Describe(e);
            stages.Add(new StageResult("prepare", "failed", failureReason, sw.ElapsedMilliseconds, null));
            return await Finish("Opened", failureStage, failureReason);
        }

        if (!prepareCanExecute || options.PrepareOnly)
            return await Finish(finalStatus, failureStage, failureReason);

        // ---------- mutation chain ----------
        UndervoltProfile profile = UndervoltProfile.Create([new UndervoltPackage(0, -20, -20, -20)]);

        async Task<bool> Mutation(
            string name, string outFile,
            Func<string, string, string, CancellationToken, Task<BiosImage>> action,
            string successStatus)
        {
            sw.Restart();
            try
            {
                BiosImage result = await action(currentPath, Path.Combine(artifactDir, outFile), currentSha, token);
                sw.Stop();
                currentPath = Path.Combine(artifactDir, outFile);
                currentSha = result.Sha256;
                stages.Add(new StageResult(name, "ok", null, sw.ElapsedMilliseconds, currentSha));
                finalStatus = successStatus;
                return true;
            }
            catch (Exception e)
            {
                sw.Stop();
                failureStage = name;
                failureReason = Describe(e);
                stages.Add(new StageResult(name, "failed", failureReason, sw.ElapsedMilliseconds, null));
                return false;
            }
        }

        if (!await Mutation("unlock-install", "02-unlock.bin",
                (s, d, h, t) => TurboBoostUnlockImageUpdater.InstallFileAsync(s, d, h, profile, t),
                "UnlockInstalled"))
            return await Finish(finalStatus, failureStage, failureReason);

        if (!await Mutation("s3-install", "03-s3.bin",
                (s, d, h, t) => TurboS3ResumeImageUpdater.SetEnabledFileAsync(s, d, h, true, t),
                "S3Installed"))
            return await Finish(finalStatus, failureStage, failureReason);

        if (!await Mutation("s3-remove", "04-s3-removed.bin",
                (s, d, h, t) => TurboS3ResumeImageUpdater.SetEnabledFileAsync(s, d, h, false, t),
                "S3Removed"))
            return await Finish(finalStatus, failureStage, failureReason);

        if (!await Mutation("unlock-remove", "05-final.bin",
                TurboBoostUnlockImageUpdater.RemoveFileAsync,
                "Complete"))
            return await Finish(finalStatus, failureStage, failureReason);

        return await Finish("Complete", null, null);
    }

    private static string Describe(Exception e)
    {
        string message = e is InvalidDataException ide ? ide.Message : e.Message;
        return string.IsNullOrWhiteSpace(message) ? e.GetType().Name : $"{e.GetType().Name}: {message}";
    }

    /// <summary>
    /// Cheap magic-byte classification of the real container. The deep scan (UEFI FV
    /// signature) only runs for files whose extension is not a known package, so the
    /// report can say what an unsupported-extension file actually is.
    /// </summary>
    private static string SniffContainer(string path, bool deep)
    {
        byte[] head = new byte[64];
        int read = 0;
        using (FileStream stream = File.OpenRead(path))
        {
            while (read < head.Length)
            {
                int n = stream.Read(head, read, head.Length - read);
                if (n <= 0) break;
                read += n;
            }
        }

        if (read >= 4)
        {
            if (head[0] == 0x50 && head[1] == 0x4B) return "zip";
            if (head[0] == 0x52 && head[1] == 0x61 && head[2] == 0x72 && head[3] == 0x21) return "rar";
            if (head[0] == 0x37 && head[1] == 0x7A && head[2] == 0xBC && head[3] == 0xAF) return "7z";
            if (head[0] == 0x4D && head[1] == 0x5A) return "pe-exe";
            if (head[0] == 0x7F && head[1] == 0x45 && head[2] == 0x4C && head[3] == 0x46) return "elf";
            if (head[0] == 0x1F && head[1] == 0x8B) return "gz";
            if (head[0] == 0x42 && head[1] == 0x5A && head[2] == 0x68) return "bz2";
            if (head[0] == 0xFD && head[1] == 0x37 && head[2] == 0x7A && head[3] == 0x58) return "xz";
            if (head[0] == 0x28 && head[1] == 0xB5 && head[2] == 0x2F && head[3] == 0xFD) return "zst";
        }

        if (deep)
        {
            const int cap = 32 * 1024 * 1024;
            byte[] data = new byte[cap];
            using FileStream stream = File.OpenRead(path);
            int total = 0;
            int filled;
            while (total < cap && (filled = stream.Read(data, total, cap - total)) > 0) total += filled;
            if (data.AsSpan(0, total).IndexOf("_FVH"u8) >= 0) return "raw-uefi";
        }

        return "unknown";
    }

    private static string ComputeSha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
