/*
 * XeonV3 RAID0 DXE driver.
 *
 * Combines an explicit, opt-in list of UEFI BlockIo whole disks (typically
 * NVMe/SATA SSDs) into one fixed, write-through virtual BlockIo disk.
 * Configuration lives in the non-volatile XV3Raid0 variable. Without it the
 * driver does nothing. The driver never writes outside the byte range of a
 * single logical block request mapped onto a member disk, and it flushes
 * every touched member before reporting a write as successful.
 */
#include "../TurboUnlockDxe/Uefi.h"
#include "Raid0.h"

#define RAID0_EFI_STATUS(code) ((EFI_STATUS)(EFI_ERROR_BIT | (uintptr_t)(code)))
#define RAID0_EFI_BAD_BUFFER_SIZE RAID0_EFI_STATUS(4U)
#define RAID0_EFI_WRITE_PROTECTED RAID0_EFI_STATUS(8U)
#define RAID0_EFI_NO_MEDIA RAID0_EFI_STATUS(12U)
#define RAID0_EFI_MEDIA_CHANGED RAID0_EFI_STATUS(13U)
#define RAID0_EFI_ACCESS_DENIED RAID0_EFI_STATUS(15U)
#define RAID0_EFI_ALREADY_STARTED RAID0_EFI_STATUS(20U)

#define RAID0_EFI_LOCATE_BY_PROTOCOL 2U
#define RAID0_EFI_BOOT_SERVICES_DATA 4U
#define RAID0_BLOCK_IO_REVISION2 UINT64_C(0x00020001)

typedef uint64_t EFI_LBA;

typedef struct {
    uint32_t MediaId;
    uint8_t RemovableMedia;
    uint8_t MediaPresent;
    uint8_t LogicalPartition;
    uint8_t ReadOnly;
    uint8_t WriteCaching;
    uint32_t BlockSize;
    uint32_t IoAlign;
    EFI_LBA LastBlock;
    EFI_LBA LowestAlignedLba;
    uint32_t LogicalBlocksPerPhysicalBlock;
    uint32_t OptimalTransferLengthGranularity;
} EFI_BLOCK_IO_MEDIA;

typedef struct EFI_BLOCK_IO_PROTOCOL EFI_BLOCK_IO_PROTOCOL;
typedef EFI_STATUS (EFIAPI *EFI_BLOCK_RESET)(EFI_BLOCK_IO_PROTOCOL *This, uint8_t ExtendedVerification);
typedef EFI_STATUS (EFIAPI *EFI_BLOCK_READ)(EFI_BLOCK_IO_PROTOCOL *This, uint32_t MediaId, EFI_LBA Lba,
    size_t BufferSize, void *Buffer);
typedef EFI_STATUS (EFIAPI *EFI_BLOCK_WRITE)(EFI_BLOCK_IO_PROTOCOL *This, uint32_t MediaId, EFI_LBA Lba,
    size_t BufferSize, void *Buffer);
typedef EFI_STATUS (EFIAPI *EFI_BLOCK_FLUSH)(EFI_BLOCK_IO_PROTOCOL *This);

struct EFI_BLOCK_IO_PROTOCOL {
    uint64_t Revision;
    EFI_BLOCK_IO_MEDIA *Media;
    EFI_BLOCK_RESET Reset;
    EFI_BLOCK_READ ReadBlocks;
    EFI_BLOCK_WRITE WriteBlocks;
    EFI_BLOCK_FLUSH FlushBlocks;
};

typedef struct {
    uint8_t Type;
    uint8_t SubType;
    uint16_t Length;
} EFI_DEVICE_PATH_PROTOCOL;

_Static_assert(sizeof(EFI_GUID) == 16U, "EFI_GUID layout");
_Static_assert(offsetof(EFI_BLOCK_IO_MEDIA, BlockSize) == 12U, "BlockIoMedia.BlockSize ABI");
_Static_assert(offsetof(EFI_BLOCK_IO_MEDIA, LastBlock) == 24U, "BlockIoMedia.LastBlock ABI");
_Static_assert(offsetof(EFI_BLOCK_IO_MEDIA, LogicalBlocksPerPhysicalBlock) == 40U, "BlockIoMedia revision 2 ABI");
_Static_assert(sizeof(EFI_BLOCK_IO_MEDIA) == 48U, "BlockIoMedia ABI");
_Static_assert(offsetof(EFI_BLOCK_IO_PROTOCOL, ReadBlocks) == 24U, "BlockIo.ReadBlocks ABI");
_Static_assert(offsetof(EFI_BLOCK_IO_PROTOCOL, WriteBlocks) == 32U, "BlockIo.WriteBlocks ABI");
_Static_assert(offsetof(EFI_BLOCK_IO_PROTOCOL, FlushBlocks) == 40U, "BlockIo.FlushBlocks ABI");
_Static_assert(sizeof(EFI_BLOCK_IO_PROTOCOL) == 48U, "BlockIo ABI");
_Static_assert(sizeof(EFI_DEVICE_PATH_PROTOCOL) == 4U, "DevicePath header ABI");

static const EFI_GUID mRaidVariableGuid = RAID0_VARIABLE_GUID;
static const EFI_GUID mRaidDevicePathGuid = RAID0_DEVICE_PATH_GUID;
static const EFI_GUID mBlockIoGuid =
    {0x964e5b21U, 0x6459U, 0x11d2U, {0x8eU, 0x39U, 0x00U, 0xa0U, 0xc9U, 0x69U, 0x72U, 0x3bU}};
static const EFI_GUID mDevicePathGuid =
    {0x09576e91U, 0x6d3fU, 0x11d2U, {0x8eU, 0x39U, 0x00U, 0xa0U, 0xc9U, 0x69U, 0x72U, 0x3bU}};
static const EFI_GUID mReadyToBootGuid =
    {0x7ce88fb3U, 0x4bd7U, 0x4679U, {0x87U, 0xa8U, 0xa8U, 0xd8U, 0xdeU, 0xe5U, 0x0dU, 0x2bU}};

static const CHAR16 mConfigName[] = {'X', 'V', '3', 'R', 'a', 'i', 'd', '0', 0};
static const CHAR16 mStatusName[] = {'X', 'V', '3', 'R', 'a', 'i', 'd', '0', 'S', 't', 'a', 't', 'u', 's', 0};

#pragma pack(push, 1)
typedef struct {
    uint8_t Type;
    uint8_t SubType;
    uint16_t Length;
    uint8_t Guid[16];
    uint32_t ConfigCrc32;
    uint32_t MediaId;
    uint8_t EndType;
    uint8_t EndSubType;
    uint16_t EndLength;
} RAID0_DEVICE_PATH;
#pragma pack(pop)

_Static_assert(sizeof(RAID0_DEVICE_PATH) == RAID0_DEVICE_PATH_SIZE, "RAID0 virtual device path layout");

typedef struct {
    EFI_HANDLE Handle;
    EFI_BLOCK_IO_PROTOCOL *BlockIo;
} RAID0_MEMBER;

typedef struct {
    uint32_t Flags;
    uint32_t StripeBlocks;
    uint32_t MemberCount;
    uint32_t ConfigCrc32;
    uint32_t ConfigSize;
    uint16_t PathOffset[RAID0_MAX_MEMBERS];
    uint16_t PathLength[RAID0_MAX_MEMBERS];
} RAID0_CONFIG_VIEW;

typedef struct {
    EFI_BLOCK_IO_PROTOCOL Instance;
    EFI_BLOCK_IO_MEDIA Media;
    RAID0_MEMBER Member[RAID0_MAX_MEMBERS];
    uint32_t MemberCount;
    uint32_t StripeBlocks;
    uint32_t BlockSize;
    uint32_t IoAlign;
    uint32_t Flags;
    uint32_t ConfigCrc32;
    uint64_t UsableBlocksPerMember;
    uint64_t TotalBlocks;
    uint8_t Active;
    RAID0_DEVICE_PATH DevicePath;
} RAID0_ARRAY;

typedef struct {
    uint32_t Member;
    uint64_t MemberLba;
    uint32_t Blocks;
} RAID0_SLICE;

static RAID0_ARRAY mArray;
static EFI_HANDLE mVirtualHandle;
static EFI_EVENT mReadyEvent;
static EFI_RUNTIME_SERVICES *mRuntime;
static uint8_t mIoBusy;

static void ZeroBytes(void *buffer, size_t size)
{
    uint8_t *bytes = buffer;
    for (size_t i = 0; i < size; ++i) bytes[i] = 0;
}

static void CopyBytes(void *destination, const void *source, size_t size)
{
    uint8_t *out = destination;
    const uint8_t *in = source;
    for (size_t i = 0; i < size; ++i) out[i] = in[i];
}

static int EqualBytes(const void *left, const void *right, size_t size)
{
    const uint8_t *a = left;
    const uint8_t *b = right;
    for (size_t i = 0; i < size; ++i) {
        if (a[i] != b[i]) return 0;
    }
    return 1;
}

static uint16_t ReadLe16(const uint8_t *p)
{
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
}

static uint32_t ReadLe32(const uint8_t *p)
{
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static uint32_t Raid0Crc32(const void *data, size_t size)
{
    const uint8_t *bytes = data;
    uint32_t crc = 0xFFFFFFFFU;
    for (size_t i = 0; i < size; ++i) {
        crc ^= bytes[i];
        for (uint32_t bit = 0; bit < 8U; ++bit) {
            uint32_t mask = (uint32_t)(-(int32_t)(crc & 1U));
            crc = (crc >> 1) ^ (0xEDB88320U & mask);
        }
    }
    return ~crc;
}

/*
 * Validates one UEFI device path instance: complete node chain, no trailing
 * bytes after the End node, bounded length. Returns 0 invalid, 1 valid,
 * 2 valid but contains the driver's own virtual-disk vendor node.
 */
static int Raid0ValidateDevicePath(const uint8_t *path, size_t length)
{
    if (path == NULL || length < 4U || length > RAID0_MAX_MEMBER_PATH) return 0;
    size_t offset = 0;
    int self = 0;
    while (offset < length) {
        if (length - offset < 4U) return 0;
        uint8_t type = path[offset];
        uint8_t subtype = path[offset + 1U];
        uint16_t nodeLength = ReadLe16(path + offset + 2U);
        if (nodeLength < 4U || (size_t)nodeLength > length - offset) return 0;
        if (type == RAID0_DP_END_TYPE) {
            if (subtype != RAID0_DP_END_SUBTYPE || nodeLength != 4U || offset + 4U != length) return 0;
            return self ? 2 : 1;
        }
        if (type == RAID0_DP_MEDIA_TYPE && subtype == RAID0_DP_MEDIA_VENDOR_SUBTYPE &&
            nodeLength >= 20U && EqualBytes(path + offset + 4U, &mRaidDevicePathGuid, 16U)) {
            self = 1;
        }
        offset += nodeLength;
    }
    return 0;
}

/* Bounded device path size walk for a firmware-provided DevicePath protocol. */
static size_t Raid0DevicePathLength(const uint8_t *path)
{
    if (path == NULL) return 0;
    size_t offset = 0;
    while (offset + 4U <= RAID0_MAX_MEMBER_PATH) {
        uint16_t nodeLength = ReadLe16(path + offset + 2U);
        if (nodeLength < 4U || (size_t)nodeLength > RAID0_MAX_MEMBER_PATH - offset) return 0;
        if (path[offset] == RAID0_DP_END_TYPE) {
            if (path[offset + 1U] != RAID0_DP_END_SUBTYPE || nodeLength != 4U) return 0;
            return offset + 4U;
        }
        offset += nodeLength;
    }
    return 0;
}

static uint32_t Raid0ParseConfig(const uint8_t *data, size_t size, RAID0_CONFIG_VIEW *view)
{
    if (data == NULL || view == NULL) return RAID0_REASON_CONFIG_READ;
    if (size > RAID0_MAX_CONFIG_SIZE) return RAID0_REASON_CONFIG_TOO_LARGE;
    if (size < RAID0_CONFIG_HEADER_SIZE + RAID0_CONFIG_TRAILER_SIZE) return RAID0_REASON_CONFIG_TOO_SHORT;
    if (!EqualBytes(data, RAID0_CONFIG_MAGIC, RAID0_CONFIG_MAGIC_SIZE)) return RAID0_REASON_CONFIG_MAGIC;
    if (ReadLe16(data + 8U) != RAID0_CONFIG_VERSION) return RAID0_REASON_CONFIG_VERSION;
    if (ReadLe16(data + 10U) != RAID0_CONFIG_HEADER_SIZE) return RAID0_REASON_CONFIG_HEADER_SIZE;
    uint32_t flags = ReadLe32(data + 12U);
    uint32_t stripeBlocks = ReadLe32(data + 16U);
    uint16_t memberCount = ReadLe16(data + 20U);
    uint16_t reserved = ReadLe16(data + 22U);
    uint32_t totalSize = ReadLe32(data + 24U);
    if (reserved != 0U) return RAID0_REASON_CONFIG_RESERVED;
    if ((flags & ~RAID0_CONFIG_KNOWN_FLAGS) != 0U) return RAID0_REASON_CONFIG_FLAGS;
    if (stripeBlocks < RAID0_MIN_STRIPE_BLOCKS || stripeBlocks > RAID0_MAX_STRIPE_BLOCKS ||
        (stripeBlocks & (stripeBlocks - 1U)) != 0U) return RAID0_REASON_CONFIG_STRIPE;
    if (memberCount < RAID0_MIN_MEMBERS || memberCount > RAID0_MAX_MEMBERS) return RAID0_REASON_CONFIG_MEMBER_COUNT;
    if (totalSize != size) return RAID0_REASON_CONFIG_TOTAL_SIZE;
    uint32_t storedCrc = ReadLe32(data + size - RAID0_CONFIG_TRAILER_SIZE);
    if (Raid0Crc32(data, size - RAID0_CONFIG_TRAILER_SIZE) != storedCrc) return RAID0_REASON_CONFIG_CRC;

    size_t limit = size - RAID0_CONFIG_TRAILER_SIZE;
    size_t offset = RAID0_CONFIG_HEADER_SIZE;
    for (uint32_t i = 0; i < memberCount; ++i) {
        if (offset > limit || limit - offset < RAID0_MEMBER_ENTRY_HEADER_SIZE) return RAID0_REASON_CONFIG_ENTRY;
        uint16_t pathLength = ReadLe16(data + offset);
        uint16_t entryReserved = ReadLe16(data + offset + 2U);
        offset += RAID0_MEMBER_ENTRY_HEADER_SIZE;
        if (entryReserved != 0U || pathLength < 4U || pathLength > RAID0_MAX_MEMBER_PATH) return RAID0_REASON_CONFIG_ENTRY;
        if ((size_t)pathLength > limit - offset) return RAID0_REASON_CONFIG_ENTRY;
        int pathState = Raid0ValidateDevicePath(data + offset, pathLength);
        if (pathState == 2) return RAID0_REASON_CONFIG_SELF_REFERENCE;
        if (pathState != 1) return RAID0_REASON_CONFIG_DEVICE_PATH;
        for (uint32_t j = 0; j < i; ++j) {
            if (view->PathLength[j] == pathLength &&
                EqualBytes(data + view->PathOffset[j], data + offset, pathLength)) {
                return RAID0_REASON_CONFIG_DUPLICATE_MEMBER;
            }
        }
        view->PathOffset[i] = (uint16_t)offset;
        view->PathLength[i] = pathLength;
        offset += pathLength;
    }
    if (offset != limit) return RAID0_REASON_CONFIG_TRAILING_DATA;

    view->Flags = flags;
    view->StripeBlocks = stripeBlocks;
    view->MemberCount = memberCount;
    view->ConfigCrc32 = storedCrc;
    view->ConfigSize = (uint32_t)size;
    return RAID0_REASON_NONE;
}

static void Raid0ResetState(void)
{
    ZeroBytes(&mArray, sizeof(mArray));
    mVirtualHandle = NULL;
    mReadyEvent = NULL;
    mIoBusy = 0;
}

static int Raid0AcquireIo(void)
{
    return __atomic_exchange_n(&mIoBusy, (uint8_t)1, __ATOMIC_ACQUIRE) == 0;
}

static void Raid0ReleaseIo(void)
{
    __atomic_store_n(&mIoBusy, (uint8_t)0, __ATOMIC_RELEASE);
}

static int Raid0MemberRangeValid(const RAID0_MEMBER *member, uint64_t lba, uint32_t blocks)
{
    if (member == NULL || member->BlockIo == NULL || member->BlockIo->Media == NULL) return 0;
    const EFI_BLOCK_IO_MEDIA *media = member->BlockIo->Media;
    if (!media->MediaPresent) return 0;
    if (media->BlockSize != mArray.BlockSize) return 0;
    if (mArray.UsableBlocksPerMember == 0U || blocks == 0U) return 0;
    if (lba > media->LastBlock) return 0;
    if ((uint64_t)blocks - 1U > media->LastBlock - lba) return 0;
    if (lba >= mArray.UsableBlocksPerMember) return 0;
    if ((uint64_t)blocks - 1U > (mArray.UsableBlocksPerMember - 1U) - lba) return 0;
    return 1;
}

static void Raid0MapSlice(uint64_t lba, uint64_t remaining, RAID0_SLICE *slice)
{
    uint64_t stripe = lba / mArray.StripeBlocks;
    uint32_t offset = (uint32_t)(lba % mArray.StripeBlocks);
    uint32_t member = (uint32_t)(stripe % mArray.MemberCount);
    uint64_t round = stripe / mArray.MemberCount;
    uint64_t boundary = (uint64_t)mArray.StripeBlocks - offset;
    uint64_t chunk = remaining < boundary ? remaining : boundary;
    slice->Member = member;
    slice->MemberLba = round * mArray.StripeBlocks + offset;
    slice->Blocks = (uint32_t)chunk;
}

static EFI_STATUS Raid0CheckTransfer(EFI_BLOCK_IO_PROTOCOL *This, uint32_t MediaId, uint64_t Lba,
    size_t BufferSize, const void *Buffer, int write, uint64_t *blocks)
{
    *blocks = 0;
    if (This != &mArray.Instance) return EFI_INVALID_PARAMETER;
    if (!mArray.Active) return EFI_DEVICE_ERROR;
    if (MediaId != mArray.Media.MediaId) return RAID0_EFI_MEDIA_CHANGED;
    if (!mArray.Media.MediaPresent) return RAID0_EFI_NO_MEDIA;
    if (write && mArray.Media.ReadOnly) return RAID0_EFI_WRITE_PROTECTED;
    if (BufferSize == 0U) return EFI_SUCCESS;
    if (Buffer == NULL) return EFI_INVALID_PARAMETER;
    if (mArray.BlockSize == 0U) return EFI_DEVICE_ERROR;
    if (BufferSize % mArray.BlockSize != 0U) return RAID0_EFI_BAD_BUFFER_SIZE;
    if (mArray.IoAlign != 0U &&
        (((uintptr_t)Buffer) & (uintptr_t)(mArray.IoAlign - 1U)) != 0U) return EFI_INVALID_PARAMETER;
    uint64_t count = (uint64_t)(BufferSize / mArray.BlockSize);
    if (Lba > mArray.Media.LastBlock) return EFI_INVALID_PARAMETER;
    if (count - 1U > mArray.Media.LastBlock - Lba) return EFI_INVALID_PARAMETER;
    *blocks = count;
    return EFI_SUCCESS;
}

EFI_STATUS EFIAPI Raid0ReadBlocks(EFI_BLOCK_IO_PROTOCOL *This, uint32_t MediaId, EFI_LBA Lba,
    size_t BufferSize, void *Buffer)
{
    uint64_t blocks = 0;
    EFI_STATUS status = Raid0CheckTransfer(This, MediaId, Lba, BufferSize, Buffer, 0, &blocks);
    if (EFI_ERROR(status) || blocks == 0U) return status;
    if (!Raid0AcquireIo()) return RAID0_EFI_ACCESS_DENIED;

    uint8_t *out = Buffer;
    size_t byteOffset = 0;
    uint64_t current = Lba;
    uint64_t remaining = blocks;
    while (remaining > 0U) {
        RAID0_SLICE slice;
        Raid0MapSlice(current, remaining, &slice);
        const RAID0_MEMBER *member = &mArray.Member[slice.Member];
        if (!Raid0MemberRangeValid(member, slice.MemberLba, slice.Blocks)) {
            status = EFI_DEVICE_ERROR;
            break;
        }
        EFI_BLOCK_IO_PROTOCOL *io = member->BlockIo;
        EFI_STATUS memberStatus = io->ReadBlocks(io, io->Media->MediaId, slice.MemberLba,
            (size_t)slice.Blocks * mArray.BlockSize, out + byteOffset);
        if (EFI_ERROR(memberStatus)) {
            status = memberStatus;
            break;
        }
        byteOffset += (size_t)slice.Blocks * mArray.BlockSize;
        current += slice.Blocks;
        remaining -= slice.Blocks;
    }
    Raid0ReleaseIo();
    return status;
}

EFI_STATUS EFIAPI Raid0WriteBlocks(EFI_BLOCK_IO_PROTOCOL *This, uint32_t MediaId, EFI_LBA Lba,
    size_t BufferSize, void *Buffer)
{
    uint64_t blocks = 0;
    EFI_STATUS status = Raid0CheckTransfer(This, MediaId, Lba, BufferSize, Buffer, 1, &blocks);
    if (EFI_ERROR(status) || blocks == 0U) return status;
    if (!Raid0AcquireIo()) return RAID0_EFI_ACCESS_DENIED;

    const uint8_t *in = Buffer;
    size_t byteOffset = 0;
    uint64_t current = Lba;
    uint64_t remaining = blocks;
    uint32_t touchedMask = 0;
    while (remaining > 0U) {
        RAID0_SLICE slice;
        Raid0MapSlice(current, remaining, &slice);
        const RAID0_MEMBER *member = &mArray.Member[slice.Member];
        if (!Raid0MemberRangeValid(member, slice.MemberLba, slice.Blocks)) {
            status = EFI_DEVICE_ERROR;
            break;
        }
        EFI_BLOCK_IO_PROTOCOL *io = member->BlockIo;
        if (io->Media->ReadOnly) {
            status = RAID0_EFI_WRITE_PROTECTED;
            break;
        }
        EFI_STATUS memberStatus = io->WriteBlocks(io, io->Media->MediaId, slice.MemberLba,
            (size_t)slice.Blocks * mArray.BlockSize, (void *)(in + byteOffset));
        if (EFI_ERROR(memberStatus)) {
            status = memberStatus;
            break;
        }
        touchedMask |= (1U << slice.Member);
        byteOffset += (size_t)slice.Blocks * mArray.BlockSize;
        current += slice.Blocks;
        remaining -= slice.Blocks;
    }

    /* Write-through: every touched member is flushed in index order before a
     * successful return. After a mid-request failure the already written
     * members are still flushed best-effort, keeping the first error. */
    for (uint32_t i = 0; i < mArray.MemberCount; ++i) {
        if ((touchedMask & (1U << i)) == 0U) continue;
        const RAID0_MEMBER *member = &mArray.Member[i];
        EFI_STATUS flushStatus;
        if (!Raid0MemberRangeValid(member, 0U, 1U)) flushStatus = EFI_DEVICE_ERROR;
        else flushStatus = member->BlockIo->FlushBlocks(member->BlockIo);
        if (EFI_ERROR(flushStatus) && !EFI_ERROR(status)) status = flushStatus;
    }
    Raid0ReleaseIo();
    return status;
}

static EFI_STATUS Raid0FlushMembers(uint32_t *failedMember)
{
    EFI_STATUS firstError = EFI_SUCCESS;
    uint32_t failed = RAID0_STATUS_DETAIL_NONE;
    for (uint32_t i = 0; i < mArray.MemberCount; ++i) {
        const RAID0_MEMBER *member = &mArray.Member[i];
        EFI_STATUS status;
        if (!Raid0MemberRangeValid(member, 0U, 1U)) status = EFI_DEVICE_ERROR;
        else status = member->BlockIo->FlushBlocks(member->BlockIo);
        if (EFI_ERROR(status) && !EFI_ERROR(firstError)) {
            firstError = status;
            failed = i;
        }
    }
    if (failedMember != NULL) *failedMember = failed;
    return firstError;
}

EFI_STATUS EFIAPI Raid0FlushBlocks(EFI_BLOCK_IO_PROTOCOL *This)
{
    if (This != &mArray.Instance) return EFI_INVALID_PARAMETER;
    if (!mArray.Active) return EFI_DEVICE_ERROR;
    if (!mArray.Media.MediaPresent) return RAID0_EFI_NO_MEDIA;
    if (!Raid0AcquireIo()) return RAID0_EFI_ACCESS_DENIED;
    EFI_STATUS status = Raid0FlushMembers(NULL);
    Raid0ReleaseIo();
    return status;
}

EFI_STATUS EFIAPI Raid0Reset(EFI_BLOCK_IO_PROTOCOL *This, uint8_t ExtendedVerification)
{
    if (This != &mArray.Instance) return EFI_INVALID_PARAMETER;
    if (!mArray.Active) return EFI_DEVICE_ERROR;
    if (!Raid0AcquireIo()) return RAID0_EFI_ACCESS_DENIED;
    EFI_STATUS firstError = EFI_SUCCESS;
    for (uint32_t i = 0; i < mArray.MemberCount; ++i) {
        EFI_BLOCK_IO_PROTOCOL *io = mArray.Member[i].BlockIo;
        if (io == NULL || io->Reset == NULL) {
            if (!EFI_ERROR(firstError)) firstError = EFI_DEVICE_ERROR;
            continue;
        }
        EFI_STATUS status = io->Reset(io, ExtendedVerification);
        if (EFI_ERROR(status) && !EFI_ERROR(firstError)) firstError = status;
    }
    Raid0ReleaseIo();
    return firstError;
}

static void Raid0PublishStatus(uint32_t state, uint32_t reason, uint32_t detail,
    uint32_t flushResult, uint32_t flushDetail)
{
    if (mRuntime == NULL || mRuntime->SetVariable == NULL) return;
    RAID0_STATUS status;
    ZeroBytes(&status, sizeof(status));
    CopyBytes(status.Magic, RAID0_STATUS_MAGIC, RAID0_STATUS_MAGIC_SIZE);
    status.Version = RAID0_STATUS_VERSION;
    status.Size = RAID0_STATUS_SIZE;
    status.State = state;
    status.Reason = reason;
    status.Detail = detail;
    status.FlushResult = flushResult;
    status.FlushDetail = flushDetail;
    if (state == RAID0_STATE_ACTIVE) {
        status.ConfigCrc32 = mArray.ConfigCrc32;
        status.Flags = mArray.Flags;
        status.MediaId = mArray.Media.MediaId;
        status.StripeBlocks = mArray.StripeBlocks;
        status.BlockSize = mArray.BlockSize;
        status.IoAlign = mArray.IoAlign;
        status.MemberCount = (uint16_t)mArray.MemberCount;
        status.LastBlock = mArray.Media.LastBlock;
        status.UsableBlocksPerMember = mArray.UsableBlocksPerMember;
    }
    status.Crc32 = Raid0Crc32(&status, sizeof(status) - sizeof(uint32_t));
    (void)mRuntime->SetVariable(mStatusName, &mRaidVariableGuid, RAID0_VARIABLE_ATTRIBUTES,
        sizeof(status), &status);
}

static void EFIAPI OnReadyToBoot(EFI_EVENT event, void *context)
{
    EFI_BOOT_SERVICES *boot = context;
    if (boot == NULL || boot->CloseEvent == NULL) return;
    if (!EFI_ERROR(boot->CloseEvent(event))) mReadyEvent = NULL;
    if (!mArray.Active) return;
    if (!Raid0AcquireIo()) {
        Raid0PublishStatus(RAID0_STATE_ACTIVE, RAID0_REASON_NONE, RAID0_STATUS_DETAIL_NONE,
            1U, RAID0_STATUS_DETAIL_NONE);
        return;
    }
    uint32_t failed = RAID0_STATUS_DETAIL_NONE;
    EFI_STATUS status = Raid0FlushMembers(&failed);
    Raid0ReleaseIo();
    Raid0PublishStatus(RAID0_STATE_ACTIVE, RAID0_REASON_NONE, RAID0_STATUS_DETAIL_NONE,
        EFI_ERROR(status) ? 1U : 0U, failed);
}

/* Address-taken callback keeps the image relocatable, as the AMI FFS layout requires. */
static EFI_EVENT_NOTIFY volatile mReadyCallback = OnReadyToBoot;

static uint32_t Raid0ReadConfig(EFI_BOOT_SERVICES *boot, EFI_RUNTIME_SERVICES *runtime,
    uint8_t **dataOut, size_t *sizeOut, int *present)
{
    *dataOut = NULL;
    *sizeOut = 0;
    *present = 0;
    uint32_t attributes = 0;
    size_t size = 0;
    EFI_STATUS status = runtime->GetVariable(mConfigName, &mRaidVariableGuid, &attributes, &size, NULL);
    if (status == EFI_NOT_FOUND) return RAID0_REASON_NONE;
    *present = 1;
    if (status != EFI_BUFFER_TOO_SMALL) return RAID0_REASON_CONFIG_READ;
    if (size == 0U || size > RAID0_MAX_CONFIG_SIZE) return RAID0_REASON_CONFIG_TOO_LARGE;
    uint8_t *buffer = NULL;
    if (boot->AllocatePool == NULL || boot->FreePool == NULL) return RAID0_REASON_SERVICES_UNSUPPORTED;
    if (EFI_ERROR(boot->AllocatePool(RAID0_EFI_BOOT_SERVICES_DATA, size, (void **)&buffer)) || buffer == NULL) {
        return RAID0_REASON_ALLOC_FAILED;
    }
    size_t actual = size;
    uint32_t actualAttributes = 0;
    status = runtime->GetVariable(mConfigName, &mRaidVariableGuid, &actualAttributes, &actual, buffer);
    if (EFI_ERROR(status)) {
        (void)boot->FreePool(buffer);
        return RAID0_REASON_CONFIG_READ;
    }
    if (actualAttributes != RAID0_VARIABLE_ATTRIBUTES) {
        (void)boot->FreePool(buffer);
        return RAID0_REASON_CONFIG_ATTRIBUTES;
    }
    if (actual == 0U || actual > size) {
        (void)boot->FreePool(buffer);
        return RAID0_REASON_CONFIG_READ;
    }
    *dataOut = buffer;
    *sizeOut = actual;
    return RAID0_REASON_NONE;
}

static uint32_t Raid0ResolveMembers(EFI_BOOT_SERVICES *boot, const uint8_t *config,
    const RAID0_CONFIG_VIEW *view, uint32_t *detail)
{
    EFI_HANDLE *handles = NULL;
    size_t handleCount = 0;
    EFI_STATUS status = boot->LocateHandleBuffer(RAID0_EFI_LOCATE_BY_PROTOCOL, &mBlockIoGuid, NULL,
        &handleCount, &handles);
    if (EFI_ERROR(status) || handles == NULL || handleCount == 0U) {
        if (handles != NULL) (void)boot->FreePool(handles);
        *detail = 0;
        return RAID0_REASON_MEMBER_NOT_FOUND;
    }

    uint32_t reason = RAID0_REASON_NONE;
    for (uint32_t i = 0; i < view->MemberCount && reason == RAID0_REASON_NONE; ++i) {
        const uint8_t *wanted = config + view->PathOffset[i];
        size_t wantedLength = view->PathLength[i];
        uint32_t matches = 0;
        EFI_HANDLE chosenHandle = NULL;
        EFI_BLOCK_IO_PROTOCOL *chosenIo = NULL;
        for (size_t j = 0; j < handleCount; ++j) {
            EFI_HANDLE handle = handles[j];
            if (handle == NULL || handle == mVirtualHandle) continue;
            void *blockIoInterface = NULL;
            if (EFI_ERROR(boot->HandleProtocol(handle, &mBlockIoGuid, &blockIoInterface)) ||
                blockIoInterface == NULL) continue;
            EFI_BLOCK_IO_PROTOCOL *blockIo = blockIoInterface;
            /* Never accept this driver's own virtual disk as a member. */
            if (blockIo == &mArray.Instance) continue;
            void *devicePath = NULL;
            if (EFI_ERROR(boot->HandleProtocol(handle, &mDevicePathGuid, &devicePath)) ||
                devicePath == NULL) continue;
            size_t devicePathLength = Raid0DevicePathLength(devicePath);
            if (devicePathLength != wantedLength) continue;
            if (!EqualBytes(devicePath, wanted, wantedLength)) continue;
            ++matches;
            chosenHandle = handle;
            chosenIo = blockIo;
        }
        if (matches == 0U) {
            *detail = i;
            reason = RAID0_REASON_MEMBER_NOT_FOUND;
        } else if (matches > 1U) {
            *detail = i;
            reason = RAID0_REASON_MEMBER_AMBIGUOUS;
        } else {
            for (uint32_t k = 0; k < i; ++k) {
                if (mArray.Member[k].Handle == chosenHandle || mArray.Member[k].BlockIo == chosenIo) {
                    *detail = i;
                    reason = RAID0_REASON_MEMBER_DUPLICATE;
                    break;
                }
            }
            if (reason == RAID0_REASON_NONE) {
                mArray.Member[i].Handle = chosenHandle;
                mArray.Member[i].BlockIo = chosenIo;
            }
        }
    }
    (void)boot->FreePool(handles);
    return reason;
}

static uint32_t Raid0PrepareArray(const uint8_t *config, const RAID0_CONFIG_VIEW *view, uint32_t *detail)
{
    (void)config;
    uint32_t expectedBlockSize = 0;
    uint64_t expectedLastBlock = 0;
    uint32_t virtualIoAlign = 0;
    uint64_t usablePerMember = 0;
    uint64_t totalBlocks = 0;
    int readOnlyConfig = (view->Flags & RAID0_CONFIG_FLAG_READ_ONLY) != 0U;

    for (uint32_t i = 0; i < view->MemberCount; ++i) {
        EFI_BLOCK_IO_PROTOCOL *io = mArray.Member[i].BlockIo;
        if (io == NULL || io->ReadBlocks == NULL || io->WriteBlocks == NULL ||
            io->FlushBlocks == NULL || io->Reset == NULL || io->Media == NULL) {
            *detail = i;
            return (io != NULL && io->Media == NULL) ? RAID0_REASON_MEMBER_NO_MEDIA : RAID0_REASON_MEMBER_CALLBACKS;
        }
        const EFI_BLOCK_IO_MEDIA *media = io->Media;
        if (!media->MediaPresent) {
            *detail = i;
            return RAID0_REASON_MEMBER_NO_MEDIA;
        }
        if (media->LogicalPartition) {
            *detail = i;
            return RAID0_REASON_MEMBER_NOT_WHOLE_DISK;
        }
        if (media->RemovableMedia) {
            *detail = i;
            return RAID0_REASON_MEMBER_REMOVABLE;
        }
        if (media->ReadOnly && !readOnlyConfig) {
            *detail = i;
            return RAID0_REASON_MEMBER_READ_ONLY;
        }
        uint32_t blockSize = media->BlockSize;
        if (blockSize < RAID0_MIN_BLOCK_SIZE || blockSize > RAID0_MAX_BLOCK_SIZE ||
            (blockSize & (blockSize - 1U)) != 0U) {
            *detail = i;
            return RAID0_REASON_MEMBER_BLOCK_SIZE;
        }
        uint32_t ioAlign = media->IoAlign;
        /* Slice offsets are multiples of BlockSize, so IoAlign above the
         * block size could misalign later slices of one request. Fail closed. */
        if (ioAlign != 0U && (ioAlign > blockSize || (ioAlign & (ioAlign - 1U)) != 0U)) {
            *detail = i;
            return RAID0_REASON_MEMBER_IO_ALIGN;
        }
        if ((uint64_t)view->StripeBlocks * blockSize > RAID0_MAX_STRIPE_BYTES) {
            *detail = i;
            return RAID0_REASON_STRIPE_TOO_LARGE;
        }
        if (media->LastBlock == UINT64_MAX) {
            *detail = i;
            return RAID0_REASON_MEMBER_CAPACITY;
        }
        uint64_t memberBlocks = media->LastBlock + 1U;
        if (memberBlocks < view->StripeBlocks) {
            *detail = i;
            return RAID0_REASON_MEMBER_CAPACITY;
        }
        if (i == 0U) {
            expectedBlockSize = blockSize;
            expectedLastBlock = media->LastBlock;
            usablePerMember = (memberBlocks / view->StripeBlocks) * view->StripeBlocks;
            if (usablePerMember == 0U || usablePerMember > UINT64_MAX / view->MemberCount) {
                *detail = i;
                return RAID0_REASON_MEMBER_CAPACITY;
            }
            totalBlocks = usablePerMember * view->MemberCount;
            virtualIoAlign = ioAlign;
        } else {
            if (blockSize != expectedBlockSize || media->LastBlock != expectedLastBlock) {
                *detail = i;
                return RAID0_REASON_GEOMETRY_MISMATCH;
            }
            if (ioAlign > virtualIoAlign) virtualIoAlign = ioAlign;
        }
        if (io == &mArray.Instance) {
            *detail = i;
            return RAID0_REASON_MEMBER_SELF;
        }
    }

    mArray.MemberCount = view->MemberCount;
    mArray.StripeBlocks = view->StripeBlocks;
    mArray.BlockSize = expectedBlockSize;
    mArray.IoAlign = virtualIoAlign;
    mArray.Flags = view->Flags;
    mArray.ConfigCrc32 = view->ConfigCrc32;
    mArray.UsableBlocksPerMember = usablePerMember;
    mArray.TotalBlocks = totalBlocks;

    uint32_t mediaId = view->ConfigCrc32 != 0U ? view->ConfigCrc32 : 0x52414944U;
    mArray.Media.MediaId = mediaId;
    mArray.Media.RemovableMedia = 0;
    mArray.Media.MediaPresent = 1;
    mArray.Media.LogicalPartition = 0;
    mArray.Media.ReadOnly = readOnlyConfig ? 1U : 0U;
    mArray.Media.WriteCaching = 0; /* write-through, no volatile cache */
    mArray.Media.BlockSize = expectedBlockSize;
    mArray.Media.IoAlign = virtualIoAlign;
    mArray.Media.LastBlock = totalBlocks - 1U;
    mArray.Media.LowestAlignedLba = 0;
    mArray.Media.LogicalBlocksPerPhysicalBlock = 1;
    mArray.Media.OptimalTransferLengthGranularity = 0;

    mArray.DevicePath.Type = RAID0_DP_MEDIA_TYPE;
    mArray.DevicePath.SubType = RAID0_DP_MEDIA_VENDOR_SUBTYPE;
    mArray.DevicePath.Length = RAID0_VENDOR_DP_LENGTH;
    CopyBytes(mArray.DevicePath.Guid, &mRaidDevicePathGuid, 16U);
    mArray.DevicePath.ConfigCrc32 = view->ConfigCrc32;
    mArray.DevicePath.MediaId = mediaId;
    mArray.DevicePath.EndType = RAID0_DP_END_TYPE;
    mArray.DevicePath.EndSubType = RAID0_DP_END_SUBTYPE;
    mArray.DevicePath.EndLength = 4U;

    mArray.Instance.Revision = RAID0_BLOCK_IO_REVISION2;
    mArray.Instance.Media = &mArray.Media;
    mArray.Instance.Reset = Raid0Reset;
    mArray.Instance.ReadBlocks = Raid0ReadBlocks;
    mArray.Instance.WriteBlocks = Raid0WriteBlocks;
    mArray.Instance.FlushBlocks = Raid0FlushBlocks;
    return RAID0_REASON_NONE;
}

static void Raid0PublishRejected(uint32_t reason, uint32_t detail)
{
    Raid0PublishStatus(RAID0_STATE_REJECTED, reason, detail, 0U, RAID0_STATUS_DETAIL_NONE);
}

EFI_STATUS EFIAPI Raid0Entry(EFI_HANDLE image, EFI_SYSTEM_TABLE *system)
{
    (void)image;
    if (system == NULL || system->BootServices == NULL || system->RuntimeServices == NULL) {
        return EFI_INVALID_PARAMETER;
    }
    EFI_BOOT_SERVICES *boot = system->BootServices;
    EFI_RUNTIME_SERVICES *runtime = system->RuntimeServices;
    if (runtime->GetVariable == NULL) return EFI_INVALID_PARAMETER;
    if (mArray.Active || mVirtualHandle != NULL || mReadyEvent != NULL) return RAID0_EFI_ALREADY_STARTED;

    Raid0ResetState();
    mRuntime = runtime;

    uint8_t *config = NULL;
    size_t configSize = 0;
    int present = 0;
    uint32_t reason = Raid0ReadConfig(boot, runtime, &config, &configSize, &present);
    if (!present) {
        mRuntime = NULL;
        return EFI_SUCCESS;
    }
    if (reason != RAID0_REASON_NONE) {
        Raid0PublishRejected(reason, RAID0_STATUS_DETAIL_NONE);
        mRuntime = NULL;
        if (reason == RAID0_REASON_ALLOC_FAILED) return EFI_OUT_OF_RESOURCES;
        if (reason == RAID0_REASON_SERVICES_UNSUPPORTED) return EFI_UNSUPPORTED;
        return EFI_SUCCESS;
    }

    RAID0_CONFIG_VIEW view;
    ZeroBytes(&view, sizeof(view));
    reason = Raid0ParseConfig(config, configSize, &view);
    if (reason == RAID0_REASON_NONE && (view.Flags & RAID0_CONFIG_FLAG_ENABLED) == 0U) {
        Raid0PublishStatus(RAID0_STATE_DISABLED, RAID0_REASON_NONE, RAID0_STATUS_DETAIL_NONE, 0U,
            RAID0_STATUS_DETAIL_NONE);
        if (boot->FreePool != NULL) (void)boot->FreePool(config);
        mRuntime = NULL;
        return EFI_SUCCESS;
    }
    if (reason == RAID0_REASON_NONE) {
        if (boot->LocateHandleBuffer == NULL || boot->HandleProtocol == NULL ||
            boot->InstallMultipleProtocolInterfaces == NULL ||
            boot->UninstallMultipleProtocolInterfaces == NULL ||
            boot->AllocatePool == NULL || boot->FreePool == NULL ||
            boot->CreateEventEx == NULL || boot->CloseEvent == NULL) {
            reason = RAID0_REASON_SERVICES_UNSUPPORTED;
        }
    }
    if (reason != RAID0_REASON_NONE) {
        Raid0PublishRejected(reason, RAID0_STATUS_DETAIL_NONE);
        if (boot->FreePool != NULL) (void)boot->FreePool(config);
        mRuntime = NULL;
        return reason == RAID0_REASON_SERVICES_UNSUPPORTED ? EFI_UNSUPPORTED : EFI_SUCCESS;
    }

    uint32_t detail = RAID0_STATUS_DETAIL_NONE;
    reason = Raid0ResolveMembers(boot, config, &view, &detail);
    if (reason == RAID0_REASON_NONE) reason = Raid0PrepareArray(config, &view, &detail);
    if (boot->FreePool != NULL) (void)boot->FreePool(config);
    if (reason != RAID0_REASON_NONE) {
        Raid0ResetState();
        Raid0PublishRejected(reason, detail);
        mRuntime = NULL;
        return EFI_SUCCESS;
    }

    EFI_EVENT event = NULL;
    EFI_STATUS status = boot->CreateEventEx(EVT_NOTIFY_SIGNAL, TPL_CALLBACK, mReadyCallback, boot,
        &mReadyToBootGuid, &event);
    if (EFI_ERROR(status) || event == NULL) {
        Raid0ResetState();
        Raid0PublishRejected(RAID0_REASON_EVENT_FAILED, RAID0_STATUS_DETAIL_NONE);
        mRuntime = NULL;
        return EFI_ERROR(status) ? status : EFI_DEVICE_ERROR;
    }

    EFI_HANDLE handle = NULL;
    mArray.Active = 1;
    status = boot->InstallMultipleProtocolInterfaces(&handle, &mBlockIoGuid, &mArray.Instance,
        &mDevicePathGuid, &mArray.DevicePath, (void *)0);
    if (EFI_ERROR(status) || handle == NULL) {
        (void)boot->CloseEvent(event);
        Raid0ResetState();
        Raid0PublishRejected(RAID0_REASON_INSTALL_FAILED, RAID0_STATUS_DETAIL_NONE);
        mRuntime = NULL;
        return EFI_ERROR(status) ? status : EFI_DEVICE_ERROR;
    }
    mReadyEvent = event;
    mVirtualHandle = handle;
    Raid0PublishStatus(RAID0_STATE_ACTIVE, RAID0_REASON_NONE, RAID0_STATUS_DETAIL_NONE, 0U,
        RAID0_STATUS_DETAIL_NONE);
    mRuntime = runtime;
    return EFI_SUCCESS;
}
