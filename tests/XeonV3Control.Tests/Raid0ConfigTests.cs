using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class Raid0ConfigTests
{
    // Shared with Raid0Dxe.test.c (TestFixedWireVectors): flags=Enabled|ReadOnly, stripe=16, two members.
    private const string ConfigVectorHex =
        "585633524149443001001C000300000010000000020000005800000018000000" +
        "01041400014142434445464748494A4B4C4D4E4F7FFF0400" +
        "1800000001041400024142434445464748494A4B4C4D4E4F7FFF0400" +
        "9970229B";

    // Shared with Raid0Dxe.test.c (TestFixedWireVectors): 80-byte packed status record.
    private const string StatusVectorHex =
        "5856335241494453010050000200000000000000FFFFFFFF7856341201000000" +
        "F0DEBC9A100000000002000040000000030000005F000000000000002000000000000000" +
        "00000000FFFFFFFF022E827B";

    private static byte[] ConfigVector() => Convert.FromHexString(ConfigVectorHex);

    private static byte[] StatusVector() => Convert.FromHexString(StatusVectorHex);

    private static byte[] Path(byte tag)
    {
        byte[] path = new byte[24];
        path[0] = 0x01;
        path[1] = 0x04;
        BinaryPrimitives.WriteUInt16LittleEndian(path.AsSpan(2), 20);
        for (int i = 0; i < 16; i++)
        {
            path[4 + i] = (byte)(i == 0 ? tag : 0x40 + i);
        }
        path[20] = 0x7F;
        path[21] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(path.AsSpan(22), 4);
        return path;
    }

    private static byte[] SelfPath()
    {
        byte[] path = new byte[32];
        path[0] = 0x04;
        path[1] = 0x03;
        BinaryPrimitives.WriteUInt16LittleEndian(path.AsSpan(2), 28);
        Assert.IsTrue(Raid0Config.DevicePathGuid.TryWriteBytes(path.AsSpan(4, 16)));
        path[28] = 0x7F;
        path[29] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(path.AsSpan(30), 4);
        return path;
    }

    private static void FixCrc(byte[] bytes) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4),
            Raid0Config.ComputeCrc32(bytes.AsSpan(0, bytes.Length - 4)));

    private static byte[] RawConfig(Raid0ConfigFlags flags, uint stripeBlocks, params byte[][] paths)
    {
        int total = Raid0Config.HeaderSize + paths.Sum(path => Raid0Config.MemberEntryHeaderSize + path.Length) + 4;
        byte[] bytes = new byte[total];
        Span<byte> span = bytes;
        "XV3RAID0"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], Raid0Config.HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], (uint)flags);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], stripeBlocks);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], (ushort)paths.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..], (uint)total);
        int offset = Raid0Config.HeaderSize;
        foreach (byte[] path in paths)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], (ushort)path.Length);
            path.CopyTo(span[(offset + 4)..]);
            offset += 4 + path.Length;
        }
        FixCrc(bytes);
        return bytes;
    }

    private static void ExpectConfigError(byte[] data, Raid0ConfigError expected)
    {
        Assert.IsFalse(Raid0Config.TryParse(data, out Raid0Config? config, out Raid0ConfigError error),
            Convert.ToHexString(data));
        Assert.IsNull(config);
        Assert.AreEqual(expected, error);
    }

    [TestMethod]
    public void CrcMatchesKnownVector()
    {
        Assert.AreEqual(0xCBF43926U, Raid0Config.ComputeCrc32("123456789"u8));
    }

    [TestMethod]
    public void FixedConfigVectorRoundTripsAndMatchesCreate()
    {
        byte[] vector = ConfigVector();
        Assert.AreEqual(88, vector.Length);
        Assert.IsTrue(Raid0Config.TryParse(vector, out Raid0Config? parsed, out Raid0ConfigError error));
        Assert.AreEqual(Raid0ConfigError.None, error);
        Raid0Config config = parsed!;
        Assert.AreEqual(Raid0ConfigFlags.Enabled | Raid0ConfigFlags.ReadOnly, config.Flags);
        Assert.IsTrue(config.IsEnabled);
        Assert.IsTrue(config.IsReadOnly);
        Assert.AreEqual(16U, config.StripeBlocks);
        Assert.AreEqual(2, config.MemberCount);
        CollectionAssert.AreEqual(Path(1), config.Members[0].ToArray());
        CollectionAssert.AreEqual(Path(2), config.Members[1].ToArray());
        CollectionAssert.AreEqual(vector, config.ToBytes());
        CollectionAssert.AreEqual(vector, Raid0Config.Create(
            Raid0ConfigFlags.Enabled | Raid0ConfigFlags.ReadOnly,
            16,
            [Path(1), Path(2)]).ToBytes());
    }

    [TestMethod]
    public void FixedStatusVectorParses()
    {
        byte[] vector = StatusVector();
        Assert.AreEqual(Raid0Status.Size, vector.Length);
        Assert.IsTrue(Raid0Status.TryParse(vector, out Raid0Status? parsed, out Raid0ConfigError error));
        Assert.AreEqual(Raid0ConfigError.None, error);
        Raid0Status status = parsed!;
        Assert.AreEqual(Raid0State.Active, status.State);
        Assert.AreEqual(Raid0Reason.None, status.Reason);
        Assert.AreEqual(Raid0Status.NoDetail, status.Detail);
        Assert.AreEqual(0x12345678U, status.ConfigCrc32);
        Assert.AreEqual(Raid0ConfigFlags.Enabled, status.Flags);
        Assert.AreEqual(0x9ABCDEF0U, status.MediaId);
        Assert.AreEqual(16U, status.StripeBlocks);
        Assert.AreEqual(512U, status.BlockSize);
        Assert.AreEqual(64U, status.IoAlign);
        Assert.AreEqual(3, status.MemberCount);
        Assert.AreEqual(95UL, status.LastBlock);
        Assert.AreEqual(32UL, status.UsableBlocksPerMember);
        Assert.AreEqual(0U, status.FlushResult);
        Assert.AreEqual(Raid0Status.NoDetail, status.FlushDetail);
        Assert.IsTrue(status.IsFlushSuccessful);
    }

    [TestMethod]
    public void MalformedConfigurationsAreRejected()
    {
        byte[] vector = ConfigVector();

        ExpectConfigError(vector[..31], Raid0ConfigError.TooShort);
        ExpectConfigError(new byte[Raid0Config.MaxConfigSize + 1], Raid0ConfigError.TooLarge);

        byte[] data = ConfigVector();
        data[0] ^= 0x01;
        ExpectConfigError(data, Raid0ConfigError.BadMagic);

        data = ConfigVector();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), 2);
        FixCrc(data);
        ExpectConfigError(data, Raid0ConfigError.UnsupportedVersion);

        data = ConfigVector();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), 27);
        FixCrc(data);
        ExpectConfigError(data, Raid0ConfigError.BadHeaderSize);

        data = ConfigVector();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(22), 1);
        FixCrc(data);
        ExpectConfigError(data, Raid0ConfigError.BadReserved);

        data = ConfigVector();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), 4);
        FixCrc(data);
        ExpectConfigError(data, Raid0ConfigError.UnknownFlags);

        foreach (uint stripe in new[] { 0U, 4U, 7U, 12U, 4096U })
        {
            data = ConfigVector();
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), stripe);
            FixCrc(data);
            ExpectConfigError(data, Raid0ConfigError.BadStripeBlocks);
        }

        data = ConfigVector();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(20), 1);
        FixCrc(data);
        ExpectConfigError(data, Raid0ConfigError.BadMemberCount);

        data = ConfigVector();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(20), 9);
        FixCrc(data);
        ExpectConfigError(data, Raid0ConfigError.BadMemberCount);

        data = ConfigVector();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24), 84);
        FixCrc(data);
        ExpectConfigError(data, Raid0ConfigError.BadTotalSize);

        data = ConfigVector();
        data[^1] ^= 0x01;
        ExpectConfigError(data, Raid0ConfigError.BadCrc);

        data = ConfigVector();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(30), 1);
        FixCrc(data);
        ExpectConfigError(data, Raid0ConfigError.BadMemberEntry);

        foreach (ushort length in new ushort[] { 3, 257, 200 })
        {
            data = ConfigVector();
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(28), length);
            FixCrc(data);
            ExpectConfigError(data, Raid0ConfigError.BadMemberEntry);
        }

        data = ConfigVector();
        data[28 + 4 + 20] = 0x00;
        FixCrc(data);
        ExpectConfigError(data, Raid0ConfigError.BadDevicePath);

        data = ConfigVector();
        Path(1).CopyTo(data.AsSpan(60));
        FixCrc(data);
        ExpectConfigError(data, Raid0ConfigError.DuplicateMember);

        // Four trailing zero bytes before a valid CRC.
        byte[] prefix = vector[..^4];
        byte[] trailing = new byte[prefix.Length + 4 + 4];
        prefix.CopyTo(trailing, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(trailing.AsSpan(24), (uint)trailing.Length);
        FixCrc(trailing);
        ExpectConfigError(trailing, Raid0ConfigError.TrailingData);

        ExpectConfigError(RawConfig(Raid0ConfigFlags.Enabled, 16, Path(1), SelfPath()),
            Raid0ConfigError.SelfReference);
    }

    [TestMethod]
    public void CreateRejectsInvalidInputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Raid0Config.Create(
            (Raid0ConfigFlags)4, 16, [Path(1), Path(2)]));
        foreach (uint stripe in new[] { 0U, 4U, 7U, 12U, 4096U })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => Raid0Config.Create(
                Raid0ConfigFlags.Enabled, stripe, [Path(1), Path(2)]));
        }
        Assert.Throws<ArgumentException>(() => Raid0Config.Create(
            Raid0ConfigFlags.Enabled, 16, [Path(1)]));
        Assert.Throws<ArgumentException>(() => Raid0Config.Create(
            Raid0ConfigFlags.Enabled, 16, [.. Enumerable.Range(1, 9).Select(i => (ReadOnlyMemory<byte>)Path((byte)i))]));
        Assert.Throws<ArgumentException>(() => Raid0Config.Create(
            Raid0ConfigFlags.Enabled, 16, [Path(1), Path(1)]));
        Assert.Throws<ArgumentException>(() => Raid0Config.Create(
            Raid0ConfigFlags.Enabled, 16, [Path(1), SelfPath()]));
        Assert.Throws<ArgumentException>(() => Raid0Config.Create(
            Raid0ConfigFlags.Enabled, 16, [Path(1), new byte[3]]));
        Assert.Throws<ArgumentException>(() => Raid0Config.Create(
            Raid0ConfigFlags.Enabled, 16, [Path(1), Path(2)[..23]]));
    }

    [TestMethod]
    public void DevicePathValidationMatchesFirmwareRules()
    {
        Assert.IsTrue(Raid0Config.ValidateDevicePath(Path(1), out bool self));
        Assert.IsFalse(self);
        Assert.IsTrue(Raid0Config.ValidateDevicePath(SelfPath(), out self));
        Assert.IsTrue(self);
        byte[] otherVendor = SelfPath();
        otherVendor[4] ^= 0x01;
        Assert.IsTrue(Raid0Config.ValidateDevicePath(otherVendor, out self));
        Assert.IsFalse(self);

        byte[] noEnd = Path(1);
        noEnd[20] = 0x00;
        Assert.IsFalse(Raid0Config.ValidateDevicePath(noEnd, out _));
        Assert.IsFalse(Raid0Config.ValidateDevicePath(Path(1)[..23], out _));
        byte[] badLength = Path(1);
        BinaryPrimitives.WriteUInt16LittleEndian(badLength.AsSpan(2), 3);
        Assert.IsFalse(Raid0Config.ValidateDevicePath(badLength, out _));
        byte[] tooLong = new byte[24];
        BinaryPrimitives.WriteUInt16LittleEndian(tooLong.AsSpan(2), 30);
        Assert.IsFalse(Raid0Config.ValidateDevicePath(tooLong, out _));
        byte[] extraNode = [.. Path(1), 0x7F, 0xFF, 0x04, 0x00];
        Assert.IsFalse(Raid0Config.ValidateDevicePath(extraNode, out _));
        Assert.IsFalse(Raid0Config.ValidateDevicePath(new byte[Raid0Config.MaxMemberPathLength + 1], out _));
    }

    [TestMethod]
    public void StatusParsingRejectsCorruption()
    {
        byte[] vector = StatusVector();
        Assert.IsFalse(Raid0Status.TryParse(vector[..79], out _, out Raid0ConfigError error));
        Assert.AreEqual(Raid0ConfigError.TooShort, error);
        Assert.IsFalse(Raid0Status.TryParse([.. vector, 0], out _, out error));
        Assert.AreEqual(Raid0ConfigError.TooLarge, error);

        byte[] data = StatusVector();
        data[0] ^= 0x01;
        Assert.IsFalse(Raid0Status.TryParse(data, out _, out error));
        Assert.AreEqual(Raid0ConfigError.BadMagic, error);

        data = StatusVector();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), 2);
        Assert.IsFalse(Raid0Status.TryParse(data, out _, out error));
        Assert.AreEqual(Raid0ConfigError.UnsupportedVersion, error);

        data = StatusVector();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), 76);
        Assert.IsFalse(Raid0Status.TryParse(data, out _, out error));
        Assert.AreEqual(Raid0ConfigError.BadTotalSize, error);

        data = StatusVector();
        data[^1] ^= 0x01;
        Assert.IsFalse(Raid0Status.TryParse(data, out _, out error));
        Assert.AreEqual(Raid0ConfigError.BadCrc, error);

        data = StatusVector();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(50), 1);
        FixCrc(data);
        Assert.IsFalse(Raid0Status.TryParse(data, out _, out error));
        Assert.AreEqual(Raid0ConfigError.BadReserved, error);
    }

    [TestMethod]
    public void EmbeddedRaid0DriverUsesPinnedFfsIdentity()
    {
        Assembly assembly = typeof(EmbeddedResourceNames).Assembly;
        using Stream? resource = assembly.GetManifestResourceStream(
            EmbeddedResourceNames.File("Firmware.Raid0", "XeonV3Raid0.ffs"));
        Assert.IsNotNull(resource);
        using var copy = new MemoryStream();
        resource.CopyTo(copy);
        byte[] bytes = copy.ToArray();
        Assert.IsGreaterThan(24, bytes.Length);
        byte[] expectedGuid = new Guid("b7c4a0e2-3f5d-4e8a-9c61-2d8f7b1a5e30").ToByteArray();
        CollectionAssert.AreEqual(expectedGuid, bytes[..16]);
        Assert.AreEqual((byte)0x07, bytes[18], "FFS file type must be EFI_FV_FILETYPE_DRIVER");
        Assert.AreEqual((byte)0x00, bytes[19], "FFS attributes must match the native X99 convention");
        StringAssert.Contains(Encoding.Unicode.GetString(bytes), "XeonV3 RAID0 S3");
    }
}
