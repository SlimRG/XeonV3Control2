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

if (args is ["--ratio-cores"])
{
    return ReadRatioCores();
}

if (args is ["--current"])
{
    return ReadCurrentConfig();
}

if (args is ["--ratio-now"])
{
    return ReadRatioNow();
}

if (args is ["--fivr"])
{
    return ReadFivr();
}

if (args is ["--s3diag"])
{
    return ReadS3Diag();
}

if (args is ["--ring"])
{
    return ReadRing();
}

if (args is ["--power-ctl"])
{
    return ReadPowerCtl();
}

if (args is ["--epb"])
{
    return ReadEpb();
}

if (args is ["--compare-power", var beforePath, var afterPath])
{
    return ComparePower(beforePath, afterPath);
}

if (args is ["--power"])
{
    return ReadPower();
}

if (args is ["--fivr-faults"])
{
    return ReadFivrFaults();
}

if (args is ["--fivr-faults-enable"])
{
    return EnableFivrFaults();
}

if (args is ["--vccin"])
{
    return ReadVccin();
}

if (args is ["--me-clean-check"])
{
    return CheckMeClean();
}

if (args is ["--me-clean-write", var backupPath])
{
    return WriteMeClean(backupPath);
}

if (args is ["--engine-write", var enginePath, var engineBackup])
{
    return WriteEngineRegion(enginePath, engineBackup);
}

if (args is ["--engine-write-raw", var rawPath, var rawBackup])
{
    return WriteEngineRegionRaw(rawPath, rawBackup);
}

if (args is ["--bios-install-unlock", var biosOutput, var biosBackup])
{
    return InstallUnlockDriver(biosOutput, biosBackup);
}

if (args is ["--bios-write", var biosImage, var biosWriteBackup])
{
    return WriteBiosRegion(biosImage, biosWriteBackup);
}

if (args is ["--nvram-diff", var beforeDump, var afterDump])
{
    return DiffNvram(beforeDump, afterDump);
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

static int ReadRatioCores()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        var packages = XeonPackageAffinity.Topology();
        var readings = new List<object>();
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (var package in packages)
            {
                foreach (var processor in package.Processors)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    var values = XeonPackageAffinity.OnCpu(processor, () => new
                    {
                        Msr1Ad = driver.ReadVoltageMsr(0x1AD),
                        Msr1Ae = driver.ReadVoltageMsr(0x1AE),
                        Msr1Af = driver.ReadVoltageMsr(0x1AF)
                    });
                    readings.Add(new
                    {
                        PackageId = package.Id,
                        Processor = processor.Index,
                        Group = processor.Group,
                        Msr1Ad = $"0x{values.Msr1Ad:X16}",
                        Msr1Ae = $"0x{values.Msr1Ae:X16}",
                        Msr1Af = $"0x{values.Msr1Af:X16}"
                    });
                }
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

static int ReadCurrentConfig()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        ThrottleStopDriver.ValidateVoltageCpu();
        var packages = XeonPackageAffinity.Topology();
        var readings = new List<object>(packages.Length);
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (var package in packages)
            {
                timeout.Token.ThrowIfCancellationRequested();
                readings.Add(XeonPackageAffinity.OnPackage(package, () =>
                {
                    ulong value = driver.ReadVoltageMsr(0x601);
                    return new
                    {
                        PackageId = package.Id,
                        Raw = $"0x{value:X16}",
                        CurrentLimitAmps = (value & 0x1FFF) / 4.0,
                        TimeWindow = (value >> 16) & 0x3F,
                        Locked = (value & (1UL << 31)) != 0
                    };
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

static int ReadRatioNow()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        ThrottleStopDriver.ValidateVoltageCpu();
        var packages = XeonPackageAffinity.Topology();
        var readings = new List<object>(packages.Length);
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (var package in packages)
            {
                timeout.Token.ThrowIfCancellationRequested();
                readings.Add(XeonPackageAffinity.OnPackage(package, () =>
                {
                    ulong status = driver.ReadVoltageMsr(0x198);
                    ulong control = driver.ReadVoltageMsr(0x199);
                    ulong thermal = driver.ReadVoltageMsr(0x1B1);
                    ulong limit = driver.ReadVoltageMsr(0x1AD);
                    return new
                    {
                        PackageId = package.Id,
                        PerfStatusRaw = $"0x{status:X16}",
                        CurrentRatio = (int)((status >> 8) & 0xFF),
                        RequestedRatio = (int)((control >> 8) & 0xFF),
                        ThermalStatus = (int)(thermal & 0x7),
                        TemperatureBelowTjmax = (int)((thermal >> 16) & 0x7F),
                        SingleCoreLimit = (int)(limit & 0xFF)
                    };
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

static int ReadEpb()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        ThrottleStopDriver.ValidateVoltageCpu();
        XeonPackageAffinity.Package[] packages = XeonPackageAffinity.Topology();
        var readings = new List<object>();
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (XeonPackageAffinity.Package package in packages)
            {
                readings.Add(XeonPackageAffinity.OnPackage(package, () =>
                {
                    ulong control = driver.ReadVoltageMsr(0xA01);
                    ulong bias = driver.ReadVoltageMsr(0x1B0);
                    return new
                    {
                        PackageId = package.Id,
                        A01Raw = $"0x{control:X16}",
                        Workload = (int)(control & 7),
                        Epb = (int)((control >> 3) & 0xF),
                        AltEpbRaw = $"0x{bias:X16}",
                        EpbMsr = (int)(bias & 0xF)
                    };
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

static int ReadPowerCtl()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        ThrottleStopDriver.ValidateVoltageCpu();
        XeonPackageAffinity.Package[] packages = XeonPackageAffinity.Topology();
        var readings = new List<object>();
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (XeonPackageAffinity.Package package in packages)
            {
                readings.Add(XeonPackageAffinity.OnPackage(package, () =>
                {
                    ulong value = driver.ReadVoltageMsr(0x1FC);
                    return new
                    {
                        PackageId = package.Id,
                        Raw = $"0x{value:X16}",
                        C1eEnabled = (value & (1UL << 1)) != 0,
                        PerfPLimit = (value & 1) != 0,
                        EnergyEfficientTurbo = (value & (1UL << 19)) != 0,
                        PowerPerformanceSwitch = (value & (1UL << 24)) != 0,
                        PkgCStateLatencyNegotiation = (value & (1UL << 30)) != 0
                    };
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

static int ReadRing()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        ThrottleStopDriver.ValidateVoltageCpu();
        XeonPackageAffinity.Package[] packages = XeonPackageAffinity.Topology();
        var readings = new List<object>();
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (XeonPackageAffinity.Package package in packages)
            {
                readings.Add(XeonPackageAffinity.OnPackage(package, () =>
                {
                    ulong value = driver.ReadVoltageMsr(0x620);
                    return new { PackageId = package.Id, UncoreRatioLimit = $"0x{value:X16}", MaxRatio = (int)(value & 0x7F), MinRatio = (int)((value >> 8) & 0x7F) };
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

static int ComparePower(string beforePath, string afterPath)
{
    static Dictionary<uint, PowerState> Load(string path)
    {
        using var file = File.OpenRead(path);
        // A four-package --power dump fits comfortably in 16 KiB.
        if (file.Length > 16 * 1024) throw new InvalidDataException("Oversized power snapshot.");
        PowerState[]? rows = JsonSerializer.Deserialize<PowerState[]>(file, ProbePolicy.JsonOptions);
        if (rows is not { Length: >= 1 and <= 4 } || rows.Any(row => row is null))
            throw new InvalidDataException("Expected one to four packages.");
        return rows.ToDictionary(row => row.PackageId);
    }

    try
    {
        var before = Load(beforePath);
        var after = Load(afterPath);
        bool match = true;
        foreach (uint id in before.Keys.Union(after.Keys).Order())
        {
            before.TryGetValue(id, out var old);
            after.TryGetValue(id, out var current);
            if (old == current) continue;
            Console.Error.WriteLine($"CPU {id}: {old?.ToString() ?? "missing"} -> {current?.ToString() ?? "missing"}");
            match = false;
        }
        if (match) Console.WriteLine($"RAPL unchanged on {before.Count} package(s).");
        return match ? ProbePolicy.SuccessExitCode : ProbePolicy.FailureExitCode;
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
                    ulong info = driver.ReadVoltageMsr(0x614);
                    ulong energy1 = driver.ReadVoltageMsr(0x611);
                    var stamp = System.Diagnostics.Stopwatch.StartNew();
                    Thread.Sleep(1000);
                    ulong energy2 = driver.ReadVoltageMsr(0x611);
                    double seconds = stamp.Elapsed.TotalSeconds;
                    var reading = new RaplReading(units, limit, info);
                    uint delta = (uint)(energy2 - energy1);
                    return new PowerReading(package.Id,
                        Math.Round(reading.PackageLong.Watts, 1),
                        Math.Round(reading.PackageShort.Watts, 1),
                        reading.PackageLong.TauSeconds,
                        reading.PackageShort.TauSeconds,
                        reading.PackageLong.Locked,
                        reading.PackageLong.Enabled, reading.PackageShort.Enabled,
                        reading.PackageLong.Clamped, reading.PackageShort.Clamped,
                        Math.Round(delta * reading.Unit.EnergyJoules / seconds, 1),
                        units, limit, info,
                        Math.Round(reading.ThermalSpecWatts, 1));
                }));
            }
        }
        if (readings.Count > 1)
        {
            PowerReading bsp = readings[0];
            foreach (PowerReading other in readings.Skip(1))
            {
                if (other.UnitsRaw != bsp.UnitsRaw || other.PackageLimitRaw != bsp.PackageLimitRaw)
                {
                    Console.Error.WriteLine(
                        $"RAPL mismatch: package {other.PackageId} 606/610 {other.UnitsRaw:X}/{other.PackageLimitRaw:X16} " +
                        $"!= package {bsp.PackageId} {bsp.UnitsRaw:X}/{bsp.PackageLimitRaw:X16}");
                }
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

static int ReadFivrFaults()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        ThrottleStopDriver.ValidateVoltageCpu();
        XeonPackageAffinity.Package[] packages = XeonPackageAffinity.Topology();
        var readings = new List<FivrFaultReading>();
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (XeonPackageAffinity.Package package in packages)
            {
                readings.Add(XeonPackageAffinity.OnPackage(package, () =>
                {
                    ulong before = driver.ReadVoltageMsr(0x150);
                    if ((before & (1UL << 63)) != 0)
                    {
                        return new FivrFaultReading(package.Id, "Unknown", "mailbox busy before read",
                            null, null, before, before);
                    }
                    // OC mailbox 0x14: read-only counterpart of 0x15 (FIVR parameters).
                    driver.WriteVoltageMailbox((1UL << 63) | (0x14UL << 32));
                    ulong response = PollMailbox(driver);
                    var result = FivrFaultStatus.Decode(response);
                    return new FivrFaultReading(package.Id, result.Status, result.Detail,
                        result.FaultsEnabled, result.EfficiencyEnabled, before, response);
                }));
            }
        }
        if (readings.Where(reading => reading.Status is "Enabled" or "Disabled")
                .Select(reading => reading.Status).Distinct().Count() > 1)
        {
            for (int index = 0; index < readings.Count; index++)
            {
                if (readings[index].Status is "Enabled" or "Disabled")
                    readings[index] = readings[index] with { Status = "Mixed" };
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

static ulong PollMailbox(ThrottleStopDriver driver)
{
    ulong response = 0;
    for (int poll = 0; poll < 100000; poll++)
    {
        response = driver.ReadVoltageMsr(0x150);
        if ((response & (1UL << 63)) == 0) return response;
    }
    return response;
}

static IDisposable AcquireSpiGate()
{
    var gate = new Semaphore(1, 1, ApplicationIdentity.SpiReadSemaphoreName);
    if (!gate.WaitOne(TimeSpan.Zero))
    {
        gate.Dispose();
        throw new IOException(OperationError.SpiBusy);
    }
    return new SpiGateLease(gate);
}

static int WriteMeClean(string backupPath)
{
    try
    {
        using var gate = AcquireSpiGate();
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        using var driver = ThrottleStopDriver.Open(cancellationToken: timeout.Token);
        FirmwareReadSnapshot snapshot = new X99SpiReader(driver).ReadFirmware(null, timeout.Token);
        File.WriteAllBytes(Path.GetFullPath(backupPath), snapshot.Data);
        BiosImage image = BiosImageLoader.Analyze(snapshot.Data);
        FlashRegion region = image.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
        ReadOnlySpan<byte> engine = snapshot.Data.AsSpan((int)region.Offset, (int)region.Length);
        byte[] cleaned = SpsCleaner.Clean(engine, new HashSet<string> { "NM" }, timeout.Token);
        var progress = new Progress<double>(value => Console.Error.WriteLine($"progress {value:P0}"));
        FirmwareRegionFlashResult result = new X99SpiFlasher(driver)
            .FlashEngineRegion(snapshot.Data, image, cleaned, progress, timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Backup = Path.GetFullPath(backupPath),
            RegionStart = $"0x{region.Offset:X8}",
            RegionLength = region.Length,
            Result = result.ToString()
        }, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
        return ProbePolicy.FailureExitCode;
    }
}

static int WriteBiosRegion(string imagePath, string backupPath)
{
    try
    {
        using var gate = AcquireSpiGate();
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        using var driver = ThrottleStopDriver.Open(cancellationToken: timeout.Token);
        FirmwareReadSnapshot snapshot = new X99SpiReader(driver).ReadFirmware(null, timeout.Token);
        File.WriteAllBytes(Path.GetFullPath(backupPath), snapshot.Data);
        byte[] target = File.ReadAllBytes(imagePath);
        BiosImage targetImage = BiosImageLoader.Analyze(target);
        var progress = new Progress<double>(value => Console.Error.WriteLine($"progress {value:P0}"));
        FirmwareFlashResult result = new X99SpiFlasher(driver)
            .FlashBios(target, targetImage, progress, timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Backup = Path.GetFullPath(backupPath),
            Target = Path.GetFullPath(imagePath),
            Result = result.ToString()
        }, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
        return ProbePolicy.FailureExitCode;
    }
}

static int InstallUnlockDriver(string outputImage, string backupPath)
{
    try
    {
        using var gate = AcquireSpiGate();
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        using var driver = ThrottleStopDriver.Open(cancellationToken: timeout.Token);
        FirmwareReadSnapshot snapshot = new X99SpiReader(driver).ReadFirmware(null, timeout.Token);
        File.WriteAllBytes(Path.GetFullPath(backupPath), snapshot.Data);
        BiosImage source = BiosImageLoader.Analyze(snapshot.Data);
        TurboBoostSetupPlan setupPlan = TurboBoostSetupImageUpdater.Plan(snapshot.Data, source, timeout.Token);
        byte[] preparedBytes = snapshot.Data;
        BiosImage prepared = source;
        if (setupPlan.CanExecute)
        {
            preparedBytes = TurboBoostSetupImageUpdater.Apply(snapshot.Data, setupPlan, timeout.Token);
            prepared = BiosImageLoader.Analyze(preparedBytes);
        }
        else if (setupPlan.Reason != TurboCheckDriverReason.None &&
            setupPlan.Reason != TurboCheckDriverReason.AlreadyCurrent)
        {
            Console.Error.WriteLine($"Setup preparation is not possible: {setupPlan.Reason}");
            return ProbePolicy.FailureExitCode;
        }
        string input = Path.Combine(Path.GetTempPath(), $"unlock-input-{Guid.NewGuid():N}.bin");
        string output = Path.GetFullPath(outputImage);
        try
        {
            File.WriteAllBytes(input, preparedBytes);
            TurboBoostUnlockImageUpdater.InstallFileAsync(input, output, prepared.Sha256)
                .GetAwaiter().GetResult();
        }
        finally
        {
            File.Delete(input);
        }
        byte[] updated = File.ReadAllBytes(output);
        BiosImage updatedImage = BiosImageLoader.Analyze(updated);
        var progress = new Progress<double>(value => Console.Error.WriteLine($"progress {value:P0}"));
        FirmwareFlashResult result = new X99SpiFlasher(driver)
            .FlashBios(updated, updatedImage, progress, timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Backup = Path.GetFullPath(backupPath),
            Target = output,
            Result = result.ToString()
        }, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
        return ProbePolicy.FailureExitCode;
    }
}

static int WriteEngineRegionRaw(string enginePath, string backupPath)
{
    try
    {
        using var gate = AcquireSpiGate();
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        using var driver = ThrottleStopDriver.Open(cancellationToken: timeout.Token);
        FirmwareReadSnapshot snapshot = new X99SpiReader(driver).ReadFirmware(null, timeout.Token);
        File.WriteAllBytes(Path.GetFullPath(backupPath), snapshot.Data);
        BiosImage image = BiosImageLoader.Analyze(snapshot.Data);
        FlashRegion region = image.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
        byte[] target = File.ReadAllBytes(enginePath);
        if (target.Length != region.Length)
        {
            Console.Error.WriteLine($"Target length 0x{target.Length:X} does not match region 0x{region.Length:X}.");
            return ProbePolicy.FailureExitCode;
        }
        var progress = new Progress<double>(value => Console.Error.WriteLine($"progress {value:P0}"));
        FirmwareRegionFlashResult result = new X99SpiFlasher(driver)
            .FlashEngineRegionUnverified(snapshot.Data, image, target, progress, timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Backup = Path.GetFullPath(backupPath),
            RegionStart = $"0x{region.Offset:X8}",
            RegionLength = region.Length,
            Target = Path.GetFullPath(enginePath),
            Result = result.ToString()
        }, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
        return ProbePolicy.FailureExitCode;
    }
}

static int DiffNvram(string beforePath, string afterPath)
{
    try
    {
        byte[] before = File.ReadAllBytes(beforePath);
        byte[] after = File.ReadAllBytes(afterPath);
        var beforeVariables = AmiNvram.ReadVariables(before, BiosImageLoader.Analyze(before));
        var afterVariables = AmiNvram.ReadVariables(after, BiosImageLoader.Analyze(after));
        var report = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (string name in beforeVariables.Keys.Intersect(afterVariables.Keys, StringComparer.Ordinal))
        {
            byte[] first = beforeVariables[name];
            byte[] second = afterVariables[name];
            var offsets = new List<string>();
            int common = Math.Min(first.Length, second.Length);
            for (int index = 0; index < common && offsets.Count < 64; ++index)
            {
                if (first[index] != second[index])
                    offsets.Add($"0x{index:X}:0x{first[index]:X2}->0x{second[index]:X2}");
            }
            if (offsets.Count != 0 || first.Length != second.Length)
                report[name] = new { Before = first.Length, After = second.Length, Changes = offsets };
        }
        Console.WriteLine(JsonSerializer.Serialize(report, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
        return ProbePolicy.FailureExitCode;
    }
}

static int WriteEngineRegion(string enginePath, string backupPath)
{
    try
    {
        using var gate = AcquireSpiGate();
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        using var driver = ThrottleStopDriver.Open(cancellationToken: timeout.Token);
        FirmwareReadSnapshot snapshot = new X99SpiReader(driver).ReadFirmware(null, timeout.Token);
        File.WriteAllBytes(Path.GetFullPath(backupPath), snapshot.Data);
        BiosImage image = BiosImageLoader.Analyze(snapshot.Data);
        FlashRegion region = image.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
        ReadOnlySpan<byte> current = snapshot.Data.AsSpan((int)region.Offset, (int)region.Length);
        IntelEngineWritePlan plan = IntelEngineWritePlanner.Plan(current,
            File.ReadAllBytes(enginePath), timeout.Token);
        if (!plan.CanWrite)
        {
            Console.Error.WriteLine(string.Join(Environment.NewLine, plan.Issues));
            return ProbePolicy.FailureExitCode;
        }
        var progress = new Progress<double>(value => Console.Error.WriteLine($"progress {value:P0}"));
        FirmwareRegionFlashResult result = new X99SpiFlasher(driver)
            .FlashEngineRegion(snapshot.Data, image, plan.Target, progress, timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Backup = Path.GetFullPath(backupPath),
            RegionStart = $"0x{region.Offset:X8}",
            RegionLength = region.Length,
            Target = Path.GetFullPath(enginePath),
            Result = result.ToString()
        }, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
        return ProbePolicy.FailureExitCode;
    }
}

static int CheckMeClean()
{
    try
    {
        using var gate = AcquireSpiGate();
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        using var driver = ThrottleStopDriver.Open(cancellationToken: timeout.Token);
        FirmwareReadSnapshot snapshot = new X99SpiReader(driver).ReadFirmware(null, timeout.Token);
        BiosImage image = BiosImageLoader.Analyze(snapshot.Data);
        FlashRegion region = image.Regions.First(item => item.Kind == FlashRegionKind.ME && item.WithinImage);
        ReadOnlySpan<byte> engine = snapshot.Data.AsSpan((int)region.Offset, (int)region.Length);
        IntelEngineWritePlan plan = IntelEngineWritePlanner.PlanCleaned(engine, timeout.Token);
        IntelEngineVerification current = IntelEngineRegionVerifier.Verify(engine, timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            RegionStart = $"0x{region.Offset:X8}",
            RegionLength = region.Length,
            CurrentValid = current.Valid,
            CurrentFamily = current.Report.Family.ToString(),
            CurrentVersion = current.Report.Version,
            CurrentIssues = current.Issues,
            CanWrite = plan.CanWrite,
            PlanIssues = plan.Issues,
            TargetLength = plan.Target.Length
        }, ProbePolicy.JsonOptions));
        return plan.CanWrite ? ProbePolicy.SuccessExitCode : ProbePolicy.FailureExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
        return ProbePolicy.FailureExitCode;
    }
}

static int ReadVccin()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        ThrottleStopDriver.ValidateVoltageCpu();
        XeonPackageAffinity.Package[] packages = XeonPackageAffinity.Topology();
        var readings = new List<object>();
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (XeonPackageAffinity.Package package in packages)
            {
                readings.Add(XeonPackageAffinity.OnPackage(package, () =>
                {
                    ulong before = driver.ReadVoltageMsr(0x150);
                    if ((before & (1UL << 63)) != 0)
                    {
                        return new { PackageId = package.Id, Status = "busy", Raw = "0x000", VccinMv = 0.0 };
                    }
                    // Command 0x12 reads the SVID VCCIN setpoint (OcInit:0xEB7).
                    driver.WriteVoltageMailbox((1UL << 63) | (0x12UL << 32));
                    ulong response = PollMailbox(driver);
                    uint status = (uint)((response >> 32) & 0xFF);
                    uint raw = (uint)(response & 0xFFF);
                    return new
                    {
                        PackageId = package.Id,
                        Status = status == 0 ? "ok" : $"0x{status:X2}",
                        Raw = $"0x{raw:X3}",
                        VccinMv = raw * 1000.0 / 1024
                    };
                }));
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(readings, ProbePolicy.JsonOptions));
        return ProbePolicy.SuccessExitCode;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
        return ProbePolicy.FailureExitCode;
    }
}

static int EnableFivrFaults()
{
    try
    {
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        ThrottleStopDriver.ValidateVoltageCpu();
        XeonPackageAffinity.Package[] packages = XeonPackageAffinity.Topology();
        var readings = new List<FivrFaultWriteReading>();
        using (var driver = ThrottleStopDriver.OpenForVoltage(timeout.Token))
        {
            foreach (XeonPackageAffinity.Package package in packages)
            {
                readings.Add(XeonPackageAffinity.OnPackage(package, () =>
                {
                    ulong before = driver.ReadVoltageMsr(0x150);
                    if ((before & (1UL << 63)) != 0)
                    {
                        return new FivrFaultWriteReading(package.Id, "Unknown", "mailbox busy before write",
                            before, null, null);
                    }
                    // Request faults enabled. Only a separate readback can confirm bit 0.
                    driver.WriteVoltageMailbox((1UL << 63) | (0x15UL << 32) | 1UL);
                    ulong writeResponse = PollMailbox(driver);
                    if (FivrFaultStatus.WriteError(writeResponse) is { } error)
                    {
                        return new FivrFaultWriteReading(package.Id, "Unknown", error,
                            before, writeResponse, null);
                    }
                    driver.WriteVoltageMailbox((1UL << 63) | (0x14UL << 32));
                    ulong readResponse = PollMailbox(driver);
                    var result = FivrFaultStatus.Decode(readResponse);
                    return new FivrFaultWriteReading(package.Id, result.Status, result.Detail,
                        before, writeResponse, readResponse);
                }));
                if (readings[^1].Status != "Enabled") break;
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(readings, ProbePolicy.JsonOptions));
        return readings.Count > 0 && readings.Count == packages.Length && readings.All(r => r.Status == "Enabled")
            ? ProbePolicy.SuccessExitCode : ProbePolicy.FailureExitCode;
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
        using var gate = AcquireSpiGate();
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
                    foreach (uint domain in new uint[] { 0, 2, 3 })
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
        S3DiagReader.S3DiagTarget target = S3DiagReader.Prepare();
        using var gate = AcquireSpiGate();
        using var timeout = new CancellationTokenSource(ProbePolicy.OperationTimeout);
        using var driver = ThrottleStopDriver.Open(cancellationToken: timeout.Token);
        S3DiagReading reading = S3DiagReader.Read(driver, target);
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

sealed record PowerState
{
    public required uint PackageId { get; init; }
    public required ulong UnitsRaw { get; init; }
    public required ulong PackageLimitRaw { get; init; }

    public override string ToString() => $"606={UnitsRaw:X}, 610={PackageLimitRaw:X16}";
}

sealed record PowerReading(
    uint PackageId, double Pl1Watts, double Pl2Watts, double Tau1Seconds, double Tau2Seconds,
    bool Locked, bool Pl1Enabled, bool Pl2Enabled, bool Pl1Clamped, bool Pl2Clamped, double PackageWatts,
    ulong UnitsRaw, ulong PackageLimitRaw, ulong PackageInfoRaw, double ThermalSpecWatts);

sealed record FivrFaultReading(
    uint PackageId, string Status, string? Detail, bool? FaultsEnabled, bool? EfficiencyEnabled,
    ulong MailboxBefore, ulong MailboxRaw);

sealed record FivrFaultWriteReading(
    uint PackageId, string Status, string? Detail, ulong MailboxBefore, ulong? WriteResponse, ulong? ReadResponse);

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

sealed class SpiGateLease(Semaphore gate) : IDisposable
{
    public void Dispose()
    {
        gate.Release();
        gate.Dispose();
    }
}
