using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace XeonV3Control.Core;

/// <summary>Shared NVRAM and volume contract for the resident NvUnlockDxe configuration agent.</summary>
public static class ResidentConfigConstants
{
    public const string VariableVendorGuid = "7e4c9b2a-3f5d-4c61-9a8b-1d2e3f405162";
    public const string DriverFileGuid = "2e7f7609-a04c-4593-b88a-651a03812f2a";
    public const string ArmVariable = "Xv3CfgArm";
    public const string FailVariable = "Xv3CfgFail";
    public const string StatusVariable = "Xv3CfgStatus";
    public const string ConfigDirectory = "XeonV3";
    public const string ConfigFileName = "config.bin";
    public const string ManifestFileName = "manifest.txt";
    public const string ReadmeFileName = "README.txt";
    public const string ConfigRelativePath = @"\XeonV3\config.bin";
    public const uint VariableAttributes = 0x7; // NON_VOLATILE | BOOTSERVICE_ACCESS | RUNTIME_ACCESS
    public const int ArmPayloadSize = 64;
    public const int StatusPayloadSize = 48;
    public const int MaxConfigBytes = 4096;
    public const int ConfigHeaderBytes = 32;
    public const int ConfigPayloadBytes = 16;
}

public enum ResidentConfigStatus : ushort
{
    None = 0,
    Applied = 1,
    BadArm = 3,
    VolumeNotFound = 4,
    FileMissing = 5,
    DigestMismatch = 6,
    InvalidConfig = 7,
    BudgetExhausted = 8,
    ReadError = 9,
    CounterInvalid = 10
}

public sealed record ResidentConfigPayload(uint FeatureMask, uint NvUnlockMode, uint Reserved0 = 0, uint Reserved1 = 0)
{
    public static ResidentConfigPayload Default { get; } = new(1, 1);
}

public sealed record ResidentConfigStatusReport(
    ushort Version,
    ResidentConfigStatus Code,
    byte[] Digest,
    uint FailCount);

public static class ResidentConfigCodec
{
    private static readonly byte[] ConfigMagic = "XV3C"u8.ToArray();
    private static readonly byte[] ArmMagic = "XV3A"u8.ToArray();
    private static readonly byte[] StatusMagic = "XV3S"u8.ToArray();

    public static byte[] Build(ResidentConfigPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if ((payload.FeatureMask & ~1u) != 0 || payload.NvUnlockMode > 1 ||
            payload.Reserved0 != 0 || payload.Reserved1 != 0)
        {
            throw new InvalidDataException("ResidentConfigInvalid");
        }

        byte[] output = new byte[ResidentConfigConstants.ConfigHeaderBytes + ResidentConfigConstants.ConfigPayloadBytes];
        ConfigMagic.CopyTo(output, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6), ResidentConfigConstants.ConfigHeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8), (uint)output.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(12), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(20), ResidentConfigConstants.ConfigPayloadBytes);

        Span<byte> body = output.AsSpan(ResidentConfigConstants.ConfigHeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(body, payload.FeatureMask);
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..], payload.NvUnlockMode);
        BinaryPrimitives.WriteUInt32LittleEndian(body[8..], payload.Reserved0);
        BinaryPrimitives.WriteUInt32LittleEndian(body[12..], payload.Reserved1);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16), Crc32(body));
        return output;
    }

    public static bool TryParse(ReadOnlySpan<byte> data, out ResidentConfigPayload payload)
    {
        payload = new(0, 0);
        if (data.Length != ResidentConfigConstants.ConfigHeaderBytes + ResidentConfigConstants.ConfigPayloadBytes ||
            !data[..4].SequenceEqual(ConfigMagic) ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) != ResidentConfigConstants.ConfigHeaderBytes ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) != (uint)data.Length ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[12..]) != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[20..]) != ResidentConfigConstants.ConfigPayloadBytes ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[24..]) != 0)
        {
            return false;
        }

        ReadOnlySpan<byte> body = data.Slice(ResidentConfigConstants.ConfigHeaderBytes,
            ResidentConfigConstants.ConfigPayloadBytes);
        if (Crc32(body) != BinaryPrimitives.ReadUInt32LittleEndian(data[16..]))
        {
            return false;
        }

        uint featureMask = BinaryPrimitives.ReadUInt32LittleEndian(body);
        uint mode = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
        uint reserved0 = BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
        uint reserved1 = BinaryPrimitives.ReadUInt32LittleEndian(body[12..]);
        if ((featureMask & ~1u) != 0 || mode > 1 || reserved0 != 0 || reserved1 != 0)
        {
            return false;
        }

        payload = new(featureMask, mode, reserved0, reserved1);
        return true;
    }

    public static byte[] BuildArmPayload(ReadOnlySpan<byte> partitionIdentity, ReadOnlySpan<byte> configSha256)
    {
        if (partitionIdentity.Length != 16)
        {
            throw new ArgumentException("Partition identity must be 16 bytes.", nameof(partitionIdentity));
        }
        if (configSha256.Length != 32)
        {
            throw new ArgumentException("Config digest must be 32 bytes.", nameof(configSha256));
        }

        byte[] output = new byte[ResidentConfigConstants.ArmPayloadSize];
        ArmMagic.CopyTo(output, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6), 0);
        partitionIdentity.CopyTo(output.AsSpan(8, 16));
        configSha256.CopyTo(output.AsSpan(24, 32));
        return output;
    }

    public static bool TryParseArmPayload(ReadOnlySpan<byte> data, out byte[] partitionIdentity, out byte[] digest)
    {
        partitionIdentity = [];
        digest = [];
        if (data.Length != ResidentConfigConstants.ArmPayloadSize ||
            !data[..4].SequenceEqual(ArmMagic) ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) != 1)
        {
            return false;
        }
        partitionIdentity = data.Slice(8, 16).ToArray();
        digest = data.Slice(24, 32).ToArray();
        return true;
    }

    public static byte[] BuildStatus(ResidentConfigStatus code, ReadOnlySpan<byte> digest, uint failCount)
    {
        byte[] output = new byte[ResidentConfigConstants.StatusPayloadSize];
        StatusMagic.CopyTo(output, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6), (ushort)code);
        if (digest.Length == 32)
        {
            digest.CopyTo(output.AsSpan(8, 32));
        }
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(40), failCount);
        return output;
    }

    public static bool TryParseStatus(ReadOnlySpan<byte> data, out ResidentConfigStatusReport report)
    {
        report = new(0, ResidentConfigStatus.None, [], 0);
        if (data.Length != ResidentConfigConstants.StatusPayloadSize ||
            !data[..4].SequenceEqual(StatusMagic) ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) != 1)
        {
            return false;
        }
        report = new(1, (ResidentConfigStatus)BinaryPrimitives.ReadUInt16LittleEndian(data[6..]),
            data.Slice(8, 32).ToArray(), BinaryPrimitives.ReadUInt32LittleEndian(data[40..]));
        return true;
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data));

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u)));
            }
        }
        return ~crc;
    }

    public static string BuildManifest(string configSha256) =>
        $"# XeonV3 NvUnlock config manifest\nschema=1\nfile=XeonV3/{ResidentConfigConstants.ConfigFileName}\nsha256={configSha256}\n";

    public static string BuildReadme() =>
        "# XeonV3 NvUnlock configuration\n" +
        "Do not edit config.bin manually after arming: the driver verifies its SHA-256 against the NVRAM authorization.\n" +
        "Use XeonV3Control2 to change settings and re-arm the volume.\n";
}
