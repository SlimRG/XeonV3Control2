using System.Diagnostics;

namespace XeonV3Control.Core;

/// <summary>Byte-level access restricted to the X99 SMBus host controller and its I/O window.</summary>
public interface ISmbusHostTransport
{
    uint ReadControllerConfigDword(uint offset);
    byte ReadControllerConfigByte(uint offset);
    byte ReadIoByte(ushort port);
    void WriteIoByte(ushort port, byte value);
}

public enum SmbusSpdError
{
    None,
    NoDevice,
    Busy,
    Timeout,
    DeviceError,
    BusError,
    Failed,
    UnsupportedSpd,
    InvalidSpd
}

/// <summary>Result of reading one SPD EEPROM address.</summary>
public sealed record SmbusSpdResult(byte Address, bool Success, SpdModule? Module,
    SmbusSpdError Error = SmbusSpdError.None, byte[]? RawSpd = null);

public sealed record SmbusSpdReport(ushort IoBase, IReadOnlyList<SmbusSpdResult> Modules);

/// <summary>
/// Reads DDR3/DDR4 SPD EEPROMs through the Wellsburg/C610 SMBus host controller at
/// PCI 0:31.3. SPD EEPROM data is only ever read with SMBus Read Byte Data from
/// addresses 0x50..0x57. DDR4's second 256-byte page is selected with the standard
/// EE1004 Send Byte command to selector addresses 0x36/0x37; no SPD data address is
/// written. All waits are bounded and a stalled transaction is aborted.
/// </summary>
public static class SmbusSpdReader
{
    private const byte StatusHostBusy = 1 << 0;
    private const byte StatusIntr = 1 << 1;
    private const byte StatusDevErr = 1 << 2;
    private const byte StatusBusErr = 1 << 3;
    private const byte StatusFailed = 1 << 4;
    private const byte StatusByteDone = 1 << 7;
    private const byte StatusErrorMask = StatusFailed | StatusBusErr | StatusDevErr;
    private const byte StatusClearMask = StatusByteDone | StatusErrorMask | StatusIntr;

    private const int RegisterStatus = 0;
    private const int RegisterControl = 2;
    private const int RegisterCommand = 3;
    private const int RegisterAddress = 4;
    private const int RegisterData0 = 5;

    private const byte ControlKill = 1 << 1;
    private const byte ControlStart = 1 << 6;
    private const byte CommandSendByte = 0x04;
    private const byte CommandByteData = 0x08;
    private const byte Ddr3SpdKey = 0x0B;
    private const byte Ddr4SpdKey = 0x0C;
    private static readonly TimeSpan DefaultTransactionTimeout = TimeSpan.FromMilliseconds(250);

    public static SmbusSpdReport ReadAll(ISmbusHostTransport transport, CancellationToken token = default,
        TimeSpan? transactionTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        token.ThrowIfCancellationRequested();
        TimeSpan timeout = transactionTimeout ?? DefaultTransactionTimeout;
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionTimeout));
        }
        ushort ioBase = ResolveController(transport);
        var results = new List<SmbusSpdResult>(X99Platform.Smbus.LastSpdAddress - X99Platform.Smbus.FirstSpdAddress + 1);
        for (int address = X99Platform.Smbus.FirstSpdAddress; address <= X99Platform.Smbus.LastSpdAddress; address++)
        {
            token.ThrowIfCancellationRequested();
            results.Add(ReadModule(transport, ioBase, checked((byte)address), timeout, token));
        }
        return new(ioBase, results);
    }

    private static ushort ResolveController(ISmbusHostTransport transport)
    {
        uint vendorDeviceId = transport.ReadControllerConfigDword(X99Platform.Smbus.VendorDeviceRegister);
        if (!X99Platform.Smbus.IsSupportedDeviceId(vendorDeviceId))
        {
            throw new InvalidDataException(OperationError.SmbusUnavailable);
        }
        uint bar = transport.ReadControllerConfigDword(X99Platform.Smbus.IoBarRegister);
        if ((bar & X99Platform.Smbus.IoBarIoSpaceFlag) == 0)
        {
            throw new InvalidDataException(OperationError.SmbusUnavailable);
        }
        uint ioBase = bar & X99Platform.Smbus.IoBarBaseMask;
        if (ioBase == 0 || ioBase > X99Platform.Smbus.MaximumIoBase || (ioBase & 0x1Fu) != 0)
        {
            throw new InvalidDataException(OperationError.SmbusUnavailable);
        }
        byte hostConfig = transport.ReadControllerConfigByte(X99Platform.Smbus.HostConfigRegister);
        if ((hostConfig & X99Platform.Smbus.HostConfigEnable) == 0)
        {
            throw new InvalidDataException(OperationError.SmbusUnavailable);
        }
        return checked((ushort)ioBase);
    }

    private static SmbusSpdResult ReadModule(ISmbusHostTransport transport, ushort ioBase, byte address,
        TimeSpan timeout, CancellationToken token)
    {
        try
        {
            byte spdKey = ReadByteData(transport, ioBase, address, 2, timeout, token);
            int length = spdKey switch
            {
                Ddr3SpdKey => X99Platform.Smbus.Ddr3SpdBytes,
                Ddr4SpdKey => X99Platform.Smbus.Ddr4SpdBytes,
                _ => 0
            };
            if (length == 0)
            {
                return new(address, false, null, SmbusSpdError.UnsupportedSpd);
            }
            byte[] raw = new byte[length];
            raw[2] = spdKey;
            if (spdKey == Ddr4SpdKey)
            {
                ReadDdr4Pages(transport, ioBase, address, raw, spdKey, timeout, token);
            }
            else
            {
                for (int offset = 0; offset < length; offset++)
                {
                    token.ThrowIfCancellationRequested();
                    raw[offset] = offset == 2
                        ? spdKey
                        : ReadByteData(transport, ioBase, address, checked((byte)offset), timeout, token);
                }
            }
            SpdModule? module = SpdParser.Parse(raw, token);
            return module is null
                ? new(address, false, null, SmbusSpdError.InvalidSpd, raw)
                : new(address, true, module, SmbusSpdError.None, raw);
        }
        catch (SmbusTransactionException error)
        {
            return new(address, false, null, error.Error);
        }
    }

    private static void ReadDdr4Pages(ISmbusHostTransport transport, ushort ioBase, byte address,
        byte[] raw, byte spdKey, TimeSpan timeout, CancellationToken token)
    {
        // Byte 2 was probed on page 0, which is the EE1004 power-on default and is
        // restored after every read, so page 0 remains active here.
        for (int offset = 0; offset < X99Platform.Smbus.Ddr4PageBytes; offset++)
        {
            token.ThrowIfCancellationRequested();
            raw[offset] = offset == 2
                ? spdKey
                : ReadByteData(transport, ioBase, address, checked((byte)offset), timeout, token);
        }

        bool pageOneSelected = false;
        Exception? pending = null;
        try
        {
            SelectDdr4Page(transport, ioBase, 1, timeout, token);
            pageOneSelected = true;
            for (int offset = 0; offset < X99Platform.Smbus.Ddr4PageBytes; offset++)
            {
                token.ThrowIfCancellationRequested();
                raw[X99Platform.Smbus.Ddr4PageBytes + offset] =
                    ReadByteData(transport, ioBase, address, checked((byte)offset), timeout, token);
            }
        }
        catch (Exception error) when (error is SmbusTransactionException or OperationCanceledException)
        {
            pending = error;
            throw;
        }
        finally
        {
            if (pageOneSelected)
            {
                try
                {
                    SelectDdr4Page(transport, ioBase, 0, timeout, CancellationToken.None);
                }
                catch (SmbusTransactionException) when (pending is not null)
                {
                    // Preserve the module's primary failure or cancellation.
                }
            }
        }
    }

    private static void SelectDdr4Page(ISmbusHostTransport transport, ushort ioBase, int page,
        TimeSpan timeout, CancellationToken token)
    {
        if (page < 0 || page >= X99Platform.Smbus.Ddr4PageSelectCount)
        {
            throw new ArgumentOutOfRangeException(nameof(page));
        }
        byte device = checked((byte)(X99Platform.Smbus.FirstDdr4PageSelectAddress + page));
        // EE1004 page selector: SMBus Send Byte with an ignored data byte. The
        // address is the page-selector (0x36/0x37), never an SPD EEPROM address.
        StartTransaction(transport, ioBase, (byte)(device << 1), 0, CommandSendByte, timeout, token);
    }

    private static byte ReadByteData(ISmbusHostTransport transport, ushort ioBase, byte address, byte command,
        TimeSpan timeout, CancellationToken token)
    {
        // Standard SMBus Read Byte Data: controller sends the command (EEPROM offset)
        // and reads one byte. The R/W bit is always 1, so no write transaction is issued.
        StartTransaction(transport, ioBase, (byte)((address << 1) | 1), command, CommandByteData, timeout, token);
        return transport.ReadIoByte(checked((ushort)(ioBase + RegisterData0)));
    }

    private static void StartTransaction(ISmbusHostTransport transport, ushort ioBase, byte hstAdd,
        byte command, byte protocol, TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte status = transport.ReadIoByte(checked((ushort)(ioBase + RegisterStatus)));
        if ((status & StatusHostBusy) != 0)
        {
            throw new SmbusTransactionException(SmbusSpdError.Busy);
        }
        byte stale = (byte)(status & StatusClearMask);
        if (stale != 0)
        {
            transport.WriteIoByte(checked((ushort)(ioBase + RegisterStatus)), stale);
        }
        transport.WriteIoByte(checked((ushort)(ioBase + RegisterCommand)), command);
        transport.WriteIoByte(checked((ushort)(ioBase + RegisterAddress)), hstAdd);
        transport.WriteIoByte(checked((ushort)(ioBase + RegisterControl)), (byte)(protocol | ControlStart));
        WaitForCompletion(transport, ioBase, timeout, token);
    }

    private static void WaitForCompletion(ISmbusHostTransport transport, ushort ioBase, TimeSpan timeout,
        CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        int spins = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            byte status = transport.ReadIoByte(checked((ushort)(ioBase + RegisterStatus)));
            if ((status & StatusHostBusy) == 0)
            {
                if ((status & StatusErrorMask) != 0)
                {
                    ClearStatus(transport, ioBase, status);
                    throw new SmbusTransactionException(ErrorFor(status));
                }
                if ((status & StatusIntr) != 0)
                {
                    ClearStatus(transport, ioBase, status);
                    return;
                }
            }
            if (Stopwatch.GetElapsedTime(start) >= timeout)
            {
                AbortTransaction(transport, ioBase);
                throw new SmbusTransactionException(SmbusSpdError.Timeout);
            }
            if (++spins < 32)
            {
                Thread.SpinWait(20);
            }
            else
            {
                Thread.Sleep(0);
            }
        }
    }

    private static SmbusSpdError ErrorFor(byte status) =>
        (status & StatusFailed) != 0 ? SmbusSpdError.Failed :
        (status & StatusDevErr) != 0 ? SmbusSpdError.NoDevice :
        SmbusSpdError.BusError;

    private static void ClearStatus(ISmbusHostTransport transport, ushort ioBase, byte status)
    {
        byte flags = (byte)(status & StatusClearMask);
        if (flags != 0)
        {
            transport.WriteIoByte(checked((ushort)(ioBase + RegisterStatus)), flags);
        }
    }

    private static void AbortTransaction(ISmbusHostTransport transport, ushort ioBase)
    {
        try
        {
            transport.WriteIoByte(checked((ushort)(ioBase + RegisterControl)), ControlKill);
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(20))
            {
                byte status = transport.ReadIoByte(checked((ushort)(ioBase + RegisterStatus)));
                if ((status & StatusHostBusy) == 0)
                {
                    break;
                }
                Thread.SpinWait(20);
            }
            transport.WriteIoByte(checked((ushort)(ioBase + RegisterControl)), 0);
            byte final = transport.ReadIoByte(checked((ushort)(ioBase + RegisterStatus)));
            ClearStatus(transport, ioBase, final);
        }
        catch (Exception)
        {
            // Preserve the original timeout; cleanup is best-effort and bounded.
        }
    }

    private sealed class SmbusTransactionException(SmbusSpdError error) : Exception(error.ToString())
    {
        internal SmbusSpdError Error { get; } = error;
    }
}
