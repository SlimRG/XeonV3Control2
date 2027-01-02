using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace XeonV3Control.Core;

[Flags]
public enum Raid0ConfigFlags : uint
{
    None = 0,
    Enabled = 1,
    ReadOnly = 2
}

public enum Raid0ConfigError
{
    None,
    TooLarge,
    TooShort,
    BadMagic,
    UnsupportedVersion,
    BadHeaderSize,
    BadReserved,
    UnknownFlags,
    BadStripeBlocks,
    BadMemberCount,
    BadTotalSize,
    BadCrc,
    BadMemberEntry,
    BadDevicePath,
    SelfReference,
    DuplicateMember,
    TrailingData
}

/// <summary>
/// Codec for the firmware "XV3Raid0" NVRAM variable consumed by Raid0Dxe.
/// The wire layout is pinned by firmware/Raid0Dxe/Raid0.h and the shared
/// native/managed test vectors.
/// </summary>
public sealed class Raid0Config
{
    public const string VariableName = "XV3Raid0";
    public const string StatusVariableName = "XV3Raid0Status";
    public const uint VariableAttributes = 7; // non-volatile | boot service | runtime access
    public const int HeaderSize = 28;
    public const int MemberEntryHeaderSize = 4;
    public const int MinMembers = 2;
    public const int MaxMembers = 8;
    public const int MaxMemberPathLength = 256;
    public const int MaxConfigSize = 2112;
    public const uint MinStripeBlocks = 8;
    public const uint MaxStripeBlocks = 2048;
    public const uint MaxStripeBytes = 4 * 1024 * 1024;
    public const uint MinBlockSize = 512;
    public const uint MaxBlockSize = 4096;

    public static readonly Guid VariableGuid = new("7d3a9c41-5e2b-4f18-9a6c-52d18e4730b5");
    public static readonly Guid DevicePathGuid = new("2e6d1a54-8c3f-4b77-b10d-639a55f27c18");

    private readonly ReadOnlyMemory<byte>[] m_members;

    private Raid0Config(Raid0ConfigFlags flags, uint stripeBlocks, ReadOnlyMemory<byte>[] members)
    {
        Flags = flags;
        StripeBlocks = stripeBlocks;
        m_members = members;
    }

    public Raid0ConfigFlags Flags { get; }
    public uint StripeBlocks { get; }
    public bool IsEnabled => (Flags & Raid0ConfigFlags.Enabled) != 0;
    public bool IsReadOnly => (Flags & Raid0ConfigFlags.ReadOnly) != 0;
    public int MemberCount => m_members.Length;
    public IReadOnlyList<ReadOnlyMemory<byte>> Members => m_members;

    public static Raid0Config Create(
        Raid0ConfigFlags flags,
        uint stripeBlocks,
        IReadOnlyList<ReadOnlyMemory<byte>> memberDevicePaths)
    {
        ArgumentNullException.ThrowIfNull(memberDevicePaths);
        if ((flags & ~(Raid0ConfigFlags.Enabled | Raid0ConfigFlags.ReadOnly)) != Raid0ConfigFlags.None)
        {
            throw new ArgumentOutOfRangeException(nameof(flags), "Unknown RAID0 configuration flags.");
        }
        if (!IsValidStripeBlocks(stripeBlocks))
        {
            throw new ArgumentOutOfRangeException(nameof(stripeBlocks),
                "Stripe must be a power of two between 8 and 2048 logical blocks.");
        }
        if (memberDevicePaths.Count < MinMembers || memberDevicePaths.Count > MaxMembers)
        {
            throw new ArgumentException("RAID0 requires between 2 and 8 explicit member devices.", nameof(memberDevicePaths));
        }

        var members = new ReadOnlyMemory<byte>[memberDevicePaths.Count];
        for (int i = 0; i < members.Length; i++)
        {
            ReadOnlyMemory<byte> path = memberDevicePaths[i];
            if (!ValidateDevicePath(path.Span, out bool selfReference))
            {
                throw new ArgumentException("Invalid UEFI device path.", nameof(memberDevicePaths));
            }
            if (selfReference)
            {
                throw new ArgumentException("A RAID0 member cannot reference the virtual RAID0 device itself.",
                    nameof(memberDevicePaths));
            }
            for (int j = 0; j < i; j++)
            {
                if (members[j].Span.SequenceEqual(path.Span))
                {
                    throw new ArgumentException("Duplicate RAID0 member device path.", nameof(memberDevicePaths));
                }
            }
            members[i] = path.ToArray();
        }
        return new Raid0Config(flags, stripeBlocks, members);
    }

    public static bool IsValidStripeBlocks(uint stripeBlocks) =>
        stripeBlocks >= MinStripeBlocks && stripeBlocks <= MaxStripeBlocks &&
        (stripeBlocks & (stripeBlocks - 1)) == 0;

    public static bool TryParse(
        ReadOnlySpan<byte> data,
        [NotNullWhen(true)] out Raid0Config? config,
        out Raid0ConfigError error)
    {
        config = null;
        if (data.Length > MaxConfigSize)
        {
            error = Raid0ConfigError.TooLarge;
            return false;
        }
        if (data.Length < HeaderSize + 4)
        {
            error = Raid0ConfigError.TooShort;
            return false;
        }
        if (!data[..8].SequenceEqual("XV3RAID0"u8))
        {
            error = Raid0ConfigError.BadMagic;
            return false;
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) != 1)
        {
            error = Raid0ConfigError.UnsupportedVersion;
            return false;
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[10..]) != HeaderSize)
        {
            error = Raid0ConfigError.BadHeaderSize;
            return false;
        }
        uint flagsRaw = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        uint stripeBlocks = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        int memberCount = BinaryPrimitives.ReadUInt16LittleEndian(data[20..]);
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[22..]) != 0)
        {
            error = Raid0ConfigError.BadReserved;
            return false;
        }
        if ((flagsRaw & ~(uint)(Raid0ConfigFlags.Enabled | Raid0ConfigFlags.ReadOnly)) != 0)
        {
            error = Raid0ConfigError.UnknownFlags;
            return false;
        }
        if (!IsValidStripeBlocks(stripeBlocks))
        {
            error = Raid0ConfigError.BadStripeBlocks;
            return false;
        }
        if (memberCount < MinMembers || memberCount > MaxMembers)
        {
            error = Raid0ConfigError.BadMemberCount;
            return false;
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[24..]) != (uint)data.Length)
        {
            error = Raid0ConfigError.BadTotalSize;
            return false;
        }
        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(data[^4..]);
        if (ComputeCrc32(data[..^4]) != storedCrc)
        {
            error = Raid0ConfigError.BadCrc;
            return false;
        }

        int limit = data.Length - 4;
        int offset = HeaderSize;
        var members = new ReadOnlyMemory<byte>[memberCount];
        for (int i = 0; i < memberCount; i++)
        {
            if (offset > limit || limit - offset < MemberEntryHeaderSize)
            {
                error = Raid0ConfigError.BadMemberEntry;
                return false;
            }
            int pathLength = BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
            int reserved = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 2)..]);
            offset += MemberEntryHeaderSize;
            if (reserved != 0 || pathLength < 4 || pathLength > MaxMemberPathLength || pathLength > limit - offset)
            {
                error = Raid0ConfigError.BadMemberEntry;
                return false;
            }
            ReadOnlySpan<byte> path = data.Slice(offset, pathLength);
            if (!ValidateDevicePath(path, out bool selfReference))
            {
                error = Raid0ConfigError.BadDevicePath;
                return false;
            }
            if (selfReference)
            {
                error = Raid0ConfigError.SelfReference;
                return false;
            }
            for (int j = 0; j < i; j++)
            {
                if (members[j].Span.SequenceEqual(path))
                {
                    error = Raid0ConfigError.DuplicateMember;
                    return false;
                }
            }
            members[i] = path.ToArray();
            offset += pathLength;
        }
        if (offset != limit)
        {
            error = Raid0ConfigError.TrailingData;
            return false;
        }
        config = new Raid0Config((Raid0ConfigFlags)flagsRaw, stripeBlocks, members);
        error = Raid0ConfigError.None;
        return true;
    }

    public byte[] ToBytes()
    {
        int total = HeaderSize + 4;
        foreach (ReadOnlyMemory<byte> member in m_members)
        {
            total += MemberEntryHeaderSize + member.Length;
        }
        if (total > MaxConfigSize)
        {
            throw new InvalidOperationException("RAID0 configuration exceeds the maximum variable size.");
        }

        byte[] bytes = new byte[total];
        Span<byte> span = bytes;
        "XV3RAID0"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], (uint)Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], StripeBlocks);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], (ushort)m_members.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..], (uint)total);
        int offset = HeaderSize;
        foreach (ReadOnlyMemory<byte> member in m_members)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], (ushort)member.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(offset + 2)..], 0);
            member.Span.CopyTo(span[(offset + 4)..]);
            offset += MemberEntryHeaderSize + member.Length;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], ComputeCrc32(span[..offset]));
        return bytes;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFU;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                uint mask = 0U - (crc & 1U);
                crc = (crc >> 1) ^ (0xEDB88320U & mask);
            }
        }
        return ~crc;
    }

    /// <summary>
    /// Validates a UEFI device path instance the same way Raid0Dxe does:
    /// complete node chain, End node last, bounded length, no self vendor node.
    /// </summary>
    public static bool ValidateDevicePath(ReadOnlySpan<byte> path, out bool selfReference)
    {
        selfReference = false;
        if (path.Length < 4 || path.Length > MaxMemberPathLength)
        {
            return false;
        }
        Span<byte> deviceGuid = stackalloc byte[16];
        _ = DevicePathGuid.TryWriteBytes(deviceGuid);
        int offset = 0;
        while (offset < path.Length)
        {
            if (path.Length - offset < 4)
            {
                return false;
            }
            byte type = path[offset];
            byte subtype = path[offset + 1];
            int nodeLength = BinaryPrimitives.ReadUInt16LittleEndian(path[(offset + 2)..]);
            if (nodeLength < 4 || nodeLength > path.Length - offset)
            {
                return false;
            }
            if (type == 0x7F)
            {
                if (subtype != 0xFF || nodeLength != 4 || offset + 4 != path.Length)
                {
                    return false;
                }
                return true;
            }
            if (type == 0x04 && subtype == 0x03 && nodeLength >= 20 &&
                path.Slice(offset + 4, 16).SequenceEqual(deviceGuid))
            {
                selfReference = true;
            }
            offset += nodeLength;
        }
        return false;
    }
}
