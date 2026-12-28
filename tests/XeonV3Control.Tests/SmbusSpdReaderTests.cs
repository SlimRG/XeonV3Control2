using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class SmbusSpdReaderTests
{
    private const ushort ControllerBase = 0x4000;

    [TestMethod]
    public void ReadAllReadsDdr3AndDdr4OverOnlyReadTransactions()
    {
        var transport = new FakeSmbusTransport();
        transport.Eeproms[0x50] = BuildDdr3();
        transport.Eeproms[0x51] = BuildDdr4();

        SmbusSpdReport report = SmbusSpdReader.ReadAll(transport);

        Assert.AreEqual(ControllerBase, report.IoBase);
        Assert.AreEqual(8, report.Modules.Count);
        SmbusSpdResult ddr3 = report.Modules.Single(module => module.Address == 0x50);
        SmbusSpdResult ddr4 = report.Modules.Single(module => module.Address == 0x51);
        Assert.IsTrue(ddr3.Success);
        Assert.IsTrue(ddr4.Success);
        Assert.AreEqual("DDR3", ddr3.Module!.Standard);
        Assert.AreEqual("M393B2G70DB0-YK0", ddr3.Module.PartNumber);
        Assert.AreEqual("DDR4", ddr4.Module!.Standard);
        Assert.AreEqual("M386A8K40BM1-CPB", ddr4.Module.PartNumber);
        Assert.AreEqual(256, ddr3.RawSpd!.Length);
        Assert.AreEqual(512, ddr4.RawSpd!.Length);
        Assert.AreEqual(256 + 512, transport.Reads.Count);
        byte[] readAddresses = transport.HstAddValues.Where(value => (value & 1) == 1).ToArray();
        byte[] writeAddresses = transport.HstAddValues.Where(value => (value & 1) == 0).ToArray();
        Assert.AreEqual(256 + 512 + 6, readAddresses.Length);
        Assert.IsTrue(readAddresses.All(value => (value >> 1) is >= 0x50 and <= 0x57));
        CollectionAssert.AreEqual(new byte[] { 0x6E, 0x6C }, writeAddresses);
        Assert.AreEqual(2, transport.PageSelects.Count);
        Assert.AreEqual((0x37, 0), transport.PageSelects[0]);
        Assert.AreEqual((0x36, 0), transport.PageSelects[1]);
        Assert.IsTrue(report.Modules.Where(module => module.Address > 0x51)
            .All(module => !module.Success && module.Error == SmbusSpdError.NoDevice));
    }

    [TestMethod]
    public void ReadAllReportsBusyWithoutTouchingTheBus()
    {
        var transport = new FakeSmbusTransport { Mode = FakeMode.Busy };

        SmbusSpdReport report = SmbusSpdReader.ReadAll(transport);

        Assert.AreEqual(8, report.Modules.Count);
        Assert.IsTrue(report.Modules.All(module => !module.Success && module.Error == SmbusSpdError.Busy));
        Assert.AreEqual(0, transport.HstAddValues.Count);
    }

    [TestMethod]
    public void ReadAllTimesOutAndAbortsEveryBoundedTransaction()
    {
        var transport = new FakeSmbusTransport { Mode = FakeMode.Timeout };

        SmbusSpdReport report = SmbusSpdReader.ReadAll(transport,
            transactionTimeout: TimeSpan.Zero);

        Assert.AreEqual(8, report.Modules.Count);
        Assert.IsTrue(report.Modules.All(module => !module.Success && module.Error == SmbusSpdError.Timeout));
        Assert.AreEqual(8, transport.KillWrites);
        Assert.IsTrue(transport.HstAddValues.All(value => (value & 1) == 1));
        Assert.IsTrue(transport.HstAddValues.All(value => (value >> 1) is >= 0x50 and <= 0x57));
        Assert.AreEqual(0, transport.PageSelects.Count);
    }

    [TestMethod]
    public void ReadAllMapsControllerErrorBitsWithoutRetrying()
    {
        (FakeMode Mode, SmbusSpdError Expected)[] cases =
        [
            (FakeMode.DeviceError, SmbusSpdError.NoDevice),
            (FakeMode.BusError, SmbusSpdError.BusError),
            (FakeMode.Failed, SmbusSpdError.Failed)
        ];
        foreach ((FakeMode mode, SmbusSpdError expected) in cases)
        {
            var transport = new FakeSmbusTransport { Mode = mode };
            SmbusSpdReport report = SmbusSpdReader.ReadAll(transport);
            Assert.AreEqual(8, report.Modules.Count);
            Assert.IsTrue(report.Modules.All(module => !module.Success && module.Error == expected),
                $"Unexpected result for {mode}.");
            Assert.AreEqual(8, transport.HstAddValues.Count, $"Unexpected retry count for {mode}.");
        }
    }

    [TestMethod]
    public void ReadAllRejectsAnUnsupportedSpdType()
    {
        var transport = new FakeSmbusTransport();
        byte[] unsupported = new byte[256];
        unsupported[2] = 0xAA;
        transport.Eeproms[0x50] = unsupported;

        SmbusSpdReport report = SmbusSpdReader.ReadAll(transport);

        SmbusSpdResult result = report.Modules.Single(module => module.Address == 0x50);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(SmbusSpdError.UnsupportedSpd, result.Error);
        Assert.AreEqual(1, transport.Reads.Count);
    }

    [TestMethod]
    public void ReadAllRejectsInvalidControllerConfiguration()
    {
        (FakeSmbusTransport Transport, string Name)[] cases =
        [
            (new FakeSmbusTransport { VendorDeviceId = 0x12348086 }, "device id"),
            (new FakeSmbusTransport { Bar = 0x4000 }, "non-I/O BAR"),
            (new FakeSmbusTransport { Bar = 0x0001 }, "zero I/O base"),
            (new FakeSmbusTransport { Bar = 0x10001 }, "BAR outside I/O space"),
            (new FakeSmbusTransport { HostConfig = 0x00 }, "host disabled")
        ];
        foreach ((FakeSmbusTransport transport, string name) in cases)
        {
            InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(
                () => SmbusSpdReader.ReadAll(transport), name);
            Assert.AreEqual(OperationError.SmbusUnavailable, error.Message, name);
            Assert.AreEqual(0, transport.HstAddValues.Count, name);
        }
    }

    [TestMethod]
    public void ReadAllHonorsCancellationBeforeStarting()
    {
        var transport = new FakeSmbusTransport();
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            SmbusSpdReader.ReadAll(transport, new CancellationToken(canceled: true)));
        Assert.AreEqual(0, transport.HstAddValues.Count);
    }

    private static byte[] BuildDdr3()
    {
        byte[] spd = new byte[256];
        spd[2] = 0x0B;
        spd[3] = 0x02;
        spd[4] = 0x02;
        spd[7] = 0x08;
        spd[8] = 0x03;
        spd[12] = 10;
        spd[16] = 130;
        spd[18] = 130;
        spd[20] = 130;
        spd[21] = 0x32;
        spd[22] = 0x40;
        spd[23] = 0x80;
        spd[24] = 0x00;
        spd[25] = 0x01;
        spd[118] = 0xCE;
        spd[149] = 0xAD;
        "M393B2G70DB0-YK0"u8.CopyTo(spd.AsSpan(128));
        return spd;
    }

    private static byte[] BuildDdr4()
    {
        byte[] spd = new byte[512];
        spd[2] = 0x0C;
        spd[3] = 0x02;
        spd[4] = 0x04;
        spd[12] = 0x08;
        spd[13] = 0x03;
        spd[18] = 10;
        spd[24] = 150;
        spd[25] = 150;
        spd[26] = 150;
        spd[27] = 0x32;
        spd[28] = 0x40;
        spd[29] = 0x80;
        spd[30] = 0x00;
        spd[31] = 0x01;
        spd[321] = 0xCE;
        spd[351] = 0xAD;
        "M386A8K40BM1-CPB"u8.CopyTo(spd.AsSpan(329));
        return spd;
    }

    private enum FakeMode
    {
        Normal,
        Busy,
        Timeout,
        DeviceError,
        BusError,
        Failed
    }

    private sealed class FakeSmbusTransport : ISmbusHostTransport
    {
        private const byte HostBusy = 1 << 0;
        private const byte Intr = 1 << 1;
        private const byte DevErr = 1 << 2;
        private const byte BusErr = 1 << 3;
        private const byte Failed = 1 << 4;
        private const byte Start = 1 << 6;
        private const byte Kill = 1 << 1;

        private byte status;
        private byte command;
        private byte address;
        private byte data0;
        private int currentPage;

        public uint VendorDeviceId { get; init; } = 0x8D228086;
        public uint Bar { get; init; } = ControllerBase | 1;
        public byte HostConfig { get; init; } = 0x01;
        public FakeMode Mode { get; init; } = FakeMode.Normal;
        public Dictionary<byte, byte[]> Eeproms { get; } = [];
        public List<(byte Address, byte Command)> Reads { get; } = [];
        public List<byte> HstAddValues { get; } = [];
        public List<(byte Device, byte Data)> PageSelects { get; } = [];
        public int KillWrites { get; private set; }

        public uint ReadControllerConfigDword(uint offset) => offset switch
        {
            X99Platform.Smbus.VendorDeviceRegister => VendorDeviceId,
            X99Platform.Smbus.IoBarRegister => Bar,
            _ => throw new InvalidOperationException("Unexpected config dword.")
        };

        public byte ReadControllerConfigByte(uint offset) =>
            offset == X99Platform.Smbus.HostConfigRegister
                ? HostConfig
                : throw new InvalidOperationException("Unexpected config byte.");

        public byte ReadIoByte(ushort port)
        {
            int register = CheckPort(port);
            return register switch
            {
                0 => Mode == FakeMode.Busy ? HostBusy : status,
                2 => 0,
                3 => command,
                4 => address,
                5 => data0,
                _ => throw new InvalidOperationException("Unexpected SMBus register read.")
            };
        }

        public void WriteIoByte(ushort port, byte value)
        {
            int register = CheckPort(port);
            switch (register)
            {
                case 0:
                    status = (byte)(status & ~value);
                    break;
                case 2:
                    if ((value & Kill) != 0)
                    {
                        KillWrites++;
                        status = Intr;
                    }
                    else if ((value & Start) != 0)
                    {
                        StartTransaction((byte)(value & 0x1C));
                    }
                    break;
                case 3:
                    command = value;
                    break;
                case 4:
                    address = value;
                    break;
                case 5:
                    data0 = value;
                    break;
                default:
                    throw new InvalidOperationException("Unexpected SMBus register write.");
            }
        }

        private void StartTransaction(byte protocol)
        {
            HstAddValues.Add(address);
            byte device = (byte)(address >> 1);
            bool readDirection = (address & 1) != 0;
            if (protocol == 0x04)
            {
                if (readDirection || device is not (0x36 or 0x37))
                {
                    throw new InvalidOperationException("Forbidden SMBus Send Byte transaction.");
                }
                PageSelects.Add((device, command));
                currentPage = device - 0x36;
                status = Intr;
                return;
            }
            if (protocol != 0x08)
            {
                throw new InvalidOperationException("Unexpected SMBus protocol.");
            }
            if (!readDirection)
            {
                throw new InvalidOperationException("SPD write transaction is forbidden.");
            }
            switch (Mode)
            {
                case FakeMode.Timeout:
                    status = HostBusy;
                    return;
                case FakeMode.DeviceError:
                    status = DevErr;
                    return;
                case FakeMode.BusError:
                    status = BusErr;
                    return;
                case FakeMode.Failed:
                    status = Failed;
                    return;
                case FakeMode.Busy:
                    throw new InvalidOperationException("Busy controller must not start a transaction.");
            }
            if (!Eeproms.TryGetValue(device, out byte[]? eeprom))
            {
                status = DevErr;
                return;
            }
            int index = currentPage * 256 + command;
            if (index >= eeprom.Length)
            {
                status = Failed;
                return;
            }
            Reads.Add((device, command));
            data0 = eeprom[index];
            status = Intr;
        }

        private static int CheckPort(ushort port)
        {
            if (port < ControllerBase || port >= ControllerBase + X99Platform.Smbus.RegisterWindowBytes)
            {
                throw new InvalidOperationException("Port outside SMBus controller window.");
            }
            return port - ControllerBase;
        }
    }
}
