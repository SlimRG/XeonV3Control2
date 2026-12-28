using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CollectionHarness;

internal static class Program
{
    private const string DefaultCollection =
        @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_collection_2026-09-06";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static async Task<int> Main(string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }

        string biosRoot = Path.Combine(options.CollectionRoot, "BIOS");
        string resultsRoot = Path.Combine(options.WorkRoot, "results");
        string artifactsRoot = Path.Combine(options.WorkRoot, "artifacts");
        Directory.CreateDirectory(resultsRoot);
        Directory.CreateDirectory(artifactsRoot);

        if (options.ReportOnly)
        {
            MergeReports(options, resultsRoot);
            Console.WriteLine($"Report written to {Path.Combine(options.WorkRoot, "report.md")}");
            return 0;
        }

        if (!Directory.Exists(biosRoot))
        {
            Console.Error.WriteLine($"BIOS root not found: {biosRoot}");
            return 2;
        }

        IReadOnlyDictionary<string, DatabaseRecord> db = LoadDatabase(options.CollectionRoot);
        List<CollectionFile> files = EnumerateFiles(biosRoot, db, options);
        Console.WriteLine($"Enumerated {files.Count} files, " +
            $"{files.Sum(f => f.Size) / (1024.0 * 1024 * 1024):F2} GiB");

        // Hash every file (this is also the "before" hash) and group by content.
        var bySha = new Dictionary<string, List<CollectionFile>>(StringComparer.OrdinalIgnoreCase);
        foreach (CollectionFile file in files)
        {
            file.Sha256 = ComputeSha256(file.Path);
            if (!bySha.TryGetValue(file.Sha256, out List<CollectionFile>? list))
                bySha[file.Sha256] = list = [];
            list.Add(file);
        }
        Console.WriteLine($"Unique content hashes: {bySha.Count}");

        var existing = LoadExistingResults(resultsRoot);
        List<KeyValuePair<string, List<CollectionFile>>> todo =
        [.. bySha.Where(kv => options.Force || !existing.ContainsKey(kv.Key))];
        Console.WriteLine($"To process: {todo.Count} (skipped {bySha.Count - todo.Count} already done)");
        if (todo.Count == 0)
        {
            MergeReports(options, resultsRoot);
            return 0;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        int done = 0;
        var stopwatch = Stopwatch.StartNew();
        await Parallel.ForEachAsync(todo, new ParallelOptions
        {
            MaxDegreeOfParallelism = options.Workers,
            CancellationToken = cts.Token,
        }, async (kv, token) =>
        {
            string sha = kv.Key;
            List<CollectionFile> group = kv.Value;
            string artifactDir = Path.Combine(artifactsRoot, sha);
            FileResult result = await Pipeline.ProcessGroupAsync(
                sha, group, artifactDir, resultsRoot, options, token);
            int n = Interlocked.Increment(ref done);
            if (n % 10 == 0 || n == todo.Count || cts.IsCancellationRequested)
            {
                Console.WriteLine($"[{n,4}/{todo.Count}] {result.FinalStatus,-15} " +
                    $"{result.Container,-6} {Path.GetFileName(group[0].RelativePath)} " +
                    $"({stopwatch.Elapsed:hh\\:mm\\:ss})");
            }
        });

        MergeReports(options, resultsRoot);
        Console.WriteLine($"Done in {stopwatch.Elapsed:hh\\:mm\\:ss}");
        return 0;
    }

    // ---------- enumeration ----------

    private static List<CollectionFile> EnumerateFiles(
        string biosRoot, IReadOnlyDictionary<string, DatabaseRecord> db, Options options)
    {
        var result = new List<CollectionFile>();
        foreach (string path in Directory.EnumerateFiles(biosRoot, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(biosRoot, path).Replace('\\', '/');
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (options.Vendor is not null &&
                !relative.StartsWith(options.Vendor + "/", StringComparison.OrdinalIgnoreCase))
                continue;

            db.TryGetValue(relative, out DatabaseRecord? record);
            string[] segments = relative.Split('/');
            result.Add(new CollectionFile(
                path,
                relative,
                new FileInfo(path).Length,
                record?.Manufacturer ?? (segments.Length > 0 ? segments[0] : null),
                record?.Model ?? (segments.Length > 1 ? segments[1] : null),
                record?.BiosVersion));
        }
        result.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return options.Limit > 0 ? result.Take(options.Limit).ToList() : result;
    }

    private static IReadOnlyDictionary<string, DatabaseRecord> LoadDatabase(string collectionRoot)
    {
        string csvPath = Path.Combine(collectionRoot, "x99_bios_database.csv");
        var map = new Dictionary<string, DatabaseRecord>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(csvPath)) return map;

        string[] lines = File.ReadAllLines(csvPath);
        if (lines.Length < 2) return map;
        string[] header = SplitCsv(lines[0]);
        int idxManufacturer = Array.IndexOf(header, "manufacturer");
        int idxModel = Array.IndexOf(header, "model");
        int idxVersion = Array.IndexOf(header, "bios_version");
        int idxPaths = Array.IndexOf(header, "file_paths");
        if (idxPaths < 0) return map;

        for (int i = 1; i < lines.Length; i++)
        {
            string[] row = SplitCsv(lines[i]);
            if (row.Length <= idxPaths) continue;
            string paths = row[idxPaths];
            if (string.IsNullOrWhiteSpace(paths)) continue;
            var record = new DatabaseRecord(
                idxManufacturer >= 0 && idxManufacturer < row.Length ? row[idxManufacturer] : null,
                idxModel >= 0 && idxModel < row.Length ? row[idxModel] : null,
                idxVersion >= 0 && idxVersion < row.Length ? row[idxVersion] : null);
            foreach (string raw in paths.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string key = raw.Trim().Replace('\\', '/');
                if (key.Length > 0) map[key] = record;
            }
        }
        return map;
    }

    private static string[] SplitCsv(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else quoted = false;
                }
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        fields.Add(sb.ToString());
        return [.. fields];
    }

    // ---------- results / report ----------

    private static Dictionary<string, FileResult> LoadExistingResults(string resultsRoot)
    {
        var map = new Dictionary<string, FileResult>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(resultsRoot)) return map;
        foreach (string path in Directory.EnumerateFiles(resultsRoot, "*.json"))
        {
            try
            {
                FileResult? result = JsonSerializer.Deserialize<FileResult>(
                    File.ReadAllText(path), JsonOptions);
                if (result is not null) map[result.Sha256] = result;
            }
            catch (JsonException) { /* skip corrupt */ }
        }
        return map;
    }

    private static void MergeReports(Options options, string resultsRoot)
    {
        Dictionary<string, FileResult> all = LoadExistingResults(resultsRoot);
        List<FileResult> results = [.. all.Values.OrderBy(r => r.Paths[0], StringComparer.Ordinal)];

        string jsonPath = Path.Combine(options.WorkRoot, "results.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(results, JsonOptions));

        var sb = new StringBuilder();
        sb.AppendLine("# Collection offline harness report");
        sb.AppendLine();
        sb.AppendLine($"- Collection: `{options.CollectionRoot}`");
        sb.AppendLine($"- Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- Unique images processed: **{results.Count}**");
        sb.AppendLine();

        int Opened() => results.Count(r => r.FinalStatus is not "Failed");
        int Prepared() => results.Count(r => r.FinalStatus is
            "Prepared" or "UnlockInstalled" or "S3Installed" or "S3Removed" or "Complete");
        int Complete() => results.Count(r => r.FinalStatus == "Complete");
        int S3Installed() => results.Count(r => r.FinalStatus is "S3Installed" or "S3Removed" or "Complete");
        int TotalFiles() => results.Sum(r => r.Paths.Count);
        int FilesOpened() => results.Where(r => r.FinalStatus is not "Failed").Sum(r => r.Paths.Count);
        int FilesPrepared() => results.Where(r => r.FinalStatus is
            "Prepared" or "UnlockInstalled" or "S3Installed" or "S3Removed" or "Complete").Sum(r => r.Paths.Count);

        sb.AppendLine("## Coverage");
        sb.AppendLine();
        sb.AppendLine("| Metric | Count | % of unique |");
        sb.AppendLine("| --- | --- | --- |");
        sb.AppendLine($"| Opened (any) | {Opened()} | {Pct(Opened(), results.Count)} |");
        sb.AppendLine($"| Opened + prepared | {Prepared()} | {Pct(Prepared(), results.Count)} |");
        sb.AppendLine($"| S3 PEIM installed | {S3Installed()} | {Pct(S3Installed(), results.Count)} |");
        sb.AppendLine($"| Full cycle (complete) | {Complete()} | {Pct(Complete(), results.Count)} |");
        sb.AppendLine();
        sb.AppendLine($"Files on disk represented: {TotalFiles()}");
        sb.AppendLine();
        sb.AppendLine("| File-level metric | Count | % of files |");
        sb.AppendLine("| --- | --- | --- |");
        sb.AppendLine($"| Files opened | {FilesOpened()} | {Pct(FilesOpened(), TotalFiles())} |");
        sb.AppendLine($"| Files opened + prepared | {FilesPrepared()} | {Pct(FilesPrepared(), TotalFiles())} |");
        sb.AppendLine();

        HashSet<string> serverVendors = new(StringComparer.OrdinalIgnoreCase)
            { "HPE", "Lenovo", "Supermicro", "Intel", "HP", "Inspur", "Dell", "ASRock Rack" };
        List<FileResult> servers = [.. results.Where(r =>
            r.Manufacturer is not null && serverVendors.Contains(r.Manufacturer))];
        List<FileResult> consumers = [.. results.Where(r =>
            r.Manufacturer is null || !serverVendors.Contains(r.Manufacturer))];
        int ConsumerOpened() => consumers.Count(r => r.FinalStatus is not "Failed");
        int ConsumerPrepared() => consumers.Count(r => r.FinalStatus is
            "Prepared" or "UnlockInstalled" or "S3Installed" or "S3Removed" or "Complete");
        sb.AppendLine("| Segment | Unique | Opened | Prepared | Prepared/Opened |");
        sb.AppendLine("| --- | --- | --- | --- | --- |");
        sb.AppendLine($"| Consumer X99 | {consumers.Count} | {ConsumerOpened()} | {ConsumerPrepared()} | {Pct(ConsumerPrepared(), ConsumerOpened())} |");
        sb.AppendLine($"| Server / vendor boards | {servers.Count} | {servers.Count(r => r.FinalStatus is not "Failed")} | {servers.Count(r => r.FinalStatus is "Prepared" or "UnlockInstalled" or "S3Installed" or "S3Removed" or "Complete")} | {Pct(servers.Count(r => r.FinalStatus is "Prepared" or "UnlockInstalled" or "S3Installed" or "S3Removed" or "Complete"), servers.Count(r => r.FinalStatus is not "Failed"))} |");
        sb.AppendLine();

        sb.AppendLine("## Final status");
        sb.AppendLine();
        sb.AppendLine("| Status | Count |");
        sb.AppendLine("| --- | --- |");
        foreach (IGrouping<string, FileResult> g in results.GroupBy(r => r.FinalStatus).OrderByDescending(g => g.Count()))
            sb.AppendLine($"| {g.Key} | {g.Count()} |");
        sb.AppendLine();

        sb.AppendLine("## Container format");
        sb.AppendLine();
        sb.AppendLine("| Extension | Count | In-process |");
        sb.AppendLine("| --- | --- | --- |");
        foreach (IGrouping<string, FileResult> g in results.GroupBy(r => r.Container).OrderByDescending(g => g.Count()))
            sb.AppendLine($"| {g.Key} | {g.Count()} | {(InProcess(g.Key) ? "yes" : "no")} |");
        sb.AppendLine();

        sb.AppendLine("## Extension-unsupported files by real content");
        sb.AppendLine();
        List<FileResult> unsupported = [.. results.Where(r => !r.ExtensionSupported)];
        sb.AppendLine($"Total: **{unsupported.Count}** (opened: {unsupported.Count(r => r.FinalStatus is not "Failed")})");
        sb.AppendLine();
        sb.AppendLine("| Extension | Sniffed | Opened | Count |");
        sb.AppendLine("| --- | --- | --- | --- |");
        foreach (IGrouping<(string, string, bool), FileResult> g in unsupported
                     .GroupBy(r => (r.Container, r.SniffedContainer, r.FinalStatus is not "Failed"))
                     .OrderByDescending(g => g.Count()))
            sb.AppendLine($"| {g.Key.Item1} | {g.Key.Item2} | {(g.Key.Item3 ? "yes" : "no")} | {g.Count()} |");
        sb.AppendLine();

        sb.AppendLine("## S3 detection");
        sb.AppendLine();
        int withS3 = results.Count(r => r.S3ResumeProfile);
        sb.AppendLine($"- Images with an S3 resume profile: **{withS3}** / {results.Count}");
        sb.AppendLine();
        sb.AppendLine("| Diagnose block | Count |");
        sb.AppendLine("| --- | --- |");
        foreach (IGrouping<string?, FileResult> g in results
                     .Where(r => r.S3Block is not null)
                     .GroupBy(r => r.S3Block).OrderByDescending(g => g.Count()))
            sb.AppendLine($"| {g.Key} | {g.Count()} |");
        sb.AppendLine();

        sb.AppendLine("## Prepare reasons (blocked / failed)");
        sb.AppendLine();
        foreach (IGrouping<string?, FileResult> g in results
                     .Where(r => r.PrepareReason is not null && !r.PrepareCanExecute)
                     .GroupBy(r => r.PrepareReason).OrderByDescending(g => g.Count()))
            sb.AppendLine($"- **{g.Key}** — {g.Count()}");
        sb.AppendLine();

        sb.AppendLine("## Failure classes");
        sb.AppendLine();
        foreach (IGrouping<(string?, string?), FileResult> g in results
                     .Where(r => r.FailureReason is not null)
                     .GroupBy(r => (r.FailureStage, r.FailureReason)).OrderByDescending(g => g.Count()))
            sb.AppendLine($"- **{g.Key.Item1}** / {g.Key.Item2} — {g.Count()}");
        sb.AppendLine();

        sb.AppendLine("## Vendor");
        sb.AppendLine();
        sb.AppendLine("| Vendor | Count | Opened | Prepared |");
        sb.AppendLine("| --- | --- | --- | --- |");
        foreach (IGrouping<string?, FileResult> g in results
                     .GroupBy(r => r.Manufacturer).OrderByDescending(g => g.Count()))
        {
            int opened = g.Count(r => r.FinalStatus is not "Failed");
            int prepared = g.Count(r => r.FinalStatus is
                "Prepared" or "UnlockInstalled" or "S3Installed" or "S3Removed" or "Complete");
            sb.AppendLine($"| {g.Key} | {g.Count()} | {opened} | {prepared} |");
        }
        sb.AppendLine();

        sb.AppendLine("## Non-X99 / server boards (Grantley/Supermax candidates)");
        sb.AppendLine();
        sb.AppendLine($"Server / vendor-board images: **{servers.Count}** of {results.Count}");
        sb.AppendLine();
        sb.AppendLine("| Vendor | Count | Opened | Prepared | Complete | Top failure class |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (IGrouping<string?, FileResult> g in servers
                     .GroupBy(r => r.Manufacturer).OrderByDescending(g => g.Count()))
        {
            int opened = g.Count(r => r.FinalStatus is not "Failed");
            int prepared = g.Count(r => r.FinalStatus is
                "Prepared" or "UnlockInstalled" or "S3Installed" or "S3Removed" or "Complete");
            int complete = g.Count(r => r.FinalStatus == "Complete");
            string topFail = g.Where(r => r.FailureReason is not null)
                .GroupBy(r => $"{r.FailureStage}/{r.FailureReason}")
                .OrderByDescending(x => x.Count()).FirstOrDefault()?.Key ?? "—";
            sb.AppendLine($"| {g.Key} | {g.Count()} | {opened} | {prepared} | {complete} | {topFail} |");
        }
        sb.AppendLine();

        int unchanged = results.Count(r => r.OriginalUnchanged);
        sb.AppendLine("## Original integrity");
        sb.AppendLine();
        sb.AppendLine($"- Originals unchanged after the run: **{unchanged}** / {results.Count}");
        sb.AppendLine();

        File.WriteAllText(Path.Combine(options.WorkRoot, "report.md"), sb.ToString());
    }

    private static bool InProcess(string extension) =>
        extension is ".zip" or ".7z" or ".rar" or ".tar" or ".tgz" or ".tbz" or ".tbz2" or ".txz"
            or ".gz" or ".bz2" or ".xz" or ".zst" or ".lzip" or ".exe"
            or ".bin" or ".rom" or ".fd" or ".cap" or ".bio" or ".bios" or ".img" or ".dump";

    private static string Pct(int part, int whole) =>
        whole == 0 ? "0%" : $"{100.0 * part / whole:F1}%";

    private static string ComputeSha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

// ---------- models ----------

internal sealed record CollectionFile(
    string Path,
    string RelativePath,
    long Size,
    string? Manufacturer,
    string? Model,
    string? BiosVersion)
{
    public string Sha256 { get; set; } = "";
}

internal sealed record DatabaseRecord(string? Manufacturer, string? Model, string? BiosVersion);

internal sealed record StageResult(
    string Stage,
    string Status,
    string? Reason,
    long ElapsedMs,
    string? OutputSha256);

internal sealed record FileResult(
    string Sha256,
    IReadOnlyList<string> Paths,
    string? Manufacturer,
    string? Model,
    string? BiosVersion,
    string Container,
    string SniffedContainer,
    bool ExtensionSupported,
    bool IsPackage,
    int CandidateCount,
    string? ImageKind,
    long ImageSize,
    bool S3ResumeProfile,
    string? S3Block,
    string S3State,
    string? PrepareReason,
    bool PrepareCanExecute,
    IReadOnlyList<StageResult> Stages,
    string FinalStatus,
    string? FailureStage,
    string? FailureReason,
    string OriginalShaBefore,
    string OriginalShaAfter,
    bool OriginalUnchanged,
    long TotalMs);

internal sealed class Options
{
    public string CollectionRoot { get; init; } = DefaultCollectionRoot;
    public string WorkRoot { get; init; } = "";
    public int Workers { get; init; } = 4;
    public int Limit { get; init; }
    public bool Force { get; init; }
    public bool KeepArtifacts { get; init; }
    public bool ReportOnly { get; init; }
    public bool PrepareOnly { get; init; }
    public string? Vendor { get; init; }

    private const string DefaultCollectionRoot =
        @"D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_collection_2026-09-06";

    public static Options Parse(string[] args)
    {
        string collection = DefaultCollectionRoot;
        string work = "";
        int workers = 4;
        int limit = 0;
        bool force = false, keep = false, reportOnly = false, prepareOnly = false;
        string? vendor = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--collection": collection = Args(args, ref i); break;
                case "--work": work = Args(args, ref i); break;
                case "--workers": workers = int.Parse(Args(args, ref i)); break;
                case "--limit": limit = int.Parse(Args(args, ref i)); break;
                case "--vendor": vendor = Args(args, ref i); break;
                case "--force": force = true; break;
                case "--keep-artifacts": keep = true; break;
                case "--report-only": reportOnly = true; break;
                case "--prepare-only": prepareOnly = true; break;
                default: throw new ArgumentException($"Unknown argument: {args[i]}");
            }
        }

        if (string.IsNullOrEmpty(work))
            work = Path.Combine(Directory.GetCurrentDirectory(), "work", "collection-harness");

        return new Options
        {
            CollectionRoot = Path.GetFullPath(collection),
            WorkRoot = Path.GetFullPath(work),
            Workers = Math.Max(1, workers),
            Limit = limit,
            Force = force,
            KeepArtifacts = keep,
            ReportOnly = reportOnly,
            PrepareOnly = prepareOnly,
            Vendor = vendor,
        };
    }

    private static string Args(string[] args, ref int i)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"Missing value for {args[i]}");
        return args[++i];
    }
}
