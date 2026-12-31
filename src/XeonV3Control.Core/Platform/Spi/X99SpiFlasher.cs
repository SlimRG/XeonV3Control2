using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace XeonV3Control.Core;

public sealed record FirmwareFlashResult(int ChangedSectors, int WrittenBytes, string BiosSha256);
public sealed record FirmwareRegionFlashResult(
    FlashRegionKind Region,
    int ChangedSectors,
    int WrittenBytes,
    string RegionSha256,
    IntelEngineIdentity? CapturedIdentity = null,
    string? LiveEngineSha256 = null);

public sealed record LiveIntelEngineFirmwareReport(
    uint RegionStart,
    int RegionLength,
    uint RegionRegister,
    uint FlashRegionAccessPermissions,
    IntelEngineFirmwareReport Firmware,
    bool MatchesRepairDonor,
    bool IsKnownRepairSource,
    TpmBiosRepairEngineProfile? ExpectedProfile = null,
    string? ExpectedDonorName = null,
    string? ExpectedDonorVersion = null);

/// <summary>
/// Fail-closed Wellsburg hardware-sequencing writer. Normal flashing is BIOS-region only.
/// Engine operations may additionally write only the exact descriptor-defined Intel Engine region,
/// and only after board/image, FRAP, protected-range and source-state preflight. Descriptor, GbE and PDR
/// writes remain unsupported; FRAP, protected-range and chipset lock registers are never changed.
/// </summary>
public sealed class X99SpiFlasher(IX99SpiFlashAccess registers)
{
    private const int SectorBytes = 4096;
    public void CheckBiosFlash(
        ReadOnlySpan<byte> targetImageBytes,
        BiosImage targetImage,
        CancellationToken cancellationToken = default) =>
        PrepareBiosFlash(targetImageBytes, targetImage, null, cancellationToken);

    private BiosFlashPlan PrepareBiosFlash(
        ReadOnlySpan<byte> targetImageBytes,
        BiosImage targetImage,
        IReadOnlySet<uint>? allowedSectorAddresses,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targetImage);
        // Snapshot absolute SPI sector addresses before reading hardware. A maintenance caller
        // can restrict the entire operation, including changes since its backup was captured.
        HashSet<uint>? allowedSectors = allowedSectorAddresses?.ToHashSet();
        UefiDriverMutationPlanner.EnsureImageMatches(targetImageBytes, targetImage);
        EnsureControllerReady();

        (uint biosStart, int biosLength) = ReadBiosRegion();
        if ((biosStart & (SectorBytes - 1)) != 0 || biosLength <= 0 || biosLength % SectorBytes != 0)
        {
            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
        }
        var reader = new X99SpiReader(registers);
        IReadOnlyList<X99SpiReader.SpiRegionDefinition> regionMap = reader.ReadRegionMap();
        if (!regionMap.Any(region => region.Kind == FlashRegionKind.BIOS &&
                region.Start == biosStart && region.Length == biosLength))
        {
            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
        }

        byte[] targetBios = SelectTargetBios(targetImageBytes, targetImage, biosStart, biosLength);
        byte[] currentBios = new byte[biosLength];
        ReadRange(biosStart, currentBios, cancellationToken);
        ValidateTargetIdentity(currentBios, targetBios, cancellationToken);
        byte[] effectiveTargetBios = PreserveSafeLiveOnlyBootFirmwareVolume(
            currentBios, targetBios, cancellationToken);

        var changed = new List<int>();
        for (int offset = 0; offset < biosLength; offset += SectorBytes)
        {
            if (!currentBios.AsSpan(offset, SectorBytes).SequenceEqual(effectiveTargetBios.AsSpan(offset, SectorBytes)))
            {
                if (allowedSectors is not null && !allowedSectors.Contains(checked(biosStart + (uint)offset)))
                {
                    throw new IOException(OperationError.WriteProtected);
                }
                changed.Add(offset);
            }
        }
        if (changed.Count == 0)
        {
            return new(biosStart, reader, regionMap, currentBios, effectiveTargetBios, changed, null, 0);
        }

        SpiProtectionSnapshot protectionSnapshot = ReadProtectionSnapshot();
        EnsureRegionReadWritePermission(protectionSnapshot.Permissions, FlashRegionKind.BIOS);
        EnsureChangedSectorsWritable(biosStart, changed, protectionSnapshot.ProtectedRanges);
        EnsureChangedSectorsUse4KErase(biosStart, changed);
        EnsureProtectionConfigurationUnchanged(protectionSnapshot);

        byte initialBiosControl = registers.ReadBiosControl();
        if (((initialBiosControl ^ protectionSnapshot.BiosControl) & X99Platform.BiosLockEnable) != 0)
        {
            throw new IOException(OperationError.FlashProtectionStateChanged);
        }
        EnsureSmmBiosWriteProtectionDisabled(initialBiosControl, eraseStarted: false);
        return new(biosStart, reader, regionMap, currentBios, effectiveTargetBios, changed, protectionSnapshot, initialBiosControl);
    }

    private sealed record BiosFlashPlan(
        uint Start,
        X99SpiReader Reader,
        IReadOnlyList<X99SpiReader.SpiRegionDefinition> RegionMap,
        byte[] Current,
        byte[] Target,
        List<int> ChangedSectors,
        SpiProtectionSnapshot? Protection,
        byte BiosControl);

    public FirmwareFlashResult FlashBios(
        ReadOnlySpan<byte> targetImageBytes,
        BiosImage targetImage,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlySet<uint>? allowedSectorAddresses = null)
    {
        var (biosStart, reader, regionMap, currentBios, effectiveTargetBios, changed, protectionSnapshot, initialBiosControl) =
            PrepareBiosFlash(targetImageBytes, targetImage, allowedSectorAddresses, cancellationToken);
        if (protectionSnapshot is null)
        {
            progress?.Report(1);
            return new(0, 0, Convert.ToHexString(SHA256.HashData(effectiveTargetBios)));
        }

        bool biosInitiallyEnabled = (initialBiosControl & X99Platform.BiosWriteEnable) != 0;
        bool biosWeModified = false;
        Exception? operationFailure = null;
        try
        {
            EnableBiosWriteAccess(initialBiosControl, out biosWeModified);
            byte[] preflight = new byte[SectorBytes];
            byte[] verify = new byte[SectorBytes];
            int completed = 0;
            foreach (int relativeOffset in changed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureProtectionConfigurationUnchanged(protectionSnapshot);
                EnsureBiosWriteAccess(eraseStarted: completed > 0);

                uint absolute = checked(biosStart + (uint)relativeOffset);
                ReadRange(absolute, preflight, cancellationToken);
                if (!preflight.AsSpan().SequenceEqual(currentBios.AsSpan(relativeOffset, SectorBytes)))
                {
                    throw new IOException(OperationError.FlashSourceChanged);
                }

                // Re-read FRAP/PR0-PR4, BIOS_CNTL and FREG map immediately before the destructive command.
                EnsureRegionMapUnchanged(reader, regionMap);
                EnsureProtectionConfigurationUnchanged(protectionSnapshot);
                EnsureBiosWriteAccess(eraseStarted: completed > 0);

                // Once erase starts, finish and verify this 4 KiB sector before observing cancellation
                // or protection drift. Stopping between erase and program could leave the sector blank.
                Erase4K(absolute, CancellationToken.None);
                ReadOnlySpan<byte> sector = effectiveTargetBios.AsSpan(relativeOffset, SectorBytes);
                for (int chunk = 0; chunk < SectorBytes; chunk += X99Platform.Spi.TransferBytes)
                {
                    ReadOnlySpan<byte> payload = sector.Slice(chunk, X99Platform.Spi.TransferBytes);
                    if (payload.IndexOfAnyExcept(byte.MaxValue) < 0)
                    {
                        continue;
                    }

                    // A privilege/range drift that revokes write access to this exact sector
                    // stops before the next FGO; the sector may now be erased or partially written.
                    EnsureCurrentSectorWritable(FlashRegionKind.BIOS, absolute, reader);

                    // BIOSWE can be cleared by firmware/SMM independently of SPIBAR. Once revoked,
                    // fail closed instead of repeatedly re-enabling it (especially when BLE=1).
                    EnsureBiosWriteAccess(eraseStarted: true);
                    Program64(checked(absolute + (uint)chunk), payload, CancellationToken.None);
                }

                ReadRange(absolute, verify, CancellationToken.None);
                if (!verify.AsSpan().SequenceEqual(sector))
                {
                    throw new IOException(OperationError.FlashVerifyFailed);
                }
                completed++;
                progress?.Report(completed / (double)changed.Count);

                // If firmware/SMM/another privileged tool changed FRAP or a protected-range register
                // after erase had already begun, the current sector is first restored and verified,
                // then flashing stops before any next sector can be erased.
                EnsureProtectionConfigurationUnchanged(protectionSnapshot);
            }

            byte[] final = new byte[effectiveTargetBios.Length];
            ReadRange(biosStart, final, CancellationToken.None);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(final), SHA256.HashData(effectiveTargetBios)))
            {
                throw new IOException(OperationError.FlashVerifyFailed);
            }
            progress?.Report(1);
            return new(changed.Count, changed.Count * SectorBytes, Convert.ToHexString(SHA256.HashData(final)));
        }
        catch (Exception error)
        {
            operationFailure = error;
            throw;
        }
        finally
        {
            RestoreBiosWriteAccess(initialBiosControl, biosWeModified, operationFailure);
        }
    }


    public LiveIntelEngineFirmwareReport ReadLiveEngineFirmware(
        CancellationToken cancellationToken = default) =>
        ReadLiveEngineFirmware(TpmBiosRepairEngineProfiles.GetX10(), cancellationToken);

    public LiveIntelEngineFirmwareReport ReadLiveEngineFirmware(
        TpmBiosRepairEngineDonor? expectedDonor,
        CancellationToken cancellationToken = default)
    {
        EnsureControllerReady();

        uint regionRegister = registers.Read(
            X99Platform.Spi.ManagementEngineRegionRegister,
            X99Platform.Spi.DwordWidth);
        (uint engineStart, int engineLength) = X99SpiReader.DecodeFlashRegion(
            FlashRegionKind.ME, regionRegister);
        if ((engineStart & (SectorBytes - 1)) != 0 || engineLength <= 0 ||
            engineLength % X99Platform.Spi.TransferBytes != 0)
        {
            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
        }

        uint permissions = registers.Read(
            X99Platform.Spi.FlashRegionAccessPermissionsRegister,
            X99Platform.Spi.DwordWidth);
        EnsureRegionReadPermission(permissions, FlashRegionKind.ME);

        byte[] engine = new byte[engineLength];
        ReadRange(engineStart, engine, cancellationToken);
        IntelEngineFirmwareReport firmware = IntelEngineFirmwareInspector.InspectRegion(engine, engineStart);
        if (!firmware.RegionPresent || firmware.RegionLength != engineLength)
        {
            throw new InvalidDataException(OperationError.OutputVerification);
        }

        bool matchesDonor = expectedDonor is not null &&
            TpmBiosRepairPlanner.IsExactEngineDonor(engine, expectedDonor);
        bool knownSource = expectedDonor is null
            ? TpmBiosRepairPlanner.IsKnownLiveEngineSource(engine)
            : TpmBiosRepairPlanner.IsKnownLiveEngineSource(engine, expectedDonor);
        return new LiveIntelEngineFirmwareReport(
            engineStart,
            engineLength,
            regionRegister,
            permissions,
            firmware,
            matchesDonor,
            knownSource,
            expectedDonor?.Profile,
            expectedDonor?.Name,
            expectedDonor?.Version);
    }

    public FirmwareRegionFlashResult FlashEngine(
        ReadOnlySpan<byte> targetImageBytes,
        BiosImage targetImage,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        TpmBiosRepairEngineDonor donor = TpmBiosRepairEngineProfiles.GetX10();
        TpmBiosRepairPlan plan = TpmBiosRepairPlanner.Plan(targetImageBytes, targetImage, donor, cancellationToken);
        return FlashEngine(targetImageBytes, targetImage, plan, donor, progress, cancellationToken);
    }

    public FirmwareRegionFlashResult FlashEngine(
        ReadOnlySpan<byte> targetImageBytes,
        BiosImage targetImage,
        TpmBiosRepairPlan repairPlan,
        TpmBiosRepairEngineDonor donor,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetImage);
        ArgumentNullException.ThrowIfNull(repairPlan);
        ArgumentNullException.ThrowIfNull(donor);
        TpmBiosRepairEngineProfiles.EnsureMatchesPlan(donor, repairPlan);
        if (repairPlan.Disposition != TpmBiosRepairDisposition.Current ||
            !string.Equals(repairPlan.SourceImageSha256, targetImage.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
        }
        return FlashEngineCore(targetImageBytes, targetImage, default, donor, progress, cancellationToken);
    }

    /// <summary>
    /// Writes a verified ME payload prepared from the supplied live/source image.
    /// The first two arguments identify the live/source image whose Engine region must match hardware;
    /// <paramref name="engineRegion"/> is the desired payload to write.
    /// </summary>
    public FirmwareRegionFlashResult FlashEngineRegion(
        ReadOnlySpan<byte> targetImageBytes,
        BiosImage targetImage,
        ReadOnlySpan<byte> engineRegion,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        FlashEngineCore(targetImageBytes, targetImage, engineRegion, null, progress, cancellationToken);

    /// <summary>
    /// Writes an Engine region without verifying the firmware structure of the payload
    /// or of the live region. Layout, SPI protections, the live region identity and
    /// every written sector are still checked. This exists only for deliberate recovery
    /// experiments (for example an intentionally disabled Engine); never use it for an
    /// ordinary update.
    /// </summary>
    public FirmwareRegionFlashResult FlashEngineRegionUnverified(
        ReadOnlySpan<byte> targetImageBytes,
        BiosImage targetImage,
        ReadOnlySpan<byte> engineRegion,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        FlashEngineCore(targetImageBytes, targetImage, engineRegion, null, progress, cancellationToken,
            verifyEngineFirmware: false);

    private FirmwareRegionFlashResult FlashEngineCore(
        ReadOnlySpan<byte> targetImageBytes,
        BiosImage targetImage,
        ReadOnlySpan<byte> engineRegion,
        TpmBiosRepairEngineDonor? donor,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        bool verifyEngineFirmware = true)
    {
        UefiDriverMutationPlanner.EnsureImageMatches(targetImageBytes, targetImage);
        BiosImageLoader.EnsureValidBiosImage(targetImage);
        EnsureControllerReady();

        var reader = new X99SpiReader(registers);
        IReadOnlyList<X99SpiReader.SpiRegionDefinition> regionMap = reader.ReadRegionMap();
        (uint biosStart, int biosLength) = ReadFlashRegion(X99Platform.Spi.BiosRegionRegister);
        (uint engineStart, int engineLength) = ReadFlashRegion(X99Platform.Spi.ManagementEngineRegionRegister);
        if ((engineStart & (SectorBytes - 1)) != 0 || engineLength <= 0 || engineLength % SectorBytes != 0 ||
            engineStart >= biosStart || (long)engineStart + engineLength > biosStart ||
            !regionMap.Any(region => region.Kind == FlashRegionKind.BIOS &&
                region.Start == biosStart && region.Length == biosLength) ||
            !regionMap.Any(region => region.Kind == FlashRegionKind.ME &&
                region.Start == engineStart && region.Length == engineLength))
        {
            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
        }

        byte[] targetBios = SelectTargetRegion(
            targetImageBytes, targetImage, FlashRegionKind.BIOS, biosStart, biosLength);
        byte[] sourceEngine = SelectTargetRegion(
            targetImageBytes, targetImage, FlashRegionKind.ME, engineStart, engineLength);
        byte[] targetEngine = donor is null ? engineRegion.ToArray() : sourceEngine;

        if (targetEngine.Length != engineLength)
        {
            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
        }
        if (donor is not null)
        {
            if (!TpmBiosRepairPlanner.IsExactEngineDonor(targetEngine, donor))
            {
                throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
            }
        }
        else if (verifyEngineFirmware)
        {
            IntelEngineVerification verification = IntelEngineRegionVerifier.Verify(targetEngine, cancellationToken);
            if (!verification.Valid || verification.Report.Family == IntelEngineFirmwareFamily.Unknown)
            {
                throw new InvalidDataException(OperationError.IntelMeRegionInvalid,
                    new InvalidDataException(string.Join(Environment.NewLine, verification.Issues)));
            }
        }

        byte[] currentBios = new byte[biosLength];
        ReadRange(biosStart, currentBios, cancellationToken);
        ValidateTargetIdentity(currentBios, targetBios, cancellationToken);

        SpiProtectionSnapshot protectionSnapshot = ReadProtectionSnapshot();
        EnsureRegionReadWritePermission(protectionSnapshot.Permissions, FlashRegionKind.ME);
        EnsureRegionReadPermission(protectionSnapshot.Permissions, FlashRegionKind.BIOS);

        byte[] currentEngine = new byte[engineLength];
        ReadRange(engineStart, currentEngine, cancellationToken);
        if (donor is null)
        {
            if (!currentEngine.AsSpan().SequenceEqual(sourceEngine))
            {
                throw new IOException(OperationError.EngineSourceChanged);
            }
            if (verifyEngineFirmware)
            {
                IntelEngineVerification sourceVerification =
                    IntelEngineRegionVerifier.Verify(currentEngine, cancellationToken);
                if (!sourceVerification.Valid || sourceVerification.Report.Family == IntelEngineFirmwareFamily.Unknown)
                {
                    throw new InvalidDataException(OperationError.IntelMeRegionInvalid);
                }
            }
        }
        else if (!TpmBiosRepairPlanner.IsKnownLiveEngineSource(currentEngine, donor))
        {
            throw new InvalidDataException(TpmBiosRepairReason.EngineVersionUnsupported);
        }

        // Capture the board identities from the live region before the donor replaces it and
        // patch them back into the donor, so the MAC address, serial number and ME/SPS
        // identity survive the Engine write. Best-effort and fail-closed: a donor without a
        // recognizable identity is written unchanged.
        IntelEngineIdentity? capturedIdentity = IntelEngineIdentityInspector.Capture(currentEngine);
        string liveEngineSha256 = Convert.ToHexString(SHA256.HashData(currentEngine));
        if (capturedIdentity is not null)
        {
            IntelEngineIdentityInspector.Restore(targetEngine, capturedIdentity);
        }

        var changed = new List<int>();
        for (int offset = 0; offset < engineLength; offset += SectorBytes)
        {
            if (!currentEngine.AsSpan(offset, SectorBytes).SequenceEqual(targetEngine.AsSpan(offset, SectorBytes)))
            {
                changed.Add(offset);
            }
        }

        if (changed.Count == 0)
        {
            progress?.Report(1);
            return new(
                FlashRegionKind.ME,
                0,
                0,
                Convert.ToHexString(SHA256.HashData(targetEngine)),
                capturedIdentity,
                liveEngineSha256);
        }

        EnsureChangedSectorsWritable(engineStart, changed, protectionSnapshot.ProtectedRanges);
        EnsureChangedSectorsUse4KErase(engineStart, changed);
        EnsureProtectionConfigurationUnchanged(protectionSnapshot);

        byte[] preflight = new byte[SectorBytes];
        byte[] verify = new byte[SectorBytes];
        int completed = 0;
        foreach (int relativeOffset in changed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureProtectionConfigurationUnchanged(protectionSnapshot);

            uint absolute = checked(engineStart + (uint)relativeOffset);
            ReadRange(absolute, preflight, cancellationToken);
            if (!preflight.AsSpan().SequenceEqual(currentEngine.AsSpan(relativeOffset, SectorBytes)))
            {
                throw new IOException(OperationError.EngineSourceChanged);
            }

            // Engine writes never toggle BIOS_CNTL. Hardware sequencing is attempted only
            // when FRAP already grants host read/write access and no PR0-PR4 range protects
            // the sector. Once erase starts, finish and verify the current sector before
            // observing cancellation or protection drift.
            EnsureRegionMapUnchanged(reader, regionMap);
            EnsureProtectionConfigurationUnchanged(protectionSnapshot);
            Erase4K(absolute, CancellationToken.None);

            ReadOnlySpan<byte> sector = targetEngine.AsSpan(relativeOffset, SectorBytes);
            for (int chunk = 0; chunk < SectorBytes; chunk += X99Platform.Spi.TransferBytes)
            {
                ReadOnlySpan<byte> payload = sector.Slice(chunk, X99Platform.Spi.TransferBytes);
                if (payload.IndexOfAnyExcept(byte.MaxValue) < 0)
                {
                    continue;
                }

                EnsureCurrentSectorWritable(FlashRegionKind.ME, absolute, reader);
                Program64(checked(absolute + (uint)chunk), payload, CancellationToken.None);
            }

            ReadRange(absolute, verify, CancellationToken.None);
            if (!verify.AsSpan().SequenceEqual(sector))
            {
                throw new IOException(OperationError.FlashVerifyFailed);
            }

            completed++;
            progress?.Report(completed / (double)changed.Count);
            EnsureProtectionConfigurationUnchanged(protectionSnapshot);
        }

        byte[] final = new byte[engineLength];
        ReadRange(engineStart, final, CancellationToken.None);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(final), SHA256.HashData(targetEngine)))
        {
            throw new IOException(OperationError.FlashVerifyFailed);
        }

        progress?.Report(1);
        return new(
            FlashRegionKind.ME,
            changed.Count,
            changed.Count * SectorBytes,
            Convert.ToHexString(SHA256.HashData(final)),
            capturedIdentity,
            liveEngineSha256);
    }

    private void EnableBiosWriteAccess(byte initial, out bool biosWeModified)
    {
        bool initiallyEnabled = (initial & X99Platform.BiosWriteEnable) != 0;
        biosWeModified = false;
        if (!initiallyEnabled)
        {
            // Mark as modified before the write: even a partially applied write must be
            // restored to the original BIOSWE=0 state in finally.
            biosWeModified = true;
            registers.SetBiosWriteEnable(true);
        }
        EnsureBiosWriteAccess(eraseStarted: false);

        // A BIOSWE transition can generate an SMI when BLE is set. Read a second time after the
        // transition so an SMI handler that immediately revokes BIOSWE is detected before erase.
        Thread.SpinWait(256);
        EnsureBiosWriteAccess(eraseStarted: false);
    }

    private void EnsureBiosWriteAccess(bool eraseStarted)
    {
        byte control = registers.ReadBiosControl();
        EnsureSmmBiosWriteProtectionDisabled(control, eraseStarted);
        if ((control & X99Platform.BiosWriteEnable) != 0)
        {
            return;
        }
        throw new IOException(
            eraseStarted ? OperationError.FlashSectorWriteAccessLost : OperationError.FlashBiosWriteEnableUnavailable,
            new InvalidOperationException(DescribeBiosControl(control)));
    }

    private static void EnsureSmmBiosWriteProtectionDisabled(byte control, bool eraseStarted)
    {
        if ((control & X99Platform.SmmBiosWriteProtection) != 0)
        {
            string error = eraseStarted
                ? OperationError.FlashSmmWriteProtectionAfterErase
                : OperationError.FlashSmmWriteProtectionEnabled;
            throw new IOException(error, new InvalidOperationException(DescribeBiosControl(control)));
        }
    }

    private void RestoreBiosWriteAccess(byte initial, bool biosWeModified, Exception? operationFailure)
    {
        if (!biosWeModified)
        {
            // BIOSWE was already enabled (or never touched) before this operation. Do not
            // re-enable it if firmware/SMM revoked it while flashing was running.
            return;
        }

        bool initiallyEnabled = (initial & X99Platform.BiosWriteEnable) != 0;
        try
        {
            registers.SetBiosWriteEnable(initiallyEnabled);
            byte restored = registers.ReadBiosControl();
            if (((restored & X99Platform.BiosWriteEnable) != 0) != initiallyEnabled)
            {
                throw new IOException(OperationError.FlashBiosWriteRestoreFailed, new InvalidOperationException(
                    $"Initial {DescribeBiosControl(initial)}; restored {DescribeBiosControl(restored)}"));
            }
        }
        catch (Exception restoreError)
        {
            if (operationFailure is null)
            {
                throw new IOException(OperationError.FlashBiosWriteRestoreFailed, restoreError);
            }
            var combined = new IOException(OperationError.FlashBiosWriteRestoreFailed, operationFailure);
            combined.Data["BIOSWE restore failure"] = restoreError.ToString();
            combined.Data["Flash operation failure"] = operationFailure.ToString();
            throw combined;
        }
    }

    private static string DescribeBiosControl(byte value) =>
        $"BIOS_CNTL=0x{value:X2} (BIOSWE={((value & X99Platform.BiosWriteEnable) != 0 ? 1 : 0)}, " +
        $"BLE={((value & X99Platform.BiosLockEnable) != 0 ? 1 : 0)}, " +
        $"SMM_BWP={((value & X99Platform.SmmBiosWriteProtection) != 0 ? 1 : 0)})";

    /// <summary>
    /// The BIOS writer may only run when the BIOS region is disjoint from every other
    /// active region. An image whose BIOS region contains the descriptor, ME, GbE or PDR
    /// is analyzable, but flashing it would erase those regions too.
    /// </summary>
    internal static void EnsureBiosWriteIsIsolated(IReadOnlyList<FlashRegion> regions)
    {
        FlashRegion? bios = regions.SingleOrDefault(item => item.Kind == FlashRegionKind.BIOS);
        if (bios is null) return;
        foreach (FlashRegion other in regions)
        {
            if (other.Kind == FlashRegionKind.BIOS || other.Length <= 0) continue;
            if (other.Offset < bios.Offset + bios.Length && bios.Offset < other.Offset + other.Length)
            {
                throw new InvalidDataException(OperationError.FlashLayoutMismatch);
            }
        }
    }

    private static byte[] SelectTargetBios(ReadOnlySpan<byte> source, BiosImage image, uint expectedStart, int expectedLength)
    {
        EnsureBiosWriteIsIsolated(image.Regions);
        FlashRegion? region = image.Regions.SingleOrDefault(item => item.Kind == FlashRegionKind.BIOS);
        if (region is not null)
        {
            if (!region.WithinImage || region.Offset != expectedStart || region.Length != expectedLength ||
                region.Offset < 0 || region.Offset > source.Length - region.Length)
            {
                throw new InvalidDataException(OperationError.FlashLayoutMismatch);
            }
            return source.Slice(checked((int)region.Offset), checked((int)region.Length)).ToArray();
        }
        if (source.Length != expectedLength || image.Kind == ImageKind.Capsule)
        {
            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
        }
        return source.ToArray();
    }


    private static byte[] SelectTargetRegion(
        ReadOnlySpan<byte> source,
        BiosImage image,
        FlashRegionKind kind,
        uint expectedStart,
        int expectedLength)
    {
        FlashRegion? region = image.Regions.SingleOrDefault(item => item.Kind == kind);
        if (region is null || !region.WithinImage ||
            region.Offset != expectedStart || region.Length != expectedLength ||
            region.Offset < 0 || region.Offset > source.Length - region.Length)
        {
            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
        }

        return source.Slice(checked((int)region.Offset), checked((int)region.Length)).ToArray();
    }

    private static void ValidateTargetIdentity(
        ReadOnlySpan<byte> current,
        ReadOnlySpan<byte> target,
        CancellationToken token)
    {
        BiosImage currentImage = BiosImageLoader.Analyze(current, cancellationToken: token);
        BiosImage targetImage = BiosImageLoader.Analyze(target, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(currentImage);
        BiosImageLoader.EnsureValidBiosImage(targetImage);

        if (!TopLevelFirmwareVolumeTopologyCompatible(current, currentImage, target, targetImage,
                out string currentTopology, out string targetTopology))
        {
            var detail = new InvalidOperationException(
                $"Current top-level FV topology: {currentTopology}; target: {targetTopology}");
            var error = new InvalidDataException(OperationError.FlashLayoutMismatch, detail);
            error.Data["Flash.CurrentTopLevelFvTopology"] = currentTopology;
            error.Data["Flash.TargetTopLevelFvTopology"] = targetTopology;
            throw error;
        }

        if (!FirmwareBootCompatibilityForFlash(
                current, currentImage, target, targetImage, token, out string compatibilityEvidence))
        {
            var detail = new InvalidOperationException(compatibilityEvidence);
            var error = new InvalidDataException(OperationError.FlashIdentityMismatch, detail);
            // Firmware identity is diagnostic metadata only.  Chinese X99 boards routinely share
            // or cross-flash BIOS families, so manufacturer/model/version strings never authorize
            // or deny a write by themselves.
            AddIdentityDiagnostics(error, "Current", currentImage.FirmwareIdentity);
            AddIdentityDiagnostics(error, "Target", targetImage.FirmwareIdentity);
            error.Data["Flash.CompatibilityEvidence"] = compatibilityEvidence;
            error.Data["Flash.CurrentTopLevelFvTopology"] = currentTopology;
            error.Data["Flash.TargetTopLevelFvTopology"] = targetTopology;
            throw error;
        }
    }

    [Flags]
    private enum FirmwareBootRole
    {
        None = 0,
        SecurityCore = 1 << 0,
        PeiCore = 1 << 1,
        DxeCore = 1 << 2
    }

    private readonly record struct FirmwareBootProfile(
        bool X99PlatformEvidence,
        bool ResetVectorPlausible,
        bool DriverAnalysisComplete,
        int ActiveFileCount,
        int DriverCount,
        FirmwareBootRole Roles,
        IReadOnlyDictionary<long, FirmwareBootRole> RolesByVolume);

    /// <summary>
    /// Flash authorization is based on boot/platform structure, not marketing identity.  Chinese
    /// X99 boards are commonly sold under multiple brands and compatible firmware families are
    /// routinely cross-flashed.  BoardManufacturer/BoardName/BIOS version therefore remain only
    /// diagnostic metadata.  The caller has already required a compatible top-level FV layout;
    /// this second gate proves that both images contain a parseable UEFI boot chain and that the
    /// target still carries X99/Haswell-EP platform evidence.
    /// </summary>
    internal static bool FirmwareBootCompatibilityForFlash(
        ReadOnlySpan<byte> current,
        BiosImage currentImage,
        ReadOnlySpan<byte> target,
        BiosImage targetImage,
        CancellationToken token,
        out string evidence)
    {
        ArgumentNullException.ThrowIfNull(currentImage);
        ArgumentNullException.ThrowIfNull(targetImage);

        if (!TryBuildFirmwareBootProfile(target, targetImage, token, includedVolumeOffsets: null,
                out FirmwareBootProfile targetProfile, out string targetFailure))
        {
            evidence = $"target-boot-structure:{targetFailure}";
            return false;
        }

        // Validate the live image only at FV offsets that also exist in the target.  A bounded
        // live-only boot/recovery FV is intentionally opaque and preserved byte-for-byte by the
        // topology layer, so its internal FFS payload must not become an unrelated compatibility gate.
        HashSet<long> targetVolumeOffsets = SelectTopLevelVolumes(targetImage.Volumes)
            .Select(volume => volume.Offset)
            .ToHashSet();
        if (!TryBuildFirmwareBootProfile(current, currentImage, token, targetVolumeOffsets,
                out FirmwareBootProfile currentProfile, out string currentFailure))
        {
            evidence = $"current-boot-structure:{currentFailure}";
            return false;
        }

        // This writer is intentionally X99/C610 scoped.  Require positive platform evidence in
        // the image that is about to become executable.  The live image is already running on the
        // machine and is useful as a structural reference, but its brand/board strings are irrelevant.
        if (!targetProfile.X99PlatformEvidence)
        {
            evidence = "target-platform-evidence:x99-or-haswell-ep-not-found";
            return false;
        }

        if (!targetProfile.DriverAnalysisComplete || targetProfile.DriverCount == 0)
        {
            evidence = $"target-dxe-analysis:complete={targetProfile.DriverAnalysisComplete};drivers={targetProfile.DriverCount}";
            return false;
        }

        // SEC/PEI/DXE may differ by GUID and implementation between compatible Chinese BIOS
        // families, but their boot roles must remain in the corresponding top-level FV geometry.
        // Extra live-only recovery/backup FVs are ignored because they have no target counterpart
        // and are preserved by PreserveSafeLiveOnlyBootFirmwareVolume().
        foreach (KeyValuePair<long, FirmwareBootRole> item in targetProfile.RolesByVolume)
        {
            long offset = item.Key;
            FirmwareBootRole targetRoles = item.Value;
            if (targetRoles == FirmwareBootRole.None)
            {
                continue;
            }
            if (!currentProfile.RolesByVolume.TryGetValue(offset, out FirmwareBootRole currentRoles) ||
                (currentRoles & targetRoles) != targetRoles)
            {
                evidence =
                    $"boot-role-placement:offset=0x{offset:X};current={FormatBootRoles(currentRoles)};target={FormatBootRoles(targetRoles)}";
                return false;
            }
        }

        evidence =
            $"boot-compatibility:x99Target=1;currentX99={(currentProfile.X99PlatformEvidence ? 1 : 0)};" +
            $"currentRoles={FormatBootRoles(currentProfile.Roles)};targetRoles={FormatBootRoles(targetProfile.Roles)};" +
            $"currentFiles={currentProfile.ActiveFileCount};targetFiles={targetProfile.ActiveFileCount};" +
            $"currentDrivers={currentProfile.DriverCount};targetDrivers={targetProfile.DriverCount};" +
            $"currentReset={(currentProfile.ResetVectorPlausible ? 1 : 0)};targetReset={(targetProfile.ResetVectorPlausible ? 1 : 0)}";
        return true;
    }

    private static bool TryBuildFirmwareBootProfile(
        ReadOnlySpan<byte> source,
        BiosImage image,
        CancellationToken token,
        IReadOnlySet<long>? includedVolumeOffsets,
        out FirmwareBootProfile profile,
        out string failure)
    {
        profile = default;
        failure = string.Empty;

        if (!ResetVectorPlausible(source))
        {
            failure = "reset-vector-invalid";
            return false;
        }

        FirmwareVolume[] topLevel = SelectTopLevelVolumes(image.Volumes)
            .Where(volume => includedVolumeOffsets is null || includedVolumeOffsets.Contains(volume.Offset))
            .ToArray();
        if (topLevel.Length == 0)
        {
            failure = "no-top-level-fv";
            return false;
        }

        const byte FfsSecurityCore = 0x03;
        const byte FfsPeiCore = 0x04;
        const byte FfsDxeCore = 0x05;
        int activeFiles = 0;
        FirmwareBootRole allRoles = FirmwareBootRole.None;
        var rolesByVolume = new Dictionary<long, FirmwareBootRole>();

        foreach (FirmwareVolume volume in topLevel)
        {
            token.ThrowIfCancellationRequested();
            if (!volume.HeaderChecksumValid ||
                !UefiFfsVolumeScanner.TryReadFiles(source, volume, token, out _, out IReadOnlyList<UefiFfsFileLocation> files))
            {
                failure = $"ffs-parse-failed@0x{volume.Offset:X}";
                return false;
            }

            FirmwareBootRole volumeRoles = FirmwareBootRole.None;
            foreach (UefiFfsFileLocation file in files)
            {
                if (file.State != FfsFileState.DataValid)
                {
                    continue;
                }
                activeFiles++;
                volumeRoles |= file.Type switch
                {
                    FfsSecurityCore => FirmwareBootRole.SecurityCore,
                    FfsPeiCore => FirmwareBootRole.PeiCore,
                    FfsDxeCore => FirmwareBootRole.DxeCore,
                    _ => FirmwareBootRole.None
                };
            }
            rolesByVolume[volume.Offset] = volumeRoles;
            allRoles |= volumeRoles;
        }

        FirmwareBootRole requiredRoles =
            FirmwareBootRole.SecurityCore | FirmwareBootRole.PeiCore | FirmwareBootRole.DxeCore;
        if ((allRoles & requiredRoles) != requiredRoles)
        {
            failure = $"boot-cores-missing:{FormatBootRoles(allRoles)}";
            return false;
        }

        profile = new FirmwareBootProfile(
            X99PlatformEvidence.IsPresent(image),
            true,
            !image.UefiDrivers.Incomplete,
            activeFiles,
            image.UefiDrivers.Drivers.Count,
            allRoles,
            rolesByVolume);
        return true;
    }

    private static bool ResetVectorPlausible(ReadOnlySpan<byte> source)
    {
        const int ResetVectorBytes = 16;
        if (source.Length < ResetVectorBytes)
        {
            return false;
        }

        ReadOnlySpan<byte> vector = source[^ResetVectorBytes..];
        bool anyProgrammed = false;
        bool hasControlTransfer = false;
        foreach (byte value in vector)
        {
            if (value is not (0x00 or 0xFF))
            {
                anyProgrammed = true;
            }
            if (value is 0xE9 or 0xEA or 0xEB)
            {
                hasControlTransfer = true;
            }
        }
        return anyProgrammed && hasControlTransfer;
    }


    private static string FormatBootRoles(FirmwareBootRole roles)
    {
        if (roles == FirmwareBootRole.None)
        {
            return "none";
        }
        var names = new List<string>(3);
        if ((roles & FirmwareBootRole.SecurityCore) != 0) names.Add("SEC");
        if ((roles & FirmwareBootRole.PeiCore) != 0) names.Add("PEI");
        if ((roles & FirmwareBootRole.DxeCore) != 0) names.Add("DXE");
        return string.Join("+", names);
    }

    private static void AddIdentityDiagnostics(
        InvalidDataException error,
        string prefix,
        FirmwareImageIdentity identity)
    {
        error.Data[$"Flash.{prefix}.BiosManufacturer"] = identity.BiosManufacturer ?? "<missing>";
        error.Data[$"Flash.{prefix}.BiosVersion"] = identity.BiosVersion ?? "<missing>";
        error.Data[$"Flash.{prefix}.BoardManufacturer"] = identity.BoardManufacturer ?? "<missing>";
        error.Data[$"Flash.{prefix}.BoardName"] = identity.BoardName ?? "<missing>";
        error.Data[$"Flash.{prefix}.BoardVersion"] = identity.BoardVersion ?? "<missing>";
    }

    internal static bool TopLevelFirmwareVolumeTopologyCompatible(
        ReadOnlySpan<byte> current,
        BiosImage currentImage,
        ReadOnlySpan<byte> target,
        BiosImage targetImage,
        out string currentTopology,
        out string targetTopology)
    {
        FirmwareVolume[] currentVolumes = SelectTopLevelVolumes(currentImage.Volumes);
        FirmwareVolume[] targetVolumes = SelectTopLevelVolumes(targetImage.Volumes);
        currentTopology = DescribeTopology(current, currentVolumes);
        targetTopology = DescribeTopology(target, targetVolumes);

        if (currentVolumes.Length == 0 ||
            HasPartialOverlap(currentVolumes) || HasPartialOverlap(targetVolumes))
        {
            return false;
        }

        if (currentVolumes.Length == targetVolumes.Length)
        {
            return FirmwareVolumeSequencesMatch(
                current, currentVolumes, target, targetVolumes, targetStartIndex: 0);
        }

        // Some live Wellsburg images expose a second 256 KiB boot FV immediately
        // after the first one even though the catalog image leaves that slot erased.
        // Treat it as an opaque live-only boot peer, not as a mirror: its payload may
        // legitimately differ.  Accept only when geometry, filesystem and the stable
        // FV header match the first boot FV, the catalog slot is erased, and at least
        // two later outer-FV anchors still match.  This remains deliberately narrower
        // than accepting an arbitrary extra/missing FV.
        if (TryGetSafeLiveOnlyBootFirmwareVolume(
                current, currentVolumes, target, targetVolumes, out _, out _))
        {
            return true;
        }

        // A reported Wellsburg live BIOS-region scan left the leading boot FV
        // undiscoverable while every later top-level FV remained byte-identifiable. The
        // underlying cause is not assumed here. Do not
        // disable the topology gate for that case: tolerate exactly one missing target FV,
        // only at BIOS-region offset zero, only when at least two later top-level FVs match
        // exactly (geometry, filesystem and stable header), and only when those matching
        // anchors cover at least 75% of the BIOS region.  Any middle/trailing disappearance,
        // multiple missing FVs, changed anchor header/geometry, or weakly anchored image still
        // fails closed.
        return LeadingBootFirmwareVolumeMissingFromCurrentIsSafelyAnchored(
            current, currentVolumes, target, targetVolumes);
    }

    private static bool FirmwareVolumeSequencesMatch(
        ReadOnlySpan<byte> current,
        IReadOnlyList<FirmwareVolume> currentVolumes,
        ReadOnlySpan<byte> target,
        IReadOnlyList<FirmwareVolume> targetVolumes,
        int targetStartIndex)
    {
        if (targetStartIndex < 0 || targetStartIndex > targetVolumes.Count ||
            currentVolumes.Count != targetVolumes.Count - targetStartIndex)
        {
            return false;
        }

        for (int index = 0; index < currentVolumes.Count; index++)
        {
            FirmwareVolume currentVolume = currentVolumes[index];
            FirmwareVolume targetVolume = targetVolumes[index + targetStartIndex];
            if (currentVolume.Offset != targetVolume.Offset ||
                currentVolume.Length != targetVolume.Length ||
                currentVolume.FileSystem != targetVolume.FileSystem ||
                !TryReadStableFirmwareVolumeHeader(current, currentVolume, out byte[] currentHeader) ||
                !TryReadStableFirmwareVolumeHeader(target, targetVolume, out byte[] targetHeader) ||
                !currentHeader.AsSpan().SequenceEqual(targetHeader))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetSafeLiveOnlyBootFirmwareVolume(
        ReadOnlySpan<byte> current,
        IReadOnlyList<FirmwareVolume> currentVolumes,
        ReadOnlySpan<byte> target,
        IReadOnlyList<FirmwareVolume> targetVolumes,
        out int preserveOffset,
        out int preserveLength)
    {
        preserveOffset = 0;
        preserveLength = 0;
        const int MinimumMatchingAnchorCount = 2;
        const int MinimumSharedCoverageNumerator = 3;
        const int MinimumSharedCoverageDenominator = 4;

        if (current.Length <= 0 || current.Length != target.Length ||
            currentVolumes.Count != targetVolumes.Count + 1 ||
            targetVolumes.Count < MinimumMatchingAnchorCount + 1 ||
            currentVolumes.Count < 4)
        {
            return false;
        }

        FirmwareVolume firstCurrent = currentVolumes[0];
        FirmwareVolume liveOnlyCurrent = currentVolumes[1];
        FirmwareVolume firstTarget = targetVolumes[0];
        if (firstCurrent.Offset != 0 || firstCurrent.Length <= 0 ||
            liveOnlyCurrent.Offset != firstCurrent.Length ||
            liveOnlyCurrent.Length != firstCurrent.Length ||
            liveOnlyCurrent.FileSystem != firstCurrent.FileSystem ||
            firstTarget.Offset != firstCurrent.Offset ||
            firstTarget.Length != firstCurrent.Length ||
            firstTarget.FileSystem != firstCurrent.FileSystem)
        {
            return false;
        }

        long liveOnlyEnd;
        try
        {
            liveOnlyEnd = checked(liveOnlyCurrent.Offset + liveOnlyCurrent.Length);
        }
        catch (OverflowException)
        {
            return false;
        }

        if (liveOnlyEnd > targetVolumes[1].Offset ||
            liveOnlyCurrent.Offset < 0 || liveOnlyCurrent.Length > int.MaxValue ||
            firstCurrent.Offset < 0 || firstCurrent.Length > int.MaxValue ||
            liveOnlyCurrent.Offset > current.Length - liveOnlyCurrent.Length ||
            firstCurrent.Offset > current.Length - firstCurrent.Length ||
            liveOnlyCurrent.Offset > target.Length - liveOnlyCurrent.Length)
        {
            return false;
        }

        if (!TryReadStableFirmwareVolumeHeader(current, firstCurrent, out byte[] firstCurrentHeader) ||
            !TryReadStableFirmwareVolumeHeader(current, liveOnlyCurrent, out byte[] liveOnlyHeader) ||
            !TryReadStableFirmwareVolumeHeader(target, firstTarget, out byte[] firstTargetHeader) ||
            !firstCurrentHeader.AsSpan().SequenceEqual(liveOnlyHeader) ||
            !firstCurrentHeader.AsSpan().SequenceEqual(firstTargetHeader))
        {
            return false;
        }

        long preservedGapLength = targetVolumes[1].Offset - liveOnlyCurrent.Offset;
        if (preservedGapLength < liveOnlyCurrent.Length || preservedGapLength > int.MaxValue)
        {
            return false;
        }

        ReadOnlySpan<byte> targetLiveOnlyGap = target.Slice(
            checked((int)liveOnlyCurrent.Offset), checked((int)preservedGapLength));
        for (int index = 0; index < targetLiveOnlyGap.Length; index++)
        {
            if (targetLiveOnlyGap[index] != 0xFF)
            {
                return false;
            }
        }

        if (!FirmwareVolumeSequencesMatch(
                current, [firstCurrent], target, [firstTarget], targetStartIndex: 0))
        {
            return false;
        }

        FirmwareVolume[] laterCurrent = currentVolumes.Skip(2).ToArray();
        if (laterCurrent.Length < MinimumMatchingAnchorCount ||
            !FirmwareVolumeSequencesMatch(
                current, laterCurrent, target, targetVolumes, targetStartIndex: 1))
        {
            return false;
        }

        long sharedCoverage = 0;
        try
        {
            foreach (FirmwareVolume volume in laterCurrent)
            {
                sharedCoverage = checked(sharedCoverage + volume.Length);
            }
        }
        catch (OverflowException)
        {
            return false;
        }

        if (sharedCoverage * MinimumSharedCoverageDenominator <
            (long)target.Length * MinimumSharedCoverageNumerator)
        {
            return false;
        }

        preserveOffset = checked((int)liveOnlyCurrent.Offset);
        preserveLength = checked((int)preservedGapLength);
        return true;
    }

    private static byte[] PreserveSafeLiveOnlyBootFirmwareVolume(
        ReadOnlySpan<byte> current,
        ReadOnlySpan<byte> target,
        CancellationToken token)
    {
        BiosImage currentImage = BiosImageLoader.Analyze(current, cancellationToken: token);
        BiosImage targetImage = BiosImageLoader.Analyze(target, cancellationToken: token);
        FirmwareVolume[] currentVolumes = SelectTopLevelVolumes(currentImage.Volumes);
        FirmwareVolume[] targetVolumes = SelectTopLevelVolumes(targetImage.Volumes);
        if (!TryGetSafeLiveOnlyBootFirmwareVolume(
                current, currentVolumes, target, targetVolumes, out int preserveOffset, out int preserveLength))
        {
            return target.ToArray();
        }

        byte[] effectiveTarget = target.ToArray();
        current.Slice(preserveOffset, preserveLength).CopyTo(
            effectiveTarget.AsSpan(preserveOffset, preserveLength));
        // The merged BIOS must still be a structurally valid image before any erase is allowed.
        BiosImage effectiveImage = BiosImageLoader.Analyze(effectiveTarget, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(effectiveImage);
        return effectiveTarget;
    }

    private static bool LeadingBootFirmwareVolumeMissingFromCurrentIsSafelyAnchored(
        ReadOnlySpan<byte> current,
        IReadOnlyList<FirmwareVolume> currentVolumes,
        ReadOnlySpan<byte> target,
        IReadOnlyList<FirmwareVolume> targetVolumes)
    {
        const int MinimumMatchingAnchorCount = 2;
        const int MinimumSharedCoverageNumerator = 3;
        const int MinimumSharedCoverageDenominator = 4;

        if (current.Length <= 0 || current.Length != target.Length ||
            targetVolumes.Count != currentVolumes.Count + 1 ||
            currentVolumes.Count < MinimumMatchingAnchorCount)
        {
            return false;
        }

        FirmwareVolume missingLeading = targetVolumes[0];
        if (missingLeading.Offset != 0 || missingLeading.Length <= 0 ||
            !TryReadStableFirmwareVolumeHeader(target, missingLeading, out _))
        {
            return false;
        }

        FirmwareVolume firstShared = targetVolumes[1];
        long missingEnd;
        try
        {
            missingEnd = checked(missingLeading.Offset + missingLeading.Length);
        }
        catch (OverflowException)
        {
            return false;
        }

        if (missingEnd > firstShared.Offset ||
            !FirmwareVolumeSequencesMatch(
                current, currentVolumes, target, targetVolumes, targetStartIndex: 1))
        {
            return false;
        }

        long sharedCoverage = 0;
        try
        {
            foreach (FirmwareVolume volume in currentVolumes)
            {
                sharedCoverage = checked(sharedCoverage + volume.Length);
            }
        }
        catch (OverflowException)
        {
            return false;
        }

        return sharedCoverage * MinimumSharedCoverageDenominator >=
            (long)target.Length * MinimumSharedCoverageNumerator;
    }

    private static FirmwareVolume[] SelectTopLevelVolumes(IReadOnlyList<FirmwareVolume> volumes)
    {
        FirmwareVolume[] ordered = volumes
            .GroupBy(volume => (volume.Offset, volume.Length, volume.FileSystem))
            .Select(group => group.First())
            .OrderBy(volume => volume.Offset)
            .ThenByDescending(volume => volume.Length)
            .ToArray();
        var result = new List<FirmwareVolume>(ordered.Length);
        for (int index = 0; index < ordered.Length; index++)
        {
            FirmwareVolume candidate = ordered[index];
            bool nested = false;
            for (int outerIndex = 0; outerIndex < ordered.Length; outerIndex++)
            {
                if (outerIndex == index)
                {
                    continue;
                }

                FirmwareVolume outer = ordered[outerIndex];
                if (StrictlyContains(outer, candidate))
                {
                    nested = true;
                    break;
                }
            }

            if (!nested)
            {
                result.Add(candidate);
            }
        }

        return result.ToArray();
    }

    private static bool StrictlyContains(FirmwareVolume outer, FirmwareVolume inner)
    {
        if (outer.Offset < 0 || outer.Length <= 0 || inner.Offset < 0 || inner.Length <= 0 ||
            (outer.Offset == inner.Offset && outer.Length == inner.Length))
        {
            return false;
        }

        try
        {
            long outerEnd = checked(outer.Offset + outer.Length);
            long innerEnd = checked(inner.Offset + inner.Length);
            return inner.Offset >= outer.Offset && innerEnd <= outerEnd;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool HasPartialOverlap(IReadOnlyList<FirmwareVolume> volumes)
    {
        for (int index = 1; index < volumes.Count; index++)
        {
            FirmwareVolume previous = volumes[index - 1];
            FirmwareVolume current = volumes[index];
            try
            {
                if (checked(previous.Offset + previous.Length) > current.Offset)
                {
                    return true;
                }
            }
            catch (OverflowException)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryReadStableFirmwareVolumeHeader(
        ReadOnlySpan<byte> source,
        FirmwareVolume volume,
        out byte[] header)
    {
        header = [];
        if (volume.Offset < 0 || volume.Length < UefiFirmwareSpecification.FirmwareVolumeMinimumLengthBytes ||
            volume.Offset > source.Length - UefiFirmwareSpecification.FirmwareVolumeMinimumHeaderBytes)
        {
            return false;
        }

        int start = checked((int)volume.Offset);
        ushort headerLength = BinaryPrimitives.ReadUInt16LittleEndian(
            source[(start + UefiFirmwareSpecification.FirmwareVolumeHeaderLengthOffset)..]);
        if (headerLength < UefiFirmwareSpecification.FirmwareVolumeMinimumLengthBytes ||
            headerLength > volume.Length || start > source.Length - headerLength)
        {
            return false;
        }

        header = source.Slice(start, headerLength).ToArray();
        header[UefiFirmwareSpecification.FirmwareVolumeChecksumOffset] = 0;
        header[UefiFirmwareSpecification.FirmwareVolumeChecksumOffset + 1] = 0;
        return true;
    }

    private static string DescribeTopology(ReadOnlySpan<byte> source, IReadOnlyList<FirmwareVolume> volumes)
    {
        var parts = new string[volumes.Count];
        for (int index = 0; index < volumes.Count; index++)
        {
            FirmwareVolume volume = volumes[index];
            string headerFingerprint = TryReadStableFirmwareVolumeHeader(source, volume, out byte[] header)
                ? Convert.ToHexString(SHA256.HashData(header).AsSpan(0, 8))
                : "invalid";
            string contentFingerprint = volume.Offset >= 0 && volume.Length > 0 &&
                volume.Offset <= source.Length - volume.Length && volume.Length <= int.MaxValue
                ? Convert.ToHexString(SHA256.HashData(source.Slice(checked((int)volume.Offset), checked((int)volume.Length))).AsSpan(0, 8))
                : "invalid";
            parts[index] = $"0x{volume.Offset:X}+0x{volume.Length:X}:{volume.FileSystem:D}:H={headerFingerprint}:C={contentFingerprint}";
        }
        return string.Join(";", parts);
    }

    private (uint Start, int Length) ReadBiosRegion() =>
        ReadFlashRegion(X99Platform.Spi.BiosRegionRegister);

    private (uint Start, int Length) ReadFlashRegion(int register)
    {
        if (register is not (X99Platform.Spi.BiosRegionRegister or X99Platform.Spi.ManagementEngineRegionRegister))
        {
            throw new ArgumentOutOfRangeException(nameof(register));
        }

        uint value = registers.Read(register, X99Platform.Spi.DwordWidth);
        if ((value & X99Platform.Spi.RegionReservedBitsMask) != 0)
        {
            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
        }
        uint start = (value & X99Platform.Spi.RegionFieldMask) << X99Platform.Spi.RegionAddressShift;
        uint limit = ((value >> 16) & X99Platform.Spi.RegionFieldMask) << X99Platform.Spi.RegionAddressShift;
        limit |= X99Platform.Spi.RegionTailMask;
        if (start > limit || limit >= X99Platform.Spi.MaximumHardwareSequenceAddressExclusive)
        {
            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
        }
        return (start, checked((int)(limit - start + 1)));
    }

    private void EnsureControllerReady()
    {
        uint status = registers.Read(X99Platform.Spi.HardwareStatusRegister, X99Platform.Spi.WordWidth);
        if (status == ushort.MaxValue || (status & X99Platform.Spi.DescriptorValid) == 0)
        {
            throw new IOException(OperationError.DescriptorUnavailable);
        }
        if ((status & X99Platform.Spi.CycleInProgress) != 0)
        {
            throw new IOException(OperationError.SpiBusy);
        }
    }

    private static void EnsureRegionWritePermission(uint permissions, FlashRegionKind kind)
    {
        uint writeBit = 1u << (8 + (int)kind);
        if ((permissions & writeBit) == 0)
        {
            throw new IOException(OperationError.WriteProtected);
        }
    }

    private static void EnsureRegionReadPermission(uint permissions, FlashRegionKind kind)
    {
        uint readBit = 1u << (int)kind;
        if ((permissions & readBit) == 0)
        {
            throw new IOException(OperationError.ReadProtected);
        }
    }

    private static void EnsureRegionReadWritePermission(uint permissions, FlashRegionKind kind)
    {
        uint readBit = 1u << (int)kind;
        uint writeBit = 1u << (8 + (int)kind);
        if ((permissions & readBit) == 0 || (permissions & writeBit) == 0)
        {
            throw new IOException(OperationError.WriteProtected);
        }
    }

    /// <summary>Read-only snapshot of the SPI descriptor permissions and protected ranges.</summary>
    public SpiProtectionSnapshot ReadProtectionSnapshot()
    {
        uint permissions = registers.Read(
            X99Platform.Spi.FlashRegionAccessPermissionsRegister,
            X99Platform.Spi.DwordWidth);
        var protectedRanges = new uint[X99Platform.Spi.ProtectedRangeCount];
        for (int index = 0; index < protectedRanges.Length; index++)
        {
            int register = X99Platform.Spi.ProtectedRange0Register +
                index * X99Platform.Spi.ProtectedRangeRegisterStride;
            protectedRanges[index] = registers.Read(register, X99Platform.Spi.DwordWidth);
        }
        return new SpiProtectionSnapshot(permissions, protectedRanges, registers.ReadBiosControl());
    }

    private void EnsureProtectionConfigurationUnchanged(SpiProtectionSnapshot expected)
    {
        EnsureControllerReady();
        uint currentPermissions = registers.Read(
            X99Platform.Spi.FlashRegionAccessPermissionsRegister,
            X99Platform.Spi.DwordWidth);
        if (currentPermissions != expected.Permissions)
        {
            throw new IOException(OperationError.FlashProtectionStateChanged);
        }

        for (int index = 0; index < expected.ProtectedRanges.Length; index++)
        {
            int register = X99Platform.Spi.ProtectedRange0Register +
                index * X99Platform.Spi.ProtectedRangeRegisterStride;
            uint current = registers.Read(register, X99Platform.Spi.DwordWidth);
            if (current != expected.ProtectedRanges[index])
            {
                throw new IOException(OperationError.FlashProtectionStateChanged);
            }
        }

        byte currentBiosControl = registers.ReadBiosControl();
        if (((currentBiosControl ^ expected.BiosControl) & X99Platform.BiosLockEnable) != 0)
        {
            throw new IOException(OperationError.FlashProtectionStateChanged);
        }
    }

    private static void EnsureRegionMapUnchanged(
        X99SpiReader reader,
        IReadOnlyList<X99SpiReader.SpiRegionDefinition> expected)
    {
        IReadOnlyList<X99SpiReader.SpiRegionDefinition> current;
        try
        {
            current = reader.ReadRegionMap();
        }
        catch (InvalidDataException error)
        {
            throw new IOException(OperationError.FlashProtectionStateChanged, error);
        }
        if (!current.SequenceEqual(expected))
        {
            throw new IOException(OperationError.FlashProtectionStateChanged);
        }
    }

    private static void EnsureChangedSectorsWritable(
        uint biosStart,
        IReadOnlyList<int> changedSectors,
        IReadOnlyList<uint> protectedRanges)
    {
        for (int index = 0; index < protectedRanges.Count; index++)
        {
            uint value = protectedRanges[index];
            if ((value & X99Platform.Spi.ProtectedRangeReservedBitsMask) != 0)
            {
                throw new InvalidDataException(OperationError.FlashLayoutMismatch);
            }
            if ((value & X99Platform.Spi.ProtectedRangeWriteProtection) == 0)
            {
                continue;
            }

            uint protectedStart = (value & X99Platform.Spi.ProtectedRangeFieldMask) <<
                X99Platform.Spi.RegionAddressShift;
            uint protectedEnd = ((value >> 16) & X99Platform.Spi.ProtectedRangeFieldMask) <<
                X99Platform.Spi.RegionAddressShift;
            protectedEnd |= X99Platform.Spi.RegionTailMask;
            if (protectedStart > protectedEnd)
            {
                throw new InvalidDataException(OperationError.FlashLayoutMismatch);
            }

            foreach (int relativeOffset in changedSectors)
            {
                uint sectorStart = checked(biosStart + (uint)relativeOffset);
                uint sectorEnd = checked(sectorStart + (uint)SectorBytes - 1u);
                if (sectorStart <= protectedEnd && sectorEnd >= protectedStart)
                {
                    throw new IOException(OperationError.WriteProtected);
                }
            }
        }
    }

    private void EnsureCurrentSectorWritable(FlashRegionKind kind, uint sectorStart, X99SpiReader reader)
    {
        uint permissions = registers.Read(
            X99Platform.Spi.FlashRegionAccessPermissionsRegister,
            X99Platform.Spi.DwordWidth);
        uint writeBit = 1u << (8 + (int)kind);
        if ((permissions & writeBit) == 0)
        {
            throw CreateSectorWriteLost();
        }

        uint sectorEnd = checked(sectorStart + (uint)SectorBytes - 1u);
        for (int index = 0; index < X99Platform.Spi.ProtectedRangeCount; index++)
        {
            int register = X99Platform.Spi.ProtectedRange0Register +
                index * X99Platform.Spi.ProtectedRangeRegisterStride;
            uint value = registers.Read(register, X99Platform.Spi.DwordWidth);
            if ((value & X99Platform.Spi.ProtectedRangeReservedBitsMask) != 0)
            {
                throw CreateSectorWriteLost();
            }
            if ((value & X99Platform.Spi.ProtectedRangeWriteProtection) == 0)
            {
                continue;
            }

            uint protectedStart = (value & X99Platform.Spi.ProtectedRangeFieldMask) <<
                X99Platform.Spi.RegionAddressShift;
            uint protectedEnd = ((value >> 16) & X99Platform.Spi.ProtectedRangeFieldMask) <<
                X99Platform.Spi.RegionAddressShift;
            protectedEnd |= X99Platform.Spi.RegionTailMask;
            if (protectedStart > protectedEnd || (sectorStart <= protectedEnd && sectorEnd >= protectedStart))
            {
                throw CreateSectorWriteLost();
            }
        }

        IReadOnlyList<X99SpiReader.SpiRegionDefinition> currentMap;
        try
        {
            currentMap = reader.ReadRegionMap();
        }
        catch (InvalidDataException error)
        {
            throw CreateSectorWriteLost(error);
        }
        X99SpiReader.SpiRegionDefinition? region = currentMap.FirstOrDefault(item => item.Kind == kind);
        if (region is null || sectorStart < region.Start ||
            (ulong)sectorStart + SectorBytes > (ulong)region.Start + (ulong)region.Length)
        {
            throw CreateSectorWriteLost();
        }
    }

    private static IOException CreateSectorWriteLost(Exception? inner = null) =>
        new(OperationError.FlashSectorWriteAccessLost,
            inner ?? new InvalidOperationException("Write access to the current SPI sector was revoked."));

    private void EnsureChangedSectorsUse4KErase(uint biosStart, IReadOnlyList<int> changedSectors)
    {
        foreach (int relativeOffset in changedSectors)
        {
            uint address = checked(biosStart + (uint)relativeOffset);
            EnsureEraseSize4K(address);
        }
    }

    private void EnsureEraseSize4K(uint address)
    {
        uint before = registers.Read(X99Platform.Spi.HardwareStatusRegister, X99Platform.Spi.WordWidth);
        if (before == ushort.MaxValue || (before & X99Platform.Spi.DescriptorValid) == 0)
        {
            throw new IOException(OperationError.DescriptorUnavailable);
        }
        if ((before & X99Platform.Spi.CycleInProgress) != 0)
        {
            throw new IOException(OperationError.SpiBusy);
        }
        registers.Write(X99Platform.Spi.FlashAddressRegister, X99Platform.Spi.DwordWidth, address);
        uint status = registers.Read(X99Platform.Spi.HardwareStatusRegister, X99Platform.Spi.WordWidth);
        if ((status & X99Platform.Spi.CycleInProgress) != 0)
        {
            throw new IOException(OperationError.SpiBusy);
        }
        if ((status & X99Platform.Spi.BlockEraseSizeMask) != X99Platform.Spi.BlockEraseSize4K)
        {
            throw new IOException(OperationError.FlashEraseSizeUnsupported);
        }
    }

    private void ReadRange(uint address, Span<byte> destination, CancellationToken token)
    {
        for (int offset = 0; offset < destination.Length; offset += X99Platform.Spi.TransferBytes)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(X99Platform.Spi.TransferBytes, destination.Length - offset);
            if (count != X99Platform.Spi.TransferBytes)
            {
                throw new InvalidDataException(OperationError.FlashLayoutMismatch);
            }
            StartCycle(address + (uint)offset, X99Platform.Spi.ReadCycleCommand, token);
            Span<byte> dataWindow = destination.Slice(offset, X99Platform.Spi.TransferBytes);
            if (registers is ISpiDataWindowReader bulkReader)
            {
                bulkReader.ReadDataWindow(dataWindow);
            }
            else
            {
                for (int dword = 0; dword < X99Platform.Spi.TransferDwords; dword++)
                {
                    uint value = registers.Read(
                        X99Platform.Spi.FlashData0Register + dword * X99Platform.Spi.DwordWidth,
                        X99Platform.Spi.DwordWidth);
                    BinaryPrimitives.WriteUInt32LittleEndian(
                        dataWindow.Slice(dword * X99Platform.Spi.DwordWidth, X99Platform.Spi.DwordWidth),
                        value);
                }
            }
        }
    }

    private void Program64(uint address, ReadOnlySpan<byte> data, CancellationToken token)
    {
        if (data.Length != X99Platform.Spi.TransferBytes)
        {
            throw new ArgumentException("The transfer buffer must match the SPI transfer size.", nameof(data));
        }
        if (address % X99Platform.Spi.TransferBytes != 0)
        {
            throw new ArgumentException("The SPI address must be transfer-aligned.", nameof(address));
        }
        // Check SCIP/stale status before touching the data window so a busy controller
        // cannot receive a half-updated 64-byte write payload.
        PrepareCycle();
        for (int dword = 0; dword < X99Platform.Spi.TransferDwords; dword++)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(dword * 4, 4));
            registers.Write(
                X99Platform.Spi.FlashData0Register + dword * X99Platform.Spi.DwordWidth,
                X99Platform.Spi.DwordWidth,
                value);
        }
        IssueCycle(address, X99Platform.Spi.ProgramCycleCommand, token);
    }

    private void Erase4K(uint address, CancellationToken token)
    {
        if ((address & (SectorBytes - 1)) != 0)
        {
            throw new ArgumentException("The erase address must be sector-aligned.", nameof(address));
        }
        PrepareCycle();
        IssueCycle(address, X99Platform.Spi.Erase4KCycleCommand, token);
    }

    private void StartCycle(uint address, uint command, CancellationToken token)
    {
        PrepareCycle();
        IssueCycle(address, command, token);
    }

    private void PrepareCycle()
    {
        uint before = registers.Read(X99Platform.Spi.HardwareStatusRegister, X99Platform.Spi.WordWidth);
        if (before == ushort.MaxValue || (before & X99Platform.Spi.DescriptorValid) == 0)
        {
            throw new IOException(OperationError.DescriptorUnavailable);
        }
        if ((before & X99Platform.Spi.CycleInProgress) != 0)
        {
            throw new IOException(OperationError.SpiBusy);
        }

        // Clear only the RW1C completion bits and verify the clear before changing
        // FADDR/HSFC; otherwise a stale FDONE could complete the next wait immediately.
        registers.Write(X99Platform.Spi.HardwareStatusRegister, X99Platform.Spi.WordWidth,
            before & X99Platform.Spi.CompletionStatusWriteOneToClear);
        uint cleared = registers.Read(X99Platform.Spi.HardwareStatusRegister, X99Platform.Spi.WordWidth);
        if ((cleared & X99Platform.Spi.CompletionStatusWriteOneToClear) != 0)
        {
            throw new IOException(OperationError.SpiStatusClearFailed, new InvalidOperationException(
                $"SPI status clear failed: HSFS=0x{cleared:X4}."));
        }
        if ((cleared & X99Platform.Spi.CycleInProgress) != 0)
        {
            throw new IOException(OperationError.SpiBusy);
        }
    }

    private void IssueCycle(uint address, uint command, CancellationToken token)
    {
        registers.Write(X99Platform.Spi.FlashAddressRegister, X99Platform.Spi.DwordWidth, address);
        uint readback = registers.Read(X99Platform.Spi.FlashAddressRegister, X99Platform.Spi.DwordWidth);
        if (readback != address)
        {
            throw CreateCycleFailure(OperationError.SpiCycleError, address, command,
                $"FADDR readback 0x{readback:X8} does not match the requested address.");
        }
        // Re-check SCIP and stale completion after the FDATA payload was prepared, immediately
        // before HSFC starts the destructive/programming cycle.
        uint finalStatus = registers.Read(X99Platform.Spi.HardwareStatusRegister, X99Platform.Spi.WordWidth);
        if (finalStatus == ushort.MaxValue || (finalStatus & X99Platform.Spi.DescriptorValid) == 0)
        {
            throw new IOException(OperationError.DescriptorUnavailable);
        }
        if ((finalStatus & X99Platform.Spi.CycleInProgress) != 0)
        {
            throw new IOException(OperationError.SpiBusy);
        }
        if ((finalStatus & X99Platform.Spi.CompletionStatusWriteOneToClear) != 0)
        {
            throw new IOException(OperationError.SpiStatusClearFailed, new InvalidOperationException(
                $"SPI completion status changed before FGO: HSFS=0x{finalStatus:X4}, FADDR=0x{address:X8}, HSFC=0x{command:X4}."));
        }
        if (command == X99Platform.Spi.Erase4KCycleCommand &&
            (finalStatus & X99Platform.Spi.BlockEraseSizeMask) != X99Platform.Spi.BlockEraseSize4K)
        {
            throw new IOException(OperationError.FlashEraseSizeUnsupported);
        }
        uint finalAddress = registers.Read(X99Platform.Spi.FlashAddressRegister, X99Platform.Spi.DwordWidth);
        if (finalAddress != address)
        {
            throw CreateCycleFailure(OperationError.SpiCycleError, address, command,
                $"FADDR changed to 0x{finalAddress:X8} before the cycle command.");
        }
        registers.Write(X99Platform.Spi.HardwareControlRegister, X99Platform.Spi.WordWidth, command);

        var timer = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            uint status = registers.Read(X99Platform.Spi.HardwareStatusRegister, X99Platform.Spi.WordWidth);
            if ((status & X99Platform.Spi.CycleInProgress) == 0)
            {
                if ((status & X99Platform.Spi.AccessError) != 0)
                {
                    byte biosControl = registers.ReadBiosControl();
                    throw new IOException(OperationError.WriteProtected, new InvalidOperationException(
                        $"SPI access error: FADDR=0x{address:X8}, HSFS=0x{status:X4}, " +
                        $"HSFC=0x{command:X4}, {DescribeBiosControl(biosControl)}."));
                }
                if ((status & X99Platform.Spi.CycleError) != 0 || (status & X99Platform.Spi.CycleDone) == 0)
                {
                    byte biosControl = registers.ReadBiosControl();
                    throw new IOException(OperationError.SpiCycleError, new InvalidOperationException(
                        $"SPI hardware cycle failed: FADDR=0x{address:X8}, HSFS=0x{status:X4}, " +
                        $"HSFC=0x{command:X4}, {DescribeBiosControl(biosControl)}."));
                }
                return;
            }
            if (timer.Elapsed >= X99Platform.Spi.ReadCycleTimeout)
            {
                byte biosControl = registers.ReadBiosControl();
                throw new TimeoutException(OperationError.SpiTimeout, new TimeoutException(
                    $"SPI hardware cycle timed out: FADDR=0x{address:X8}, HSFS=0x{status:X4}, " +
                    $"HSFC=0x{command:X4}, {DescribeBiosControl(biosControl)}."));
            }
            Thread.SpinWait(64);
        }
    }

    private static IOException CreateCycleFailure(
        string message, uint address, uint command, string detail) =>
        new(message, new InvalidOperationException(
            $"SPI cycle preflight failed: FADDR=0x{address:X8}, HSFC=0x{command:X4}: {detail}"));

    /// <summary>Raw FRAP value and PR0-PR4 registers; no register is modified to read them.</summary>
    public sealed record SpiProtectionSnapshot(uint Permissions, uint[] ProtectedRanges, byte BiosControl);

}
