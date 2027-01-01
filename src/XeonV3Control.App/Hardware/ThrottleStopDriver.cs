using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using XeonV3Control.Core;

namespace XeonV3Control.App.Hardware;

/// <summary>Owns a unique service; never attaches to or reconfigures ThrottleStop's service.</summary>
internal sealed partial class ThrottleStopDriver : IX99SpiFlashAccess, ISpiDataWindowReader, ISmbusHostTransport, IDisposable
{
    private const uint ReadPhysicalMemoryIoctl = 0x80006498;
    private const uint WritePhysicalMemoryIoctl = 0x8000649C;
    private const uint ReadPciConfigIoctl = 0x800064A0;
    private const uint WritePciConfigIoctl = 0x800064A4;
    private const int DriverProtocolAddressBytes = sizeof(ulong);
    private const uint GenericReadAccess = 0x80000000;
    private const uint OpenExisting = 3;
    private const int PciBusShift = 0;
    private const int PciDeviceShift = 8;
    private const int PciFunctionShift = 16;
    private const int PciRegisterOffsetShift = 32;
    private const int BitsPerByte = 8;
    private const string SystemDriversDirectoryName = "drivers";
    private const string NativeDosDevicePathPrefix = @"\??\";

    private readonly string service = ApplicationIdentity.DriverServicePrefix + Guid.NewGuid().ToString("N");
    private readonly string directory;
    private static readonly byte[] EmptyIoctlOutput = [];

    private readonly object physicalIoSync = new();
    private readonly byte[] physicalReadAddress = new byte[DriverProtocolAddressBytes];
    private readonly byte[] physicalReadOutput = new byte[X99Platform.Spi.DwordWidth];
    private readonly byte[] physicalWriteInput = new byte[DriverProtocolAddressBytes + X99Platform.Spi.DwordWidth];
    private Action<string>? trace;
    private SafeFileHandle? device;
    private FileStream? lockedDriver;
    private KernelDriverService? driverService;
    private int disposed;
    private ulong spiBar;
    private bool spiDumpOnly = true;
    private uint biosRegionStart;
    private uint biosRegionEndExclusive;
    private bool engineFlashAllowed;
    private bool rs9B85BackupRequired;
    private uint engineRegionStart;
    private uint engineRegionEndExclusive;
    private uint pendingFlashAddress;
    private bool pendingFlashAddressValid;
    private ushort smbusIoBase;
    private bool smbusIoWindowValid;

    private ThrottleStopDriver()
    {
        directory = Path.Combine(Environment.SystemDirectory, SystemDriversDirectoryName, service);
    }

#if DESKTOP_APP
    internal static ThrottleStopDriver OpenForFirmwareFlash(CancellationToken cancellationToken,
        bool allowEngineFlash, bool plannedRs9Backup) =>
        OpenSpi(null, cancellationToken, dumpOnly: false, allowEngineFlash: allowEngineFlash,
            plannedRs9Backup: plannedRs9Backup);

    internal static bool IsMachinistRs9Host()
    {
        var (manufacturer, product) = ReadHostBaseboard();
        return X99Platform.IsMachinistRs9Board(manufacturer, product);
    }
#else
    internal static ThrottleStopDriver Open(Action<string>? diagnostic = null, CancellationToken cancellationToken = default) =>
        OpenSpi(diagnostic, cancellationToken, dumpOnly: false, allowEngineFlash: true);
#endif

    internal static ThrottleStopDriver OpenForSpiDump(CancellationToken cancellationToken) =>
        OpenSpi(null, cancellationToken, dumpOnly: true);

    private static ThrottleStopDriver OpenSpi(Action<string>? diagnostic, CancellationToken cancellationToken,
        bool dumpOnly, bool allowEngineFlash = false, bool plannedRs9Backup = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            throw new UnauthorizedAccessException(OperationError.AdministratorRequired);
        }
        if (!X86Base.IsSupported)
        {
            throw new NotSupportedException(OperationError.PlatformUnsupported)
            {
                Data = { ["SPI host check"] = "CPUID unavailable" }
            };
        }

        var vendor = X86Base.CpuId(X99Platform.CpuIdVendorLeaf, 0);
        var cpu = X86Base.CpuId(X99Platform.CpuIdVersionLeaf, 0);
        int model = ((cpu.Eax >> X99Platform.CpuBaseModelShift) & X99Platform.CpuNibbleMask) |
            ((cpu.Eax >> X99Platform.CpuExtendedModelShift) & X99Platform.CpuExtendedModelMask);
        int family = (cpu.Eax >> X99Platform.CpuBaseFamilyShift) & X99Platform.CpuNibbleMask;
        if (vendor.Ebx != X99Platform.IntelVendorEbx || vendor.Edx != X99Platform.IntelVendorEdx ||
            vendor.Ecx != X99Platform.IntelVendorEcx || family != X99Platform.IntelCpuFamily ||
            !X99Platform.IsSupportedCpuModel(model))
        {
            throw new NotSupportedException(OperationError.PlatformUnsupported)
            {
                Data =
                {
                    ["SPI host check"] = "CPU",
                    ["CPUID.0 EBX/EDX/ECX"] = $"{vendor.Ebx:X8}/{vendor.Edx:X8}/{vendor.Ecx:X8}",
                    ["CPUID.1 EAX"] = $"0x{cpu.Eax:X8}"
                }
            };
        }

        var driver = new ThrottleStopDriver
        {
            trace = diagnostic,
            spiDumpOnly = dumpOnly,
            engineFlashAllowed = allowEngineFlash
        };
        try
        {
            diagnostic?.Invoke("DRIVER_LOADING service=" + driver.service);
            driver.Load(cancellationToken);
            diagnostic?.Invoke("DRIVER_OPENED");

            uint id = driver.ReadLpc(X99Platform.LpcVendorDeviceRegister);
            diagnostic?.Invoke($"PCI.LPC=0x{id:X8}");
            bool supported = dumpOnly ? X99Platform.IsSpiDumpLpcDeviceId(id) : X99Platform.IsSupportedLpcDeviceId(id);
            if (!supported && !dumpOnly && !allowEngineFlash && plannedRs9Backup && id == X99Platform.B85LpcDeviceId8C50)
            {
                var (manufacturer, product) = ReadHostBaseboard();
                supported = X99Platform.IsMachinistRs9B85BiosFlash(id, manufacturer, product);
                driver.rs9B85BackupRequired = supported;
                driver.spiDumpOnly = true;
            }
            if (!supported)
            {
                throw new NotSupportedException(OperationError.PlatformUnsupported)
                {
                    Data =
                    {
                        ["SPI host check"] = "LPC",
                        ["CPUID.1 EAX"] = $"0x{cpu.Eax:X8}",
                        ["PCI 00:1F.0 vendor/device"] = $"{id & 0xFFFF:X4}:{id >> 16:X4}"
                    }
                };
            }

            uint rcba = driver.ReadLpc(X99Platform.LpcRcbaRegister);
            diagnostic?.Invoke($"RCBA=0x{rcba:X8}");
            if (rcba == uint.MaxValue || (rcba & X99Platform.RcbaEnableFlag) == 0 ||
                (rcba & X99Platform.RcbaAddressMask) == 0)
            {
                throw new IOException(OperationError.DescriptorUnavailable);
            }

            driver.spiBar = (rcba & X99Platform.RcbaAddressMask) + X99Platform.SpiBarOffsetFromRcba;
            uint biosRegion = driver.Read(X99Platform.Spi.BiosRegionRegister, X99Platform.Spi.DwordWidth);
            (driver.biosRegionStart, int biosLength) = X99SpiReader.DecodeBiosRegion(biosRegion);
            driver.biosRegionEndExclusive = checked(driver.biosRegionStart + (uint)biosLength);
            diagnostic?.Invoke($"SPI.BIOS=0x{driver.biosRegionStart:X8}-0x{driver.biosRegionEndExclusive:X8}");

            if (allowEngineFlash)
            {
                // Keep the Engine write window closed if FREG2 is unavailable. The Engine
                // flasher also validates the live descriptor before any destructive cycle.
                try
                {
                    uint engineRegion = driver.Read(
                        X99Platform.Spi.ManagementEngineRegionRegister, X99Platform.Spi.DwordWidth);
                    (driver.engineRegionStart, int engineLength) =
                        X99SpiReader.DecodeFlashRegion(FlashRegionKind.ME, engineRegion);
                    driver.engineRegionEndExclusive = checked(driver.engineRegionStart + (uint)engineLength);
                    diagnostic?.Invoke(
                        $"SPI.ENGINE=0x{driver.engineRegionStart:X8}-0x{driver.engineRegionEndExclusive:X8}");
                }
                catch (InvalidDataException error)
                {
                    driver.engineRegionStart = 0;
                    driver.engineRegionEndExclusive = 0;
                    diagnostic?.Invoke("SPI.ENGINE=unavailable " + error.Message);
                }
            }
            return driver;
        }
        catch
        {
            driver.Dispose();
            throw;
        }
    }

    private static (string? Manufacturer, string? Product) ReadHostBaseboard()
    {
        try
        {
            using RegistryKey? bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            return (bios?.GetValue("BaseBoardManufacturer") as string, bios?.GetValue("BaseBoardProduct") as string);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return default;
        }
    }

    internal void AllowRs9BiosFlashAfterBackup(VerifiedFirmwareDump backup)
    {
        if (!rs9B85BackupRequired) return;
        if (backup.Scope != FirmwareReadScope.FullSpi || !backup.Image.Regions.Any(region =>
                region.Kind == FlashRegionKind.BIOS && region.WithinImage &&
                region.Offset == biosRegionStart && region.Length == biosRegionEndExclusive - biosRegionStart))
            throw new InvalidDataException(OperationError.FlashLayoutMismatch);
        spiDumpOnly = false;
    }

    // Separate CPU-only session; do not depend on an accessible SPI descriptor.
    internal static ThrottleStopDriver OpenForVoltage(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException(OperationError.AdministratorRequired);
        ValidateVoltageCpu();
        var driver = new ThrottleStopDriver();
        try { driver.Load(token); return driver; }
        catch { driver.Dispose(); throw; }
    }

    // CPU + LPC/SMBus-only session for reading SPD EEPROMs. It never reads or writes
    // the SPI BAR and rejects boards without a Wellsburg/C610 host controller.
    internal static ThrottleStopDriver OpenForSmbus(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException(OperationError.AdministratorRequired);
        ValidateX99Cpu();
        var driver = new ThrottleStopDriver();
        try
        {
            driver.Load(token);
            uint lpc = driver.ReadLpc(X99Platform.LpcVendorDeviceRegister);
            if (!X99Platform.IsSupportedLpcDeviceId(lpc))
                throw new NotSupportedException(OperationError.PlatformUnsupported);
            uint smbusId = driver.ReadSmbusConfigDword(X99Platform.Smbus.VendorDeviceRegister);
            if (!X99Platform.Smbus.IsSupportedDeviceId(smbusId))
                throw new NotSupportedException(OperationError.SmbusUnavailable);
            uint bar = driver.ReadSmbusConfigDword(X99Platform.Smbus.IoBarRegister);
            if ((bar & X99Platform.Smbus.IoBarIoSpaceFlag) == 0)
                throw new InvalidDataException(OperationError.SmbusUnavailable);
            uint ioBase = bar & X99Platform.Smbus.IoBarBaseMask;
            if (ioBase == 0 || ioBase > X99Platform.Smbus.MaximumIoBase || (ioBase & 0x1Fu) != 0)
                throw new InvalidDataException(OperationError.SmbusUnavailable);
            byte hostConfig = driver.ReadSmbusConfigByte(X99Platform.Smbus.HostConfigRegister);
            if ((hostConfig & X99Platform.Smbus.HostConfigEnable) == 0)
                throw new InvalidDataException(OperationError.SmbusUnavailable);
            driver.smbusIoBase = checked((ushort)ioBase);
            driver.smbusIoWindowValid = true;
            return driver;
        }
        catch
        {
            driver.Dispose();
            throw;
        }
    }

    private static void ValidateX99Cpu()
    {
        if (!X86Base.IsSupported)
            throw new NotSupportedException(OperationError.PlatformUnsupported);
        var vendor = X86Base.CpuId(X99Platform.CpuIdVendorLeaf, 0);
        var cpu = X86Base.CpuId(X99Platform.CpuIdVersionLeaf, 0);
        int model = ((cpu.Eax >> X99Platform.CpuBaseModelShift) & X99Platform.CpuNibbleMask) |
            ((cpu.Eax >> X99Platform.CpuExtendedModelShift) & X99Platform.CpuExtendedModelMask);
        int family = (cpu.Eax >> X99Platform.CpuBaseFamilyShift) & X99Platform.CpuNibbleMask;
        if (vendor.Ebx != X99Platform.IntelVendorEbx || vendor.Edx != X99Platform.IntelVendorEdx ||
            vendor.Ecx != X99Platform.IntelVendorEcx || family != X99Platform.IntelCpuFamily ||
            !X99Platform.IsSupportedCpuModel(model))
        {
            throw new NotSupportedException(OperationError.PlatformUnsupported);
        }
    }

    internal static void ValidateVoltageCpu()
    {
        if (!X86Base.IsSupported) throw new NotSupportedException(OperationError.UndervoltPlatformUnsupported);
        var vendor = X86Base.CpuId(0, 0);
        var cpu = X86Base.CpuId(1, 0);
        // CPUID.1.ECX[31] (hypervisor present) is not a gate here: it is informational only.
        // The OC mailbox probe decides availability, because a hypervisor can be present while
        // the mailbox still answers. Whether the mailbox really answers is proven before the
        // first voltage write: idle/completion-code checks on every read, write-then-readback
        // comparison, OC Lock and non-adaptive-mode rejection. On the target PC the Hyper-V/VBS
        // hypervisor did intercept MSR 0x150, so a rejected probe while this bit is set is
        // reported with instructions to disable core isolation and the hypervisor.
        int model = ((cpu.Eax >> X99Platform.CpuBaseModelShift) & X99Platform.CpuNibbleMask) |
            ((cpu.Eax >> X99Platform.CpuExtendedModelShift) & X99Platform.CpuExtendedModelMask);
        if (((cpu.Eax >> X99Platform.CpuBaseFamilyShift) & X99Platform.CpuNibbleMask) == X99Platform.IntelCpuFamily &&
            model == X99Platform.BroadwellEModel)
            throw new NotSupportedException(OperationError.XeonV4Unsupported);
        if (vendor.Ebx != X99Platform.IntelVendorEbx || vendor.Edx != X99Platform.IntelVendorEdx ||
            vendor.Ecx != X99Platform.IntelVendorEcx || cpu.Eax != 0x306F2 ||
            (cpu.Edx & (1 << 5)) == 0)
            throw new NotSupportedException(OperationError.UndervoltPlatformUnsupported);
    }

    // CPUID.1.ECX[31]. Used only to explain a rejected OC mailbox probe, never to block by itself.
    internal static bool HypervisorPresent()
    {
        if (!X86Base.IsSupported) return false;
        return (X86Base.CpuId(1, 0).Ecx & int.MinValue) != 0;
    }

    internal ulong ReadVoltageMsr(uint index)
    {
        if (index is not (0xCE or 0xE7 or 0xE8 or 0x150 or 0x194 or 0x198 or 0x199 or 0x19C or 0x1A2 or 0x1AD or 0x1AE or 0x1AF or 0x1B1
            or 0x1FC or 0x601 or 0x606 or 0x610 or 0x611 or 0x613 or 0x614 or 0x620 or 0xA01 or 0x1B0))
            throw new ArgumentOutOfRangeException(nameof(index));
        byte[] input = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(input, index);
        return BinaryPrimitives.ReadUInt64LittleEndian(Ioctl(0x80006448, input, 8));
    }

    private const uint PortIoIoctl = 0x80006430;

    // The driver's port I/O entry takes the port in a two-byte input buffer.
    // For reads the output length selects the width; for writes the input
    // length does (5, 6 or 8 = one, two or four bytes plus the port).
    internal uint ReadPort(ushort port, int width)
    {
        if (width is not (1 or 2 or 4)) throw new ArgumentOutOfRangeException(nameof(width));
        byte[] input = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(input, port);
        byte[] output = Ioctl(PortIoIoctl, input, width);
        return width switch
        {
            1 => output[0],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(output),
            _ => BinaryPrimitives.ReadUInt32LittleEndian(output)
        };
    }

    internal void WritePort(ushort port, int width, uint value)
    {
        if (width is not (1 or 2 or 4)) throw new ArgumentOutOfRangeException(nameof(width));
        byte[] input = new byte[width == 1 ? 5 : width == 2 ? 6 : 8];
        BinaryPrimitives.WriteUInt16LittleEndian(input, port);
        if (width == 1) input[4] = (byte)value;
        else if (width == 2) BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(4), (ushort)value);
        else BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4), value);
        _ = Ioctl(PortIoIoctl, input, 0);
    }

    internal void WriteVoltageMailbox(ulong command)
    {
        // FVID queries and writes are limited to IA Core, CLR Cache and SA. 0x12 reads
        // the SVID VCCIN setpoint and 0x14 the FIVR parameters; both are IA Core only
        // read-only commands. 0x15 is allowed only with bit 0 set (keeps FIVR
        // faults/OVP/OCP enabled).
        uint domain = (uint)(command >> 40) & 7;
        uint op = (uint)(command >> 32) & 0xFF;
#if DESKTOP_APP
        if (op != 0x10)
            throw new InvalidOperationException(OperationError.RegisterDenied);
#endif
        if ((command & 0x7FFFF80000000000UL) != 0 || (command >> 63) != 1 ||
            domain is not (0 or 2 or 3) || op is not (0x10 or 0x11 or 0x12 or 0x14 or 0x15) ||
            ((op is 0x10 or 0x12 or 0x14) && (uint)command != 0) ||
            (op is 0x12 or 0x14 or 0x15 && domain != 0) ||
            (op == 0x15 && (uint)command != 1))
            throw new ArgumentOutOfRangeException(nameof(command));
        byte[] input = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(input, 0x150);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(4), command);
        _ = Ioctl(0x8000644C, input, 0);
    }

    private void Load(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BinaryIntegrityManifest manifest = ThrottleStopDriverAuthenticity.Manifest;
        RecoverStaleDriverArtifacts(manifest, trace, cancellationToken);
        Directory.CreateDirectory(directory);
        EnsurePlainDriverDirectory(directory);
        string path = Path.Combine(directory, manifest.FileName);

        using Stream resource = typeof(ThrottleStopDriver).Assembly.GetManifestResourceStream(
                ThrottleStopDriverAuthenticity.DriverResourceName)
            ?? throw new InvalidDataException(OperationError.IntegrityManifest);
        using var memory = new MemoryStream();
        resource.CopyTo(memory);
        byte[] bytes = memory.ToArray();
        ThrottleStopDriverAuthenticity.VerifyBytes(bytes);

        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(bytes);
            output.Flush(flushToDisk: true);
        }

        // Keep write/delete sharing denied through the entire kernel-service lifetime.
        lockedDriver = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        ThrottleStopDriverAuthenticity.VerifyLockedFile(lockedDriver, path);

        string serviceBinaryPath = NativeDosDevicePathPrefix + Path.GetFullPath(path);
        driverService = KernelDriverService.Create(service, serviceBinaryPath);
        driverService.Start(trace, cancellationToken);
        trace?.Invoke("DRIVER_FILE=" + path + " EXISTS=" + File.Exists(path));

        cancellationToken.ThrowIfCancellationRequested();
        device = Native.CreateFile(@"\\.\" + service, GenericReadAccess, 0, 0, OpenExisting, 0, 0);
        if (device.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    private uint ReadLpc(uint offset)
    {
        if (offset is not (X99Platform.LpcVendorDeviceRegister or X99Platform.LpcRcbaRegister))
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }
        return ReadLpcConfig(offset, X99Platform.Spi.DwordWidth);
    }

    public byte ReadBiosControl() => checked((byte)ReadLpcConfig(
        X99Platform.LpcBiosControlRegister, X99Platform.Spi.ByteWidth));

    public void SetBiosWriteEnable(bool enabled)
    {
        if (spiDumpOnly) throw new InvalidOperationException(OperationError.RegisterDenied);
        byte current = ReadBiosControl();
        byte desired = enabled
            ? (byte)(current | X99Platform.BiosWriteEnable)
            : (byte)(current & ~X99Platform.BiosWriteEnable);
        if (desired == current)
        {
            return;
        }

        // Capability boundary: only BIOS_CNTL.BIOSWE may be changed. BLE, SMM_BWP and all
        // other policy/state bits are preserved exactly as read from hardware.
        byte[] input = BuildPciConfigAddress(X99Platform.LpcBiosControlRegister, X99Platform.Spi.ByteWidth);
        input[DriverProtocolAddressBytes] = desired;
        _ = Ioctl(WritePciConfigIoctl, input, 0);
    }

    private uint ReadLpcConfig(uint offset, int width)
    {
        bool dwordRead = (offset == X99Platform.LpcVendorDeviceRegister ||
                          offset == X99Platform.LpcRcbaRegister) &&
                         width == X99Platform.Spi.DwordWidth;
        bool biosControlRead = offset == X99Platform.LpcBiosControlRegister &&
                               width == X99Platform.Spi.ByteWidth;
        bool allowed = dwordRead || biosControlRead;
        if (!allowed)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        byte[] input = BuildPciConfigAddress(offset, 0);
        byte[] data = Ioctl(ReadPciConfigIoctl, input, width);
        return width == X99Platform.Spi.ByteWidth
            ? data[0]
            : BinaryPrimitives.ReadUInt32LittleEndian(data);
    }

    private uint ReadSmbusConfigDword(uint offset)
    {
        if (offset is not (X99Platform.Smbus.VendorDeviceRegister or X99Platform.Smbus.IoBarRegister))
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }
        byte[] input = BuildPciConfigAddress(
            X99Platform.Smbus.BusNumber, X99Platform.Smbus.DeviceNumber,
            X99Platform.Smbus.FunctionNumber, offset, 0);
        byte[] data = Ioctl(ReadPciConfigIoctl, input, X99Platform.Spi.DwordWidth);
        return BinaryPrimitives.ReadUInt32LittleEndian(data);
    }

    private byte ReadSmbusConfigByte(uint offset)
    {
        if (offset != X99Platform.Smbus.HostConfigRegister)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }
        byte[] input = BuildPciConfigAddress(
            X99Platform.Smbus.BusNumber, X99Platform.Smbus.DeviceNumber,
            X99Platform.Smbus.FunctionNumber, offset, 0);
        byte[] data = Ioctl(ReadPciConfigIoctl, input, X99Platform.Spi.ByteWidth);
        return data[0];
    }

    private void EnsureSmbusIoPort(ushort port)
    {
        if (!smbusIoWindowValid || port < smbusIoBase ||
            (uint)(port - smbusIoBase) >= (uint)X99Platform.Smbus.RegisterWindowBytes)
        {
            throw new InvalidOperationException(OperationError.RegisterDenied);
        }
    }

    uint ISmbusHostTransport.ReadControllerConfigDword(uint offset) =>
        offset is X99Platform.Smbus.VendorDeviceRegister or X99Platform.Smbus.IoBarRegister
            ? ReadSmbusConfigDword(offset)
            : throw new ArgumentOutOfRangeException(nameof(offset));

    byte ISmbusHostTransport.ReadControllerConfigByte(uint offset) =>
        offset == X99Platform.Smbus.HostConfigRegister
            ? ReadSmbusConfigByte(offset)
            : throw new ArgumentOutOfRangeException(nameof(offset));

    byte ISmbusHostTransport.ReadIoByte(ushort port)
    {
        EnsureSmbusIoPort(port);
        return checked((byte)ReadPort(port, X99Platform.Spi.ByteWidth));
    }

    void ISmbusHostTransport.WriteIoByte(ushort port, byte value)
    {
        EnsureSmbusIoPort(port);
        WritePort(port, X99Platform.Spi.ByteWidth, value);
    }

    private static byte[] BuildPciConfigAddress(uint offset, int trailingBytes) =>
        BuildPciConfigAddress(
            X99Platform.LpcBusNumber,
            X99Platform.LpcDeviceNumber,
            X99Platform.LpcFunctionNumber,
            offset,
            trailingBytes);

    private static byte[] BuildPciConfigAddress(byte bus, byte deviceNumber, byte functionNumber, uint offset, int trailingBytes)
    {
        byte[] input = new byte[DriverProtocolAddressBytes + trailingBytes];
        BinaryPrimitives.WriteUInt64LittleEndian(input,
            ((ulong)offset << PciRegisterOffsetShift) |
            ((ulong)functionNumber << PciFunctionShift) |
            ((ulong)deviceNumber << PciDeviceShift) |
            ((ulong)bus << PciBusShift));
        return input;
    }

    public uint Read(int offset, int width)
    {
        bool flashRegionRegister = offset >= X99Platform.Spi.FirstFlashRegionRegister &&
            offset <= X99Platform.Spi.LastFlashRegionRegister &&
            (offset - X99Platform.Spi.FirstFlashRegionRegister) % X99Platform.Spi.FlashRegionRegisterStride == 0;
        bool protectedRangeRegister = offset >= X99Platform.Spi.ProtectedRange0Register &&
            offset <= X99Platform.Spi.ProtectedRange4Register &&
            (offset - X99Platform.Spi.ProtectedRange0Register) % X99Platform.Spi.ProtectedRangeRegisterStride == 0;
        bool allowed = (offset == X99Platform.Spi.HardwareStatusRegister && width == X99Platform.Spi.WordWidth) ||
            (offset == X99Platform.Spi.FlashAddressRegister && width == X99Platform.Spi.DwordWidth) ||
            (offset == X99Platform.Spi.FlashRegionAccessPermissionsRegister && width == X99Platform.Spi.DwordWidth) ||
            ((flashRegionRegister || protectedRangeRegister) && width == X99Platform.Spi.DwordWidth) ||
            (offset >= X99Platform.Spi.FlashData0Register && offset <= X99Platform.Spi.FlashDataLastRegister &&
             offset % X99Platform.Spi.DwordWidth == 0 && width == X99Platform.Spi.DwordWidth);
        if (!allowed || spiBar == 0)
        {
            throw new InvalidOperationException(OperationError.RegisterDenied);
        }

        lock (physicalIoSync)
        {
            return ReadPhysicalMemoryLocked(spiBar + (uint)offset, width);
        }
    }

    public void ReadDataWindow(Span<byte> destination)
    {
        if (destination.Length != X99Platform.Spi.TransferBytes || spiBar == 0)
        {
            throw new InvalidOperationException(OperationError.RegisterDenied);
        }

        // FDATA0..FDATA15 are 32-bit MMIO registers. Keep every hardware access at the
        // documented DWORD width; wider physical reads can return repeatable but invalid
        // data on Wellsburg. Reuse the driver buffers to avoid per-register allocations.
        lock (physicalIoSync)
        {
            for (int offset = 0; offset < destination.Length; offset += X99Platform.Spi.DwordWidth)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(
                    destination.Slice(offset, X99Platform.Spi.DwordWidth),
                    ReadPhysicalMemoryLocked(
                        spiBar + X99Platform.Spi.FlashData0Register + checked((uint)offset),
                        X99Platform.Spi.DwordWidth));
            }
        }
    }

    private uint ReadPhysicalMemoryLocked(ulong address, int width)
    {
        if (width is not (X99Platform.Spi.WordWidth or X99Platform.Spi.DwordWidth))
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(physicalReadAddress, address);
        IoctlInto(ReadPhysicalMemoryIoctl, physicalReadAddress, physicalReadOutput, width);
        return width == X99Platform.Spi.WordWidth
            ? BinaryPrimitives.ReadUInt16LittleEndian(physicalReadOutput)
            : BinaryPrimitives.ReadUInt32LittleEndian(physicalReadOutput);
    }

    // Reads an arbitrary physical DWORD (S3 stage page, ACPI NVS and similar).
    internal uint ReadPhysicalDword(ulong address)
    {
        lock (physicalIoSync)
        {
            return ReadPhysicalMemoryLocked(address, X99Platform.Spi.DwordWidth);
        }
    }

    public void Write(int offset, int width, uint value)
    {
        lock (physicalIoSync)
        {
            bool allowed = X99Platform.Spi.AllowsReadCycleWrite(offset, width, value, pendingFlashAddressValid) ||
                (!spiDumpOnly && AllowsProgramOrEraseRegisterWrite(offset, width, value));
            if (!allowed || spiBar == 0) throw new InvalidOperationException(OperationError.RegisterDenied);

            BinaryPrimitives.WriteUInt64LittleEndian(physicalWriteInput, spiBar + (uint)offset);
            for (int n = 0; n < width; n++)
            {
                physicalWriteInput[DriverProtocolAddressBytes + n] = (byte)(value >> (n * BitsPerByte));
            }
            IoctlInto(
                WritePhysicalMemoryIoctl,
                physicalWriteInput,
                DriverProtocolAddressBytes + width,
                EmptyIoctlOutput,
                0);
            if (offset == X99Platform.Spi.FlashAddressRegister)
            {
                pendingFlashAddress = value;
                pendingFlashAddressValid = true;
            }
            else if (offset == X99Platform.Spi.HardwareControlRegister)
            {
                pendingFlashAddressValid = false;
            }
        }
    }

    private bool AllowsProgramOrEraseRegisterWrite(int offset, int width, uint value) =>
        (offset == X99Platform.Spi.HardwareControlRegister && width == X99Platform.Spi.WordWidth &&
         ((value == X99Platform.Spi.ProgramCycleCommand && IsPendingPermittedWrite(X99Platform.Spi.TransferBytes)) ||
          (value == X99Platform.Spi.Erase4KCycleCommand && IsPendingPermittedErase()))) ||
        (offset >= X99Platform.Spi.FlashData0Register && offset <= X99Platform.Spi.FlashDataLastRegister &&
         offset % X99Platform.Spi.DwordWidth == 0 && width == X99Platform.Spi.DwordWidth);

    private bool IsPendingPermittedWrite(int bytes)
    {
        if (bytes <= 0 || !pendingFlashAddressValid)
        {
            return false;
        }

        uint length = checked((uint)bytes);
        return AddressWithinWindow(pendingFlashAddress, length, biosRegionStart, biosRegionEndExclusive) ||
            (engineFlashAllowed && AddressWithinWindow(pendingFlashAddress, length, engineRegionStart, engineRegionEndExclusive));
    }

    private static bool AddressWithinWindow(uint address, uint length, uint start, uint endExclusive) =>
        endExclusive > start &&
        endExclusive - start >= length &&
        address >= start &&
        address <= endExclusive - length;

    private bool IsPendingPermittedErase() =>
        IsPendingPermittedWrite(4096) && (pendingFlashAddress & 0xFFFu) == 0;

    private byte[] Ioctl(uint code, byte[] input, int outputSize)
    {
        byte[] output = new byte[outputSize];
        IoctlInto(code, input, output, outputSize);
        return output;
    }

    private void IoctlInto(uint code, byte[] input, byte[] output, int outputSize)
    {
        IoctlInto(code, input, input.Length, output, outputSize);
    }

    private void IoctlInto(uint code, byte[] input, int inputSize, byte[] output, int outputSize)
    {
        if (inputSize < 0 || inputSize > input.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(inputSize));
        }
        if (outputSize < 0 || outputSize > output.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(outputSize));
        }

        if (!Native.DeviceIoControl(device!, code, input, (uint)inputSize, output,
                (uint)outputSize, out uint returned, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        if (returned != outputSize)
        {
            throw new IOException(OperationError.DriverResponse);
        }
    }

    private static void RecoverStaleDriverArtifacts(
        BinaryIntegrityManifest manifest,
        Action<string>? trace,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string root = Path.Combine(Environment.SystemDirectory, SystemDriversDirectoryName);
        if (!Directory.Exists(root))
        {
            return;
        }

        string[] staleDirectories;
        try
        {
            staleDirectories = Directory.GetDirectories(root, ApplicationIdentity.DriverServicePrefix + "*");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AppLog.Error(error);
            return;
        }

        foreach (string staleDirectory in staleDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string serviceName = Path.GetFileName(staleDirectory);
            if (!IsOwnedServiceName(serviceName))
            {
                continue;
            }

            string expectedFile = Path.Combine(staleDirectory, manifest.FileName);
            string expectedBinaryPath = NativeDosDevicePathPrefix + Path.GetFullPath(expectedFile);
            try
            {
                StaleDriverServiceCleanupResult cleanup = KernelDriverService.CleanupStale(
                    serviceName,
                    expectedBinaryPath,
                    trace,
                    cancellationToken);
                if (cleanup == StaleDriverServiceCleanupResult.OwnershipMismatch)
                {
                    continue;
                }
                TryDeleteOwnedDriverDirectory(staleDirectory, expectedFile, trace);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                trace?.Invoke("STALE_DRIVER_CLEANUP_FAILED name=" + serviceName + " error=" + error.GetType().Name);
                AppLog.Error(error);
            }
        }
    }

    private static bool IsOwnedServiceName(string serviceName)
    {
        if (!serviceName.StartsWith(ApplicationIdentity.DriverServicePrefix, StringComparison.Ordinal))
        {
            return false;
        }
        ReadOnlySpan<char> suffix = serviceName.AsSpan(ApplicationIdentity.DriverServicePrefix.Length);
        return Guid.TryParseExact(suffix, "N", out _);
    }

    private static void TryDeleteOwnedDriverDirectory(string directory, string expectedFile, Action<string>? trace)
    {
        string[] entries;
        try
        {
            var directoryInfo = new DirectoryInfo(directory);
            directoryInfo.Refresh();
            if (!directoryInfo.Exists)
            {
                return;
            }
            if ((directoryInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                trace?.Invoke("STALE_DRIVER_DIRECTORY_SKIPPED name=" + directoryInfo.Name + " reason=reparse-point");
                return;
            }
            entries = Directory.GetFileSystemEntries(directory);
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        if (entries.Length > 1 ||
            (entries.Length == 1 && !string.Equals(
                Path.GetFullPath(entries[0]),
                Path.GetFullPath(expectedFile),
                StringComparison.OrdinalIgnoreCase)))
        {
            trace?.Invoke("STALE_DRIVER_DIRECTORY_SKIPPED name=" + Path.GetFileName(directory) + " reason=unexpected-content");
            return;
        }

        try
        {
            if (File.Exists(expectedFile))
            {
                if ((File.GetAttributes(expectedFile) & FileAttributes.ReparsePoint) != 0)
                {
                    trace?.Invoke("STALE_DRIVER_DIRECTORY_SKIPPED name=" + Path.GetFileName(directory) + " reason=file-reparse-point");
                    return;
                }
                File.Delete(expectedFile);
            }
            Directory.Delete(directory);
            trace?.Invoke("STALE_DRIVER_DIRECTORY_REMOVED name=" + Path.GetFileName(directory));
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (FileNotFoundException)
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory);
            }
        }
    }

    private static void EnsurePlainDriverDirectory(string path)
    {
        var directoryInfo = new DirectoryInfo(path);
        directoryInfo.Refresh();
        if (!directoryInfo.Exists || (directoryInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new System.Security.SecurityException(OperationError.DriverService);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        device?.Dispose();
        device = null;

        bool serviceRemoved = driverService is null;
        if (driverService is not null)
        {
            try
            {
                driverService.StopAndDelete(trace);
                serviceRemoved = true;
            }
            catch (Exception error)
            {
                AppLog.Error(error);
            }
            finally
            {
                driverService.Dispose();
                driverService = null;
            }
        }

        lockedDriver?.Dispose();
        lockedDriver = null;

        // A failed SCM cleanup deliberately leaves the verified binary in place so no live service points at a deleted file.
        if (!serviceRemoved)
        {
            return;
        }

        try
        {
            string path = Path.Combine(directory, ThrottleStopDriverAuthenticity.Manifest.FileName);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AppLog.Error(error);
        }
    }

    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFile(string name, uint access, uint share,
            nint security, uint disposition, uint flags, nint template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input,
            uint inputSize, byte[] output, uint outputSize, out uint returned, nint overlapped);
    }
}
