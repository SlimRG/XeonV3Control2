using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace XeonV3Control.Core;

public enum Raid0State : uint
{
    Inactive = 0,
    Disabled = 1,
    Active = 2,
    Rejected = 3
}

public enum Raid0Reason : uint
{
    None = 0,
    ConfigRead = 1,
    ConfigTooLarge = 2,
    ConfigAttributes = 3,
    ConfigTooShort = 4,
    ConfigMagic = 5,
    ConfigVersion = 6,
    ConfigHeaderSize = 7,
    ConfigReserved = 8,
    ConfigFlags = 9,
    ConfigStripe = 10,
    ConfigMemberCount = 11,
    ConfigTotalSize = 12,
    ConfigCrc = 13,
    ConfigEntry = 14,
    ConfigDevicePath = 15,
    ConfigSelfReference = 16,
    ConfigDuplicateMember = 17,
    ConfigTrailingData = 18,
    ServicesUnsupported = 19,
    AllocFailed = 20,
    MemberNotFound = 21,
    MemberAmbiguous = 22,
    MemberDuplicate = 23,
    MemberCallbacks = 24,
    MemberNoMedia = 25,
    MemberNotWholeDisk = 26,
    MemberRemovable = 27,
    MemberBlockSize = 28,
    MemberCapacity = 29,
    MemberReadOnly = 30,
    MemberIoAlign = 31,
    GeometryMismatch = 32,
    StripeTooLarge = 33,
    MemberSelf = 34,
    InstallFailed = 35,
    EventFailed = 36
}

/// <summary>
/// Parser for the firmware "XV3Raid0Status" NVRAM variable written by Raid0Dxe.
/// The 80-byte packed layout is pinned by firmware/Raid0Dxe/Raid0.h and the
/// shared native/managed test vector.
/// </summary>
public sealed class Raid0Status
{
    public const string Magic = "XV3RAIDS";
    public const int Size = 80;
    public const int Version = 1;
    public const uint NoDetail = 0xFFFFFFFFU;

    private Raid0Status(
        Raid0State state,
        Raid0Reason reason,
        uint detail,
        uint configCrc32,
        Raid0ConfigFlags flags,
        uint mediaId,
        uint stripeBlocks,
        uint blockSize,
        uint ioAlign,
        int memberCount,
        ulong lastBlock,
        ulong usableBlocksPerMember,
        uint flushResult,
        uint flushDetail)
    {
        State = state;
        Reason = reason;
        Detail = detail;
        ConfigCrc32 = configCrc32;
        Flags = flags;
        MediaId = mediaId;
        StripeBlocks = stripeBlocks;
        BlockSize = blockSize;
        IoAlign = ioAlign;
        MemberCount = memberCount;
        LastBlock = lastBlock;
        UsableBlocksPerMember = usableBlocksPerMember;
        FlushResult = flushResult;
        FlushDetail = flushDetail;
    }

    public Raid0State State { get; }
    public Raid0Reason Reason { get; }
    public uint Detail { get; }
    public uint ConfigCrc32 { get; }
    public Raid0ConfigFlags Flags { get; }
    public uint MediaId { get; }
    public uint StripeBlocks { get; }
    public uint BlockSize { get; }
    public uint IoAlign { get; }
    public int MemberCount { get; }
    public ulong LastBlock { get; }
    public ulong UsableBlocksPerMember { get; }
    public uint FlushResult { get; }
    public uint FlushDetail { get; }
    public bool IsFlushSuccessful => FlushResult == 0;

    public static bool TryParse(
        ReadOnlySpan<byte> data,
        [NotNullWhen(true)] out Raid0Status? status,
        out Raid0ConfigError error)
    {
        status = null;
        if (data.Length < Size)
        {
            error = Raid0ConfigError.TooShort;
            return false;
        }
        if (data.Length > Size)
        {
            error = Raid0ConfigError.TooLarge;
            return false;
        }
        if (!data[..8].SequenceEqual("XV3RAIDS"u8))
        {
            error = Raid0ConfigError.BadMagic;
            return false;
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) != Version)
        {
            error = Raid0ConfigError.UnsupportedVersion;
            return false;
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[10..]) != Size)
        {
            error = Raid0ConfigError.BadTotalSize;
            return false;
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[76..]) != Raid0Config.ComputeCrc32(data[..76]))
        {
            error = Raid0ConfigError.BadCrc;
            return false;
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[50..]) != 0)
        {
            error = Raid0ConfigError.BadReserved;
            return false;
        }
        status = new Raid0Status(
            (Raid0State)BinaryPrimitives.ReadUInt32LittleEndian(data[12..]),
            (Raid0Reason)BinaryPrimitives.ReadUInt32LittleEndian(data[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[24..]),
            (Raid0ConfigFlags)BinaryPrimitives.ReadUInt32LittleEndian(data[28..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[32..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[36..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[40..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[44..]),
            BinaryPrimitives.ReadUInt16LittleEndian(data[48..]),
            BinaryPrimitives.ReadUInt64LittleEndian(data[52..]),
            BinaryPrimitives.ReadUInt64LittleEndian(data[60..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[68..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[72..]));
        error = Raid0ConfigError.None;
        return true;
    }
}
