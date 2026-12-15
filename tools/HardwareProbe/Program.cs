using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using XeonV3Control.App;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

if (args is ["--turbo-ratios"])
{
    return ReadTurboRatios();
}

if (args is ["--fivr"])
{
    return ReadFivr();
}

if (args is ["--s3diag"])
{
    return ReadS3Diag();
}

if (args is ["--power"])
{
    return ReadPower();
}

if (args is ["--fansensors"])
{
    try
    {
        Console.WriteLine(JsonSerializer.Serialize(S3DiagReader.ReadFanSensors(), ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
        return ProbePolicy.FailureExitCode;
    }
}

if (args is ["--port"])
{
    return ReadCmos();
}

if (args is ["--flash", var flashImage])
{
    return Flash(flashImage);
}

if (args.Length != ProbePolicy.RequiredArgumentCount)
{
    return ProbePolicy.InvalidArgumentsExitCode;
}

string output = Path.GetFullPath(args[0]);
Directory.CreateDirectory(output);
string logPath = Path.Combine(output, ProbeArtifacts.LogFileName);
void Log(string value) => File.AppendAllText(
    logPath,
    DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture) + " " + value + Environment.NewLine);

int code = ProbePolicy.FailureExitCode;
try
{
    Log("START Read-only hardware validation; full-SPI-first, two independent reads.");
    using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
    using var gate = new Semaphore(1, 1, ApplicationIdentity.SpiReadSemaphoreName);
    if (!gate.WaitOne(TimeSpan.Zero))
    {
        throw new IOException(OperationError.SpiBusy);
    }
    try
    {
        using (var driver = ThrottleStopDriver.Open(Log, timeout.Token))
        {
            Log($"HSFS=0x{driver.Read(X99Platform.Spi.HardwareStatusRegister, X99Platform.Spi.WordWidth):X4}; " +
                $"FRAP=0x{driver.Read(X99Platform.Spi.FlashRegionAccessPermissionsRegister, X99Platform.Spi.DwordWidth):X8}; " +
                $"FREG1=0x{driver.Read(X99Platform.Spi.BiosRegionRegister, X99Platform.Spi.DwordWidth):X8}");
            var reader = new ObservedReader(new X99SpiReader(driver), Log, output);
            VerifiedFirmwareDump result = await VerifiedDump.CreateAsync(
                reader,
                Path.Combine(output, ProbeArtifacts.VerifiedFirmwareFileName),
                cancellationToken: timeout.Token);
            File.WriteAllText(
                Path.Combine(output, ProbeArtifacts.ImageReportFileName),
                JsonSerializer.Serialize(result.Image, ProbePolicy.JsonOptions));
            Log(
                $"VERIFIED scope={result.Scope}; {result.Image.Size} bytes SHA256={result.Image.Sha256}; " +
                $"volumes={result.Image.Volumes.Count}; issues={result.Image.Issues.Count}; " +
                $"regions={ProbePolicy.FormatRegions(result.Regions)}");
        }

        Log("DRIVER_DISPOSED");
        code = ProbePolicy.SuccessExitCode;
    }
    finally
    {
        gate.Release();
    }
}
catch (Exception error)
{
    Log("FAIL " + error);
    File.WriteAllText(Path.Combine(output, ProbeArtifacts.ErrorFileName), error.ToString());
}
finally
{
    File.WriteAllText(
        Path.Combine(output, ProbeArtifacts.ExitCodeFileName),
        code.ToString(CultureInfo.InvariantCulture));
    Log("END exit=" + code.ToString(CultureInfo.InvariantCulture));
}

return code;

static int ReadTurboRatios()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        var packages = XeonPackageAffinity.Topology();
        var readings = new List<TurboRatioReading>(packages.Length);
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (var package in packages)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var ratios = XeonPackageAffinity.OnPackage(package, () => XeonPackageAffinity.ReadRatios(driver));
                readings.Add(TurboRatioReading.FromRegisters(package.Id, ratios));
            }
        }

        Console.WriteLine(JsonSerializer.Serialize(readings, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return ProbePolicy.FailureExitCode;
    }
}

static int ReadPower()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        ThrottleStopDriver.ValidateVoltageCpu();
        XeonPackageAffinity.Package[] packages = XeonPackageAffinity.Topology();
        var readings = new List<PowerReading>();
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (XeonPackageAffinity.Package package in packages)
            {
                readings.Add(XeonPackageAffinity.OnPackage(package, () =>
                {
                    ulong units = driver.ReadVoltageMsr(0x606);
                    ulong limit = driver.ReadVoltageMsr(0x610);
                    ulong energy1 = driver.ReadVoltageMsr(0x611);
                    var stamp = System.Diagnostics.Stopwatch.StartNew();
                    Thread.Sleep(1000);
                    ulong energy2 = driver.ReadVoltageMsr(0x611);
                    double seconds = stamp.Elapsed.TotalSeconds;
                    int pw = (int)(units & 0xF), eu = (int)((units >> 8) & 0x1F), tu = (int)((units >> 12) & 0xF);
                    double powerUnit = 1.0 / (1 << pw), energyUnit = 1.0 / (1 << eu), timeUnit = 1.0 / (1 << tu);
                    uint delta = (uint)(energy2 - energy1);
                    return new PowerReading(package.Id,
                        Math.Round((limit & 0x7FFF) * powerUnit, 1),
                        Math.Round(((limit >> 32) & 0x7FFF) * powerUnit, 1),
                        Math.Round(((limit >> 17) & 0x7F) * timeUnit, 3),
                        Math.Round(((limit >> 49) & 0x7F) * timeUnit, 3),
                        (limit & (1UL << 63)) != 0,
                        (limit & (1UL << 15)) != 0, (limit & (1UL << 47)) != 0,
                        (limit & (1UL << 16)) != 0, (limit & (1UL << 48)) != 0,
                        Math.Round(delta * energyUnit / seconds, 1));
                }));
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(readings, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return ProbePolicy.FailureExitCode;
    }
}

static int ReadCmos()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        using var driver = ThrottleStopDriver.Open(cancellationToken: timeout.Token);
        // Safe read-only check through the standard CMOS index/data ports.
        foreach (int width in new[] { 1, 2, 4 })
        {
            try
            {
                driver.WritePort(0x70, 1, 0x0E);
                Console.WriteLine($"write/read width {width}: 0x{driver.ReadPort(0x71, width):X}");
            }
            catch (Exception error)
            {
                Console.WriteLine($"width {width}: {error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
            }
        }
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
        return ProbePolicy.FailureExitCode;
    }
}

static int ReadFivr()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        ThrottleStopDriver.ValidateVoltageCpu();
        var packages = XeonPackageAffinity.Topology();
        var readings = new List<FivrReading>(packages.Length);
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (var package in packages)
            {
                timeout.Token.ThrowIfCancellationRequested();
                readings.Add(XeonPackageAffinity.OnPackage(package, () =>
                {
                    ulong flex = driver.ReadVoltageMsr(0x194);
                    var domains = new List<FivrDomainReading>();
                    foreach (uint domain in new uint[] { 0, 2 })
                    {
                        uint payload = MailboxRead(driver, domain);
                        domains.Add(new FivrDomainReading(domain, $"0x{payload:X8}"));
                    }
                    return new FivrReading(package.Id, $"0x{flex:X16}", (flex & (1UL << 20)) != 0, domains.ToArray());
                }));
            }
        }

        Console.WriteLine(JsonSerializer.Serialize(readings, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return ProbePolicy.FailureExitCode;
    }
}

static int ReadS3Diag()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        using var driver = ThrottleStopDriver.Open(cancellationToken: timeout.Token);
        S3DiagReading reading = S3DiagReader.Read(driver);
        Console.WriteLine(JsonSerializer.Serialize(reading, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return ProbePolicy.FailureExitCode;
    }
}

static int Flash(string path)
{
    try
    {
        byte[] target = File.ReadAllBytes(Path.GetFullPath(path));
        BiosImage image = BiosImageLoader.Analyze(target);
        BiosImageLoader.EnsureValidBiosImage(image);
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        using var gate = new Semaphore(1, 1, ApplicationIdentity.SpiReadSemaphoreName);
        if (!gate.WaitOne(TimeSpan.Zero)) throw new IOException(OperationError.SpiBusy);
        try
        {
            using var driver = ThrottleStopDriver.Open(cancellationToken: timeout.Token);
            var progress = new Progress<double>(value => Console.WriteLine($"{value * 100:F0}%"));
            FirmwareFlashResult result = new X99SpiFlasher(driver).FlashBios(target, image, progress, timeout.Token);
            Console.WriteLine($"changed={result.ChangedSectors} bytes={result.WrittenBytes} sha256={result.BiosSha256}");
            return ProbePolicy.SuccessExitCode;
        }
        finally
        {
            gate.Release();
        }
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error);
        return ProbePolicy.FailureExitCode;
    }
}

static ulong MailboxIdle(ThrottleStopDriver driver)
{
    var timer = System.Diagnostics.Stopwatch.StartNew();
    do
    {
        ulong value = driver.ReadVoltageMsr(0x150);
        if ((value & (1UL << 63)) == 0) return value;
        Thread.SpinWait(32);
    } while (timer.ElapsedMilliseconds < 100);
    throw new TimeoutException("OC Mailbox busy timeout.");
}

static uint MailboxRead(ThrottleStopDriver driver, uint domain)
{
    _ = MailboxIdle(driver);
    driver.WriteVoltageMailbox((1UL << 63) | (ulong)domain << 40 | 0x10UL << 32);
    ulong result = MailboxIdle(driver);
    if (((result >> 32) & 255) != 0)
    {
        throw new InvalidDataException($"OC Mailbox error 0x{(result >> 32) & 255:X2} (domain {domain}, op 0x10).");
    }
    return (uint)result;
}

sealed record TurboRatioReading(
    uint PackageId, string Msr1Ad, string? Msr1Ae, string Msr1Af,
    int ReportedCoreCount, bool OverrideEnabled, int[] RegisterRatiosByActiveCoreCount)
{
    internal static TurboRatioReading FromRegisters(uint packageId, XeonPackageAffinity.RatioLimits registers)
    {
        return new TurboRatioReading(
            packageId, $"0x{registers.Msr1Ad:X16}",
            registers.Msr1Ae is ulong second ? $"0x{second:X16}" : null, $"0x{registers.Msr1Af:X16}",
            registers.ReportedCoreCount, registers.OverrideEnabled,
            Enumerable.Range(1, registers.ReportedCoreCount).Select(registers.RatioForActiveCores).ToArray());
    }
}

sealed record FivrDomainReading(uint Domain, string Payload);

sealed record FivrReading(
    uint PackageId, string FlexRatio, bool OcLocked, FivrDomainReading[] Domains);

sealed record PowerReading(
    uint PackageId, double Pl1Watts, double Pl2Watts, double Tau1Seconds, double Tau2Seconds,
    bool Locked, bool Pl1Enabled, bool Pl2Enabled, bool Pl1Clamped, bool Pl2Clamped, double PackageWatts);

sealed class ObservedReader(IFirmwareReader inner, Action<string> log, string output) : IFirmwareReader
{
    private int _pass;

    public FirmwareCapabilities Capabilities => inner.Capabilities;

    public FirmwareReadSnapshot ReadFirmware(
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        int current = ++_pass;
        int lastProgressBucket = -1;
        log("READ_START " + current.ToString(CultureInfo.InvariantCulture));
        FirmwareReadSnapshot snapshot = inner.ReadFirmware(new Callback(value =>
        {
            progress?.Report(value);
            int percent = (int)(value * ProbePolicy.PercentScale);
            int bucket = percent / ProbePolicy.ProgressLogStepPercent;
            if (bucket == lastProgressBucket)
            {
                return;
            }

            lastProgressBucket = bucket;
            log($"READ_PROGRESS {current} {percent}%");
        }), cancellationToken);
        byte[] data = snapshot.Data;
        log(
            $"READ_COMPLETE {current} scope={snapshot.Scope} bytes={data.Length} " +
            $"SHA256={Convert.ToHexString(SHA256.HashData(data))}; regions={ProbePolicy.FormatRegions(snapshot.Regions)}");
        BiosImage report = BiosImageLoader.Analyze(data, cancellationToken: cancellationToken);
        log("STRUCTURE " + JsonSerializer.Serialize(report));

        string rawReadName = string.Format(
            CultureInfo.InvariantCulture,
            ProbeArtifacts.UnverifiedReadFileNameFormat,
            current);
        using var stream = new FileStream(
            Path.Combine(output, rawReadName),
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None);
        stream.Write(data);
        stream.Flush(true);
        return snapshot;
    }

    private sealed class Callback(Action<double> action) : IProgress<double>
    {
        public void Report(double value) => action(value);
    }
}

static class ProbePolicy
{
    internal const int RequiredArgumentCount = 1;
    internal const int SuccessExitCode = 0;
    internal const int FailureExitCode = 1;
    internal const int InvalidArgumentsExitCode = 2;
    internal const int PercentScale = 100;
    internal const int ProgressLogStepPercent = 10;
    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromMinutes(15);
    internal static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal static string FormatRegions(IReadOnlyList<FirmwareRegionReadStatus> regions) =>
        string.Join(
            ",",
            regions.Select(region => string.Create(
                CultureInfo.InvariantCulture,
                $"{region.Kind}@0x{region.Start:X}:{region.Length}:{(region.Readable ? "read" : "blocked")}")));
}

static class ProbeArtifacts
{
    internal const string LogFileName = "probe.log";
    internal const string VerifiedFirmwareFileName = "X99-SPI-verified.bin";
    internal const string ImageReportFileName = "image.json";
    internal const string ErrorFileName = "error.txt";
    internal const string ExitCodeFileName = "exit-code.txt";
    internal const string UnverifiedReadFileNameFormat = "read-{0}.unverified.bin";
}
