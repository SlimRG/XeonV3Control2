using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using XeonV3Control.Core;
using static XeonV3Control.App.Hardware.XeonPackageAffinity;

namespace XeonV3Control.App.Hardware;

internal sealed record UndervoltSearchResult(UndervoltProfile Profile, string HardwareKey, bool RatiosChanged,
    DateTimeOffset Completed, string SessionId = "", int SearchVersion = 0);

/// <summary>Explicitly started, temporary, per-package screening. No startup service or BIOS writes.</summary>
internal static partial class UndervoltSearch
{
    private const ulong Busy = 1UL << 63;
    private const uint OverrideMode = 1U << 20;
    private static readonly string JournalPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "XeonV3Control2", "undervolt-pending.json");
    private static readonly object MailboxLock = new();

    private static readonly string ResultPath = Path.Combine(Path.GetDirectoryName(JournalPath)!, "undervolt-result.json");
    private static DateTimeOffset BootTime => DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
    internal static UndervoltCheckpoint? Pending => File.Exists(JournalPath) ?
        UndervoltCheckpoint.ParseJournal(File.ReadAllBytes(JournalPath)) : null;
    internal static UndervoltSearchResult? Result
    {
        get
        {
            if (!File.Exists(ResultPath)) return null;
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(ResultPath));
            JsonElement root = document.RootElement;
            UndervoltSearchResult? result = root.Deserialize<UndervoltSearchResult>();
            if (result is null || !UndervoltCheckpoint.SupportsResult(result.Profile, result.SearchVersion)) return null;
            // A journal for the same session means the run never committed its cleanup:
            // do not present that saved result as confirmation while the session is unfinished.
            return result.SessionId == Pending?.SessionId ? null : result;
        }
    }
    internal static void EnsureCanResume(UndervoltCheckpoint checkpoint)
    {
        if (!checkpoint.IsValid) throw new InvalidDataException("Invalid checkpoint.");
        if (checkpoint.Stage is not (UndervoltStage.Paused or UndervoltStage.Failed) &&
            (BootTime - checkpoint.BootTime).Duration() < TimeSpan.FromSeconds(10))
            throw new IOException("Restart Windows fully before resuming interrupted voltage testing.");
    }
    internal static void Discard()
    {
        if (Pending is { } checkpoint) EnsureCanResume(checkpoint);
        File.Delete(JournalPath);
    }
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);


    private sealed record Snapshot(Package Package, uint[] Payloads, RatioLimits Ratios);
    // Core and Cache writes may disturb SA. Apply and restore SA last.
    private static readonly uint[] Domains = new uint[UndervoltPackage.DomainCount] { 0, 2, 3 };
    private sealed class UnstableException(string message) : Exception(message);

    private static ulong Idle(ThrottleStopDriver driver)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            ulong value = driver.ReadVoltageMsr(0x150);
            if ((value & Busy) == 0) return value;
            Thread.SpinWait(32);
        } while (timer.ElapsedMilliseconds < 100);
        // Localized message for the UI, raw timing detail preserved in error.txt.
        throw new IOException(OperationError.VoltageMailboxUnavailable, new TimeoutException("OC Mailbox busy timeout."));
    }
    private static uint Command(ThrottleStopDriver driver, uint domain, uint op, uint payload = 0)
    {
        lock (MailboxLock)
        {
            _ = Idle(driver);
            driver.WriteVoltageMailbox(Busy | ((ulong)domain << 40) | ((ulong)op << 32) | payload);
            ulong result = Idle(driver);
            if (((result >> 32) & 255) != 0)
                throw new IOException(ThrottleStopDriver.HypervisorPresent()
                        ? OperationError.VoltageMailboxHypervisor
                        : OperationError.VoltageMailboxRejected,
                    new InvalidDataException($"OC Mailbox error 0x{(result >> 32) & 255:X2} (domain {domain}, op 0x{op:X2})."));
            return (uint)result;
        }
    }
    private static uint Read(ThrottleStopDriver driver, uint domain) => Command(driver, domain, 0x10);
    private static void Set(ThrottleStopDriver driver, uint domain, uint payload)
    {
        if ((payload & OverrideMode) != 0) throw new NotSupportedException(OperationError.VoltageNonAdaptive);
        // Read -> write -> readback must be one atomic mailbox transaction: MailboxLock is
        // reentrant, so the nested Command() calls keep the Busy handshake uncontended.
        lock (MailboxLock)
        {
            if (Read(driver, domain) == payload) return;
            _ = Command(driver, domain, 0x11, payload);
            if (Read(driver, domain) != payload)
                throw new IOException(OperationError.VoltageReadbackMismatch,
                    new InvalidDataException("Voltage readback mismatch."));
        }
    }
    private static Snapshot Capture(ThrottleStopDriver driver, Package package) => OnPackage(package, () =>
    {
        uint[] payloads = new uint[Domains.Length];
        for (int d = 0; d < payloads.Length; d++)
        {
            uint payload = Read(driver, Domains[d]);
            if ((payload & OverrideMode) != 0) throw new NotSupportedException(OperationError.VoltageNonAdaptive);
            payloads[d] = payload;
        }
        return new Snapshot(package, payloads, ReadRatios(driver));
    });

    /// <summary>
    /// Read-only preflight on every package before the first voltage transaction: the mailbox
    /// must go idle and every domain must answer twice with stable offset and mode bits. A
    /// rejected domain stops tuning before the first voltage write. OC Lock is deliberately
    /// not a blocker: TurboBoost Unlock sets it after programming ratios, while the OC Mailbox
    /// remains available; the actual write path still fails closed on rejected reads/writes.
    /// </summary>
    private static void ProbeMailbox(ThrottleStopDriver driver, Package[] packages)
    {
        foreach (Package package in packages)
        {
            OnPackage(package, () =>
            {
                _ = Idle(driver);
                foreach (uint domain in Domains)
                    _ = ReadStableAdaptiveOffset(driver, domain);
                return true;
            });
        }
    }

    private static double ReadStableAdaptiveOffset(ThrottleStopDriver driver, uint domain)
    {
        const uint stableMask = UndervoltProfile.OffsetMask | OverrideMode;
        uint first, second;
        lock (MailboxLock)
        {
            first = Read(driver, domain);
            second = Read(driver, domain);
        }
        // Other payload bits can contain live values.
        if ((first & stableMask) != (second & stableMask))
            throw new IOException(OperationError.VoltageMailboxUnavailable,
                new InvalidDataException($"OC Mailbox offset payload is not stable (domain {domain})."));
        if ((first & OverrideMode) != 0) throw new NotSupportedException(OperationError.VoltageNonAdaptive);
        return UndervoltProfile.DecodeOffset(first);
    }
    private static bool RatiosChanged(ThrottleStopDriver driver, Snapshot[] snapshots) => snapshots.Any(s =>
        OnPackage(s.Package, () => ReadRatios(driver) != s.Ratios));
    private static void Apply(ThrottleStopDriver driver, Snapshot[] snapshots, UndervoltProfile p)
    {
        if (!p.IsValid || p.Count != snapshots.Length) throw new ArgumentOutOfRangeException(nameof(p));
        for (int i = 0; i < snapshots.Length; i++)
        {
            Snapshot s = snapshots[i]; var entry = p.Entry(i);
            if (entry.Id != s.Package.Id) throw new IOException("Voltage profile package mismatch.");
            OnPackage(s.Package, () =>
            {
                for (int d = 0; d < s.Payloads.Length; d++)
                    Set(driver, Domains[d], (s.Payloads[d] & ~UndervoltProfile.OffsetMask) | UndervoltProfile.EncodeOffset(entry.Offset(d)));
                return true;
            });
        }
    }
    private static void Verify(ThrottleStopDriver driver, Snapshot[] snapshots, UndervoltProfile p)
    {
        for (int i = 0; i < snapshots.Length; i++)
        {
            Snapshot s = snapshots[i]; var entry = p.Entry(i);
            OnPackage(s.Package, () =>
            {
                for (int d = 0; d < s.Payloads.Length; d++)
                    if ((Read(driver, Domains[d]) & (UndervoltProfile.OffsetMask | OverrideMode)) != UndervoltProfile.EncodeOffset(entry.Offset(d)))
                        throw new IOException("Voltage offset changed during testing; restart and retry.");
                return true;
            });
        }
    }
    private static void Restore(ThrottleStopDriver driver, Snapshot[] snapshots)
    {
        var failures = new List<Exception>();
        foreach (Snapshot s in snapshots.Reverse())
            for (int d = 0; d < s.Payloads.Length; d++)
                try { OnPackage(s.Package, () => { Set(driver, Domains[d], s.Payloads[d]); return true; }); }
                catch (Exception e) { failures.Add(e); }
        if (failures.Count != 0)
            throw new IOException(OperationError.VoltageRollbackFailed, new AggregateException(failures));
    }
    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);
    private static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value);
            stream.Flush(true);
        }
        if (!MoveFileEx(temp, path, 1u | 8u)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    private const int EvtQueryChannelPath = 0x1;
    private const int EvtQueryReverseDirection = 0x200;
    private const int EvtRenderEventXml = 1;
    private const int ErrorNoMoreItems = 259;

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr EvtQuery(IntPtr session, string path, string query, int flags);
    [DllImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtNext(IntPtr resultSet, uint eventArraySize, IntPtr[] eventArray, uint timeout, uint flags, out uint returned);
    [DllImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtRender(IntPtr context, IntPtr fragment, int flags, uint bufferSize, IntPtr buffer, out uint bufferUsed, out uint propertyCount);
    [DllImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtClose(IntPtr handle);

    private static IOException WheaError(int error) => new(OperationError.WheaUnavailable,
        error == 0 ? new InvalidOperationException("WHEA event query failed.") : new Win32Exception(error));

    private static void CheckWhea(DateTimeOffset since)
    {
        // Query the newest WHEA record in-process through the event log service. The former
        // wevtutil child process hung in the tuning context (elevated GUI without a console)
        // even though the same query is fast from a shell, so that path is removed entirely.
        IntPtr query = EvtQuery(IntPtr.Zero, "System",
            "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger']]]",
            EvtQueryChannelPath | EvtQueryReverseDirection);
        if (query == IntPtr.Zero) throw WheaError(Marshal.GetLastWin32Error());
        try
        {
            IntPtr[] events = new IntPtr[1];
            if (!EvtNext(query, 1, events, 1000, 0, out _))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorNoMoreItems) return; // no WHEA record in the log at all
                throw WheaError(error);
            }
            try
            {
                // Two-call pattern: the first call reports the required size in bytes.
                _ = EvtRender(IntPtr.Zero, events[0], EvtRenderEventXml, 0, IntPtr.Zero, out uint used, out _);
                if (used == 0 || used > 1024 * 1024) throw WheaError(Marshal.GetLastWin32Error());
                IntPtr buffer = Marshal.AllocHGlobal(checked((int)used));
                try
                {
                    if (!EvtRender(IntPtr.Zero, events[0], EvtRenderEventXml, used, buffer, out used, out _))
                        throw WheaError(Marshal.GetLastWin32Error());
                    string xml = (Marshal.PtrToStringUni(buffer, checked((int)(used / 2))) ?? string.Empty).TrimEnd('\0');
                    var match = System.Text.RegularExpressions.Regex.Match(xml, @"SystemTime=['""]([^'""]+)['""]",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var level = System.Text.RegularExpressions.Regex.Match(xml, @"<Level>(\d+)</Level>");
                    int severity = level.Success && int.TryParse(level.Groups[1].Value, out int parsed) ? parsed : 2;
                    // Level 3 (warning) records are routine corrected errors on this board (PCIe
                    // AER, corrected machine checks); only error/critical records reject a candidate.
                    if (severity <= 2 && match.Success && DateTimeOffset.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset time) && time >= since)
                        throw new UnstableException(OperationError.WheaHardwareError);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { _ = EvtClose(events[0]); }
        }
        finally { _ = EvtClose(query); }
    }
    private static void ThermalCheck(ThrottleStopDriver driver)
    {
        ulong status = driver.ReadVoltageMsr(0x19C);
        if ((status & (1UL << 31)) == 0) throw new IOException("CPU temperature telemetry unavailable.");
        if ((status & 1) != 0 || ((status >> 16) & 127) <= 10)
            throw new IOException("Thermal limit approached; screening stopped.");
    }
    private static void Load(ThrottleStopDriver driver, Cpu[] cpus, int mode, TimeSpan duration, string label, IProgress<string> progress, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var telemetry = new CpuTelemetryReader(driver);
        var workers = new List<Thread>();
        try
        {
            foreach (Cpu cpu in cpus)
            {
                var worker = new Thread(() =>
                {
                    try
                    {
                        OnCpu(cpu, () =>
                        {
                            ThrottleStopDriver.ValidateVoltageCpu();
                            // Working set exceeds LLC across the package; test exact integer data.
                            uint[] memory = new uint[mode == 3 ? 1024 * 1024 : 16 * 1024];
                            const uint salt = 0x9E3779B9;
                            var thermal = Stopwatch.StartNew();
                            ThermalCheck(driver);
                            while (!stop.IsCancellationRequested)
                            {
                                if (thermal.ElapsedMilliseconds >= 1000) { ThermalCheck(driver); thermal.Restart(); }
                                for (int i = 0; i < memory.Length; i++) memory[i] = unchecked((uint)i * salt);
                                for (int i = 0; i < memory.Length; i++)
                                    if (memory[i] != unchecked((uint)i * salt)) throw new UnstableException("Memory computation mismatch.");
                                if (mode is 2 or 3)
                                {
                                    if (!Avx2.IsSupported) throw new NotSupportedException("AVX2 required.");
                                    Vector256<int> a = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 8);
                                    Vector256<int> increment = Vector256.Create(17);
                                    for (int i = 0; i < 200000; i++) a = Avx2.Add(a, increment);
                                    for (int i = 0; i < 8; i++) if (a.GetElement(i) != i + 1 + 3400000)
                                        throw new UnstableException("AVX2 computation mismatch.");
                                    if (!Fma.IsSupported) throw new NotSupportedException("FMA required.");
                                    Vector256<double> b = Vector256.Create(1.0, 2.0, 3.0, 4.0);
                                    var multiplier = Vector256.Create(2.0); var addition = Vector256.Create(1.0);
                                    for (int i = 0; i < 40; i++) b = Fma.MultiplyAdd(b, multiplier, addition);
                                    for (int i = 0; i < 4; i++) if (b.GetElement(i) != (i+2)*1099511627776.0 - 1)
                                        throw new UnstableException("FMA computation mismatch.");
                                }
                                else
                                {
                                    if (!Sse2.IsSupported) throw new NotSupportedException("SSE2 required.");
                                    Vector128<int> a = Vector128.Create(1, 2, 3, 4);
                                    for (int i = 0; i < 200000; i++) a = Sse2.Add(a, Vector128.Create(17));
                                    for (int i = 0; i < 4; i++) if (a.GetElement(i) != i + 1 + 3400000)
                                        throw new UnstableException("SSE2 computation mismatch.");
                                }
                                if (mode == 4 && stop.Token.WaitHandle.WaitOne(25)) break;
                            }
                            return true;
                        });
                    }
                    catch (Exception e) { failures.Enqueue(e); stop.Cancel(); }
                }) { IsBackground = true };
                worker.Start(); workers.Add(worker);
            }
            var timer = Stopwatch.StartNew();
            var wheaTimer = Stopwatch.StartNew();
            DateTimeOffset since = DateTimeOffset.UtcNow;
            while (!stop.IsCancellationRequested && timer.Elapsed < duration)
            {
                string sample = Telemetry(telemetry);
                progress.Report($"{label} · {timer.Elapsed.ToString(@"mm\:ss", CultureInfo.InvariantCulture)} / {duration.ToString(@"mm\:ss", CultureInfo.InvariantCulture)}" +
                    (sample.Length == 0 ? string.Empty : " · " + sample));
                _ = stop.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(Math.Min(5000, Math.Max(1, (duration - timer.Elapsed).TotalMilliseconds))));
                if (wheaTimer.Elapsed.TotalSeconds >= 30 && !stop.IsCancellationRequested) { CheckWhea(since); wheaTimer.Restart(); }
            }
        }
        finally { stop.Cancel(); foreach (Thread worker in workers) worker.Join(); }
        if (failures.TryDequeue(out Exception? failure)) throw failure;
        token.ThrowIfCancellationRequested();
    }
    private static string Telemetry(CpuTelemetryReader reader)
    {
        try
        {
            return string.Join(" · ", reader.Read().Select(item => string.Format(CultureInfo.InvariantCulture,
                "CPU{0}: {1} °C, {2} W (PL1 {3} W, PL2 {4} W)", item.PackageId,
                item.TemperatureC?.ToString(CultureInfo.InvariantCulture) ?? "—",
                item.PowerWatts?.ToString("0", CultureInfo.InvariantCulture) ?? "—",
                item.Pl1Watts?.ToString("0", CultureInfo.InvariantCulture) ?? "—",
                item.Pl2Watts?.ToString("0", CultureInfo.InvariantCulture) ?? "—")));
        }
        catch (Exception error)
        {
            AppLog.Error(error);
            return string.Empty;
        }
    }

    private static void Screen(ThrottleStopDriver driver, Snapshot[] snapshots, UndervoltProfile p,
        bool final, string label, IProgress<string> progress, CancellationToken token)
    {
        Cpu[] cpus = snapshots.SelectMany(s => s.Package.Processors).ToArray();
        var telemetry = new CpuTelemetryReader(driver);
        DateTimeOffset since = DateTimeOffset.UtcNow;
        string[] names = ["Idle", "SSE2", "AVX2/FMA", "Cache/RAM", "Variable SSE2"];
        // Below -50 mV every intermediate candidate gets a longer screen; SA always does.
        const int DeepMv = 50, DeepScreenSeconds = 90, ScreenSeconds = 30;
        int deepest = Enumerable.Range(0, p.Count).Min(i =>
            Math.Min(p.Entry(i).CoreMv, Math.Min(p.Entry(i).CacheMv, p.Entry(i).SaMv)));
        bool saActive = Enumerable.Range(0, p.Count).Any(i => p.Entry(i).SaMv != 0);
        for (int mode = 0; mode < names.Length; mode++)
        {
            TimeSpan duration = TimeSpan.FromSeconds(final ? mode == 0 ? 1800 : 900
                : saActive || deepest <= -DeepMv ? DeepScreenSeconds : ScreenSeconds);
            string phase = $"{label} · {names[mode]} ({mode+1}/5)";
            if (mode == 0)
            {
                var timer = Stopwatch.StartNew();
                while (timer.Elapsed < duration)
                {
                    string sample = Telemetry(telemetry);
                    progress.Report($"{phase} · {timer.Elapsed.ToString(@"mm\:ss", CultureInfo.InvariantCulture)} / {duration.ToString(@"mm\:ss", CultureInfo.InvariantCulture)}" +
                        (sample.Length == 0 ? string.Empty : " · " + sample));
                    if (token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(Math.Min(5000, Math.Max(1, (duration - timer.Elapsed).TotalMilliseconds)))))
                        token.ThrowIfCancellationRequested();
                }
            }
            else Load(driver, cpus, mode, duration, phase, progress, token);
            CheckWhea(since);
            Verify(driver, snapshots, p);
        }
    }
    private static UndervoltProfile Zero(Package[] packages) => UndervoltProfile.Create(packages.Select(p => new UndervoltPackage(p.Id, 0, 0)));
    private static string HardwareKey(string key, Package[] packages) => key + "|" +
        string.Join(";", packages.Select(p => $"{p.Id}:{p.Processors.Length}"));
    internal static string CurrentHardwareKey(string key) => HardwareKey(key, Topology());
    internal sealed record CpuReading(uint PackageId, RatioLimits? Ratios, double? CoreMv, double? CacheMv,
        double? ActiveRatio, double? SaMv = null)
    {
        // A changing clock is expected, even when all settings survive S3.
        internal bool SameSettings(CpuReading other) =>
            PackageId == other.PackageId && Ratios == other.Ratios &&
            CoreMv == other.CoreMv && CacheMv == other.CacheMv && SaMv == other.SaMv;
    }

    private readonly record struct ClockSample(ulong Reference, ulong Actual)
    {
        internal static ClockSample Read(ThrottleStopDriver driver) =>
            new(driver.ReadVoltageMsr(0xE7), driver.ReadVoltageMsr(0xE8));

        internal double? ActiveRatio(ThrottleStopDriver driver)
        {
            ClockSample end = Read(driver);
            if (end.Reference <= Reference || end.Actual <= Actual) return null;
            ulong nominal = (driver.ReadVoltageMsr(0xCE) >> 8) & 0xFF;
            double ratio = nominal * (double)(end.Actual - Actual) / (end.Reference - Reference);
            return ratio is > 0 and <= byte.MaxValue ? ratio : null;
        }
    }

    // Sample ratio registers and query both voltage domains while pinned to the same package.
    internal static CpuReading[] ReadCurrent(CancellationToken token)
    {
        using ThrottleStopDriver driver = ThrottleStopDriver.OpenForVoltage(token);
        Package[] packages = Topology();
        var readings = new List<CpuReading>(packages.Length);
        foreach (Package package in packages)
        {
            token.ThrowIfCancellationRequested();
            readings.Add(OnPackage(package, () =>
            {
                // Sample APERF/MPERF around the existing reads on one pinned logical processor.
                ClockSample? clock = (X86Base.CpuId(6, 0).Ecx & 1) != 0 && !ThrottleStopDriver.HypervisorPresent()
                    ? TryRead(() => ClockSample.Read(driver)) : null;
                RatioLimits? ratios = TryRead(() => ReadRatios(driver));
                token.ThrowIfCancellationRequested();
                double? coreMv = TryRead(() => ReadStableAdaptiveOffset(driver, Domains[0]));
                token.ThrowIfCancellationRequested();
                double? cacheMv = TryRead(() => ReadStableAdaptiveOffset(driver, Domains[1]));
                token.ThrowIfCancellationRequested();
                double? saMv = TryRead(() => ReadStableAdaptiveOffset(driver, Domains[2]));
                double? ratio = clock is { } start ? TryRead(() => start.ActiveRatio(driver) ?? 0) : null;
                return new CpuReading(package.Id, ratios, coreMv, cacheMv, ratio > 0 ? ratio : null, saMv);
            }));
        }
        token.ThrowIfCancellationRequested();
        return readings.ToArray();
    }

    private static T? TryRead<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidDataException or NotSupportedException)
        {
            AppLog.Error(error);
            return null;
        }
    }

    internal static void ValidateCurrent(UndervoltProfile profile, IProgress<string> progress, CancellationToken token)
    {
        if (!profile.IsValid || !profile.Enabled) throw new ArgumentOutOfRangeException(nameof(profile));
        if (Pending is not null) throw new IOException("Resolve the unfinished tuning session first.");
        using ThrottleStopDriver driver = ThrottleStopDriver.OpenForVoltage(token);
        Package[] packages = Topology();
        ProbeMailbox(driver, packages);
        if (!UndervoltCheckpoint.SamePackages(profile, Zero(packages))) throw new IOException("Profile package IDs do not match this PC.");
        Snapshot[] snapshots = packages.Select(p => Capture(driver, p)).ToArray();
        if (SetThreadExecutionState(0x80000001u) == 0) throw new IOException("Cannot prevent automatic sleep during validation.");
        try
        {
            Verify(driver, snapshots, profile);
            Screen(driver, snapshots, profile, true, "Installed profile validation", progress, token);
            if (RatiosChanged(driver, snapshots)) throw new IOException("Turbo ratios changed during validation.");
        }
        finally { _ = SetThreadExecutionState(0x80000000u); }
    }
    /// <summary>Manual offsets for every package, built from the live topology.</summary>
    internal static UndervoltProfile ManualProfile(int coreMv, int cacheMv, int saMv = 0)
    {
        if (saMv is < UndervoltPackage.MinimumSaMv or > 0) throw new ArgumentOutOfRangeException(nameof(saMv));
        return UndervoltProfile.Create(Topology().Select(p => new UndervoltPackage(p.Id, coreMv, cacheMv, saMv)));
    }

    /// <summary>
    /// One fixed manual vector through the same capture, verify, screening and rollback path as
    /// the automatic search. Offsets are temporary: original payloads are restored in finally.
    /// </summary>
    internal static void Manual(int coreMv, int cacheMv, IProgress<string> progress, CancellationToken token,
        int saMv = 0)
    {
        if (saMv is < UndervoltPackage.MinimumSaMv or > 0) throw new ArgumentOutOfRangeException(nameof(saMv));
        if (!new UndervoltPackage(0, coreMv, cacheMv, saMv).IsValid) throw new ArgumentOutOfRangeException(nameof(coreMv));
        if (Pending is not null) throw new IOException("Resolve the unfinished tuning session first.");
        using ThrottleStopDriver driver = ThrottleStopDriver.OpenForVoltage(token);
        Package[] packages = Topology();
        ProbeMailbox(driver, packages);
        UndervoltProfile target = UndervoltProfile.Create(
            packages.Select(p => new UndervoltPackage(p.Id, coreMv, cacheMv, saMv)));
        Snapshot[] snapshots = packages.Select(p => Capture(driver, p)).ToArray();
        if (SetThreadExecutionState(0x80000001u) == 0) throw new IOException("Cannot prevent automatic sleep during tuning.");
        try
        {
            Apply(driver, snapshots, target);
            Screen(driver, snapshots, target, false, "Manual undervolt", progress, token);
            if (RatiosChanged(driver, snapshots)) throw new IOException("Turbo ratios changed during manual undervolt.");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            AppLog.Error(error);
            throw;
        }
        finally
        {
            try
            {
                try { progress.Report("Restoring original voltage offsets"); }
                finally { Restore(driver, snapshots); }
            }
            finally { _ = SetThreadExecutionState(0x80000000u); }
        }
    }

    internal static UndervoltSearchResult Run(bool resume, string key, IProgress<string> progress,
        CancellationToken token, string[] domainLabels)
    {
        if (domainLabels.Length != Domains.Length) throw new ArgumentException(nameof(domainLabels));
        UndervoltCheckpoint? previous = Pending;
        if (previous is not null && !resume) throw new IOException("An unfinished voltage session exists.");
        if (previous is not null) EnsureCanResume(previous);
        // The session id is preserved on resume so the journal and the saved result stay linked.
        string sessionId = string.IsNullOrEmpty(previous?.SessionId) ? Guid.NewGuid().ToString("N") : previous.SessionId;
        using ThrottleStopDriver driver = ThrottleStopDriver.OpenForVoltage(token);
        Package[] packages = Topology();
        ProbeMailbox(driver, packages);
        string hardware = HardwareKey(key, packages);
        UndervoltProfile zero = Zero(packages);
        if (previous is not null && previous.HardwareKey != hardware) throw new IOException("CPU topology changed since checkpoint.");
        Snapshot[] snapshots = packages.Select(p => Capture(driver, p)).ToArray();
        (UndervoltProfile passed, int coordinate) = previous?.Resume(zero) ?? (zero, 0);
        int count = packages.Length * Domains.Length;
        UndervoltStage stage = UndervoltStage.Baseline;
        UndervoltProfile candidate = passed;
        bool success = false, cancelled = false, ratiosChanged = false;
        DateTimeOffset boot = BootTime;
        void Journal(UndervoltStage next, UndervoltProfile trial)
        {
            stage = next; candidate = trial;
            Save(JournalPath, new UndervoltCheckpoint(next, coordinate, trial, passed, hardware, boot, DateTimeOffset.UtcNow, sessionId));
        }
        if (SetThreadExecutionState(0x80000001u) == 0) throw new IOException("Cannot prevent automatic sleep during tuning.");
        try
        {
            // A recovered/guarded vector must pass a fresh screening before continuing.
            Journal(UndervoltStage.Baseline, passed); Apply(driver, snapshots, passed);
            Screen(driver, snapshots, passed, false, "Baseline / recovery", progress, token);
            // A ratio change is recorded, not fatal: the final combined screening re-tests the
            // accepted vector under the current configuration, and aborting would discard the
            // whole search. ValidateCurrent fails hard instead because that check is short.
            ratiosChanged |= RatiosChanged(driver, snapshots);
            for (; coordinate < count; coordinate++)
            {
                int index = coordinate % packages.Length, domain = coordinate / packages.Length;
                string domainName = domainLabels[domain];
                string label = $"{coordinate+1}/{count} · CPU ID {packages[index].Id} · {domainName}";
                Journal(UndervoltStage.Ready, passed);
                int floor = UndervoltCheckpoint.Limit(domain);
                for (int mv = UndervoltCheckpoint.NextOffset(passed.Entry(index).Offset(domain)); mv >= floor; mv -= UndervoltCheckpoint.StepMv)
                {
                    token.ThrowIfCancellationRequested();
                    var trial = passed.WithOffset(index, domain, mv);
                    Journal(UndervoltStage.Trial, trial);
                    Apply(driver, snapshots, trial);
                    ratiosChanged |= RatiosChanged(driver, snapshots);
                    try { Screen(driver, snapshots, trial, false, $"{label} {mv} mV", progress, token); passed = trial; }
                    catch (UnstableException) { break; }
                    Journal(UndervoltStage.Ready, passed);
                }
                // Also add margin at the search bound; re-screen the changed vector.
                var guarded = UndervoltCheckpoint.Guard(passed, coordinate);
                Journal(UndervoltStage.Guard, guarded); Apply(driver, snapshots, guarded);
                Screen(driver, snapshots, guarded, false, label + " · guard", progress, token);
                passed = guarded;
            }
            // Match the least aggressive guarded offset across packages before final screening.
            for (int domain = 0; domain < Domains.Length; domain++)
            {
                int level = Enumerable.Range(0, passed.Count).Max(i => passed.Entry(i).Offset(domain));
                for (int i = 0; i < passed.Count; i++) passed = passed.WithOffset(i, domain, level);
            }
            Journal(UndervoltStage.Final, passed); Apply(driver, snapshots, passed);
            Screen(driver, snapshots, passed, true, "Final combined test", progress, token);
            ratiosChanged |= RatiosChanged(driver, snapshots);
            success = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { cancelled = true; throw; }
        catch (Exception error)
        {
            AppLog.Error(error);
            throw;
        }
        finally
        {
            try
            {
                // Do not treat an unfinished guard/final test as a successful result on resume.
                bool canPause = cancelled && stage is (UndervoltStage.Ready or UndervoltStage.Trial);
                // Restore even when a progress callback or a journal write fails.
                try
                {
                    progress.Report("Restoring original voltage offsets");
                    Journal(UndervoltStage.Restoring, candidate);
                }
                catch (Exception error)
                {
                    AppLog.Error(error);
                    throw;
                }
                finally { Restore(driver, snapshots); }
                ratiosChanged |= RatiosChanged(driver, snapshots);
                if (success)
                {
                    // Persist the result first; the journal is removed only once it is durable.
                    Save(ResultPath, new UndervoltSearchResult(passed, hardware, ratiosChanged, DateTimeOffset.UtcNow,
                        sessionId, UndervoltCheckpoint.CurrentSearchVersion));
                    File.Delete(JournalPath);
                }
                else Journal(canPause ? UndervoltStage.Paused : UndervoltStage.Failed, passed);
            }
            finally { _ = SetThreadExecutionState(0x80000000u); }
        }
        return Result ?? throw new IOException("Voltage profile was not saved.");
    }
}
