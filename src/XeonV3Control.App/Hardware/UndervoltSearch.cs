using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using XeonV3Control.Core;
using static XeonV3Control.App.Hardware.XeonPackageAffinity;

namespace XeonV3Control.App.Hardware;

internal sealed record UndervoltSearchResult(UndervoltProfile Profile, string HardwareKey, bool RatiosChanged,
    DateTimeOffset Completed, string SessionId = "", int SearchVersion = 0);

/// <summary>Reads package state and imports profiles from previous tuning sessions.</summary>
internal static class UndervoltSearch
{
    private const ulong Busy = 1UL << 63;
    private const uint OverrideMode = 1U << 20;
    private static readonly string JournalPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "XeonV3Control2", "undervolt-pending.json");
    private static readonly object MailboxLock = new();

    private static readonly string ResultPath = Path.Combine(Path.GetDirectoryName(JournalPath)!, "undervolt-result.json");
    private static UndervoltCheckpoint? Pending => File.Exists(JournalPath) ?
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
    private static readonly uint[] Domains = new uint[UndervoltPackage.DomainCount] { 0, 2, 3 };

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
    private static uint Read(ThrottleStopDriver driver, uint domain)
    {
        lock (MailboxLock)
        {
            _ = Idle(driver);
            driver.WriteVoltageMailbox(Busy | ((ulong)domain << 40) | (0x10UL << 32));
            ulong result = Idle(driver);
            if (((result >> 32) & 255) != 0)
                throw new IOException(ThrottleStopDriver.HypervisorPresent()
                        ? OperationError.VoltageMailboxHypervisor
                        : OperationError.VoltageMailboxRejected,
                    new InvalidDataException($"OC Mailbox error 0x{(result >> 32) & 255:X2} (domain {domain})."));
            return (uint)result;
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

    /// <summary>Manual offsets for every package, built from the live topology.</summary>
    internal static UndervoltProfile ManualProfile(int coreMv, int cacheMv, int saMv = 0)
    {
        if (saMv is < UndervoltPackage.MinimumSaMv or > 0) throw new ArgumentOutOfRangeException(nameof(saMv));
        return UndervoltProfile.Create(Topology().Select(p => new UndervoltPackage(p.Id, coreMv, cacheMv, saMv)));
    }
}
