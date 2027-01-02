#ifndef XEONV3_RAID0_H
#define XEONV3_RAID0_H

/*
 * XeonV3 RAID0 firmware ABI.
 *
 * The NVRAM variable "XV3Raid0" (vendor GUID below) holds an explicit,
 * opt-in list of UEFI device paths that form one striped virtual disk.
 * Without a valid variable with RAID0_CONFIG_FLAG_ENABLED set the driver
 * does nothing. The layout is little-endian and byte-packed:
 *
 *   RAID0_CONFIG_HEADER (28 bytes)
 *   MemberCount x { PathLength:u16, Reserved:u16, Path[PathLength] }
 *   Crc32:u32 over all preceding bytes of the variable
 *
 * The NVRAM variable "XV3Raid0Status" (same GUID) holds RAID0_STATUS so the
 * last boot/resume outcome and final ReadyToBoot flush can be inspected.
 */

#define RAID0_CONFIG_MAGIC "XV3RAID0"
#define RAID0_CONFIG_MAGIC_SIZE 8U
#define RAID0_CONFIG_VERSION 1U
#define RAID0_CONFIG_HEADER_SIZE 28U
#define RAID0_MEMBER_ENTRY_HEADER_SIZE 4U
#define RAID0_CONFIG_TRAILER_SIZE 4U
#define RAID0_CONFIG_FLAG_ENABLED 0x00000001U
#define RAID0_CONFIG_FLAG_READ_ONLY 0x00000002U
#define RAID0_CONFIG_KNOWN_FLAGS (RAID0_CONFIG_FLAG_ENABLED | RAID0_CONFIG_FLAG_READ_ONLY)
#define RAID0_MIN_MEMBERS 2U
#define RAID0_MAX_MEMBERS 8U
#define RAID0_MIN_STRIPE_BLOCKS 8U
#define RAID0_MAX_STRIPE_BLOCKS 2048U
#define RAID0_MAX_STRIPE_BYTES (4U * 1024U * 1024U)
#define RAID0_MAX_MEMBER_PATH 256U
#define RAID0_MAX_CONFIG_SIZE (RAID0_CONFIG_HEADER_SIZE + \
    RAID0_MAX_MEMBERS * (RAID0_MEMBER_ENTRY_HEADER_SIZE + RAID0_MAX_MEMBER_PATH) + \
    RAID0_CONFIG_TRAILER_SIZE)
#define RAID0_MIN_BLOCK_SIZE 512U
#define RAID0_MAX_BLOCK_SIZE 4096U
#define RAID0_VARIABLE_ATTRIBUTES 7U /* non-volatile | boot service | runtime access */

#define RAID0_STATUS_MAGIC "XV3RAIDS"
#define RAID0_STATUS_MAGIC_SIZE 8U
#define RAID0_STATUS_VERSION 1U
#define RAID0_STATUS_SIZE 80U
#define RAID0_STATUS_DETAIL_NONE 0xFFFFFFFFU

#define RAID0_VARIABLE_GUID \
    {0x7d3a9c41U, 0x5e2bU, 0x4f18U, {0x9aU, 0x6cU, 0x52U, 0xd1U, 0x8eU, 0x47U, 0x30U, 0xb5U}}
#define RAID0_DEVICE_PATH_GUID \
    {0x2e6d1a54U, 0x8c3fU, 0x4b77U, {0xb1U, 0x0dU, 0x63U, 0x9aU, 0x55U, 0xf2U, 0x7cU, 0x18U}}

/* UEFI media vendor-defined device path node: Type 0x04, SubType 0x03. */
#define RAID0_DP_MEDIA_TYPE 0x04U
#define RAID0_DP_MEDIA_VENDOR_SUBTYPE 0x03U
#define RAID0_DP_END_TYPE 0x7FU
#define RAID0_DP_END_SUBTYPE 0xFFU
#define RAID0_VENDOR_DP_LENGTH (4U + 16U + 8U)
#define RAID0_DEVICE_PATH_SIZE (RAID0_VENDOR_DP_LENGTH + 4U)

#pragma pack(push, 1)
typedef struct {
    uint8_t Magic[RAID0_CONFIG_MAGIC_SIZE];
    uint16_t Version;
    uint16_t HeaderSize;
    uint32_t Flags;
    uint32_t StripeBlocks;
    uint16_t MemberCount;
    uint16_t Reserved;
    uint32_t TotalSize;
} RAID0_CONFIG_HEADER;

typedef struct {
    uint16_t PathLength;
    uint16_t Reserved;
} RAID0_MEMBER_ENTRY_HEADER;

typedef struct {
    uint8_t Magic[RAID0_STATUS_MAGIC_SIZE];
    uint16_t Version;
    uint16_t Size;
    uint32_t State;
    uint32_t Reason;
    uint32_t Detail;
    uint32_t ConfigCrc32;
    uint32_t Flags;
    uint32_t MediaId;
    uint32_t StripeBlocks;
    uint32_t BlockSize;
    uint32_t IoAlign;
    uint16_t MemberCount;
    uint16_t Reserved;
    uint64_t LastBlock;
    uint64_t UsableBlocksPerMember;
    uint32_t FlushResult;
    uint32_t FlushDetail;
    uint32_t Crc32;
} RAID0_STATUS;
#pragma pack(pop)

_Static_assert(sizeof(RAID0_CONFIG_HEADER) == RAID0_CONFIG_HEADER_SIZE, "RAID0 config header layout");
_Static_assert(sizeof(RAID0_MEMBER_ENTRY_HEADER) == RAID0_MEMBER_ENTRY_HEADER_SIZE, "RAID0 member entry layout");
_Static_assert(sizeof(RAID0_STATUS) == RAID0_STATUS_SIZE, "RAID0 status layout");
_Static_assert(RAID0_MAX_CONFIG_SIZE == 2112U, "RAID0 maximum variable size");

/* RAID0_STATUS.State */
enum {
    RAID0_STATE_INACTIVE = 0,
    RAID0_STATE_DISABLED = 1,
    RAID0_STATE_ACTIVE = 2,
    RAID0_STATE_REJECTED = 3
};

/* RAID0_STATUS.Reason */
enum {
    RAID0_REASON_NONE = 0,
    RAID0_REASON_CONFIG_READ = 1,
    RAID0_REASON_CONFIG_TOO_LARGE = 2,
    RAID0_REASON_CONFIG_ATTRIBUTES = 3,
    RAID0_REASON_CONFIG_TOO_SHORT = 4,
    RAID0_REASON_CONFIG_MAGIC = 5,
    RAID0_REASON_CONFIG_VERSION = 6,
    RAID0_REASON_CONFIG_HEADER_SIZE = 7,
    RAID0_REASON_CONFIG_RESERVED = 8,
    RAID0_REASON_CONFIG_FLAGS = 9,
    RAID0_REASON_CONFIG_STRIPE = 10,
    RAID0_REASON_CONFIG_MEMBER_COUNT = 11,
    RAID0_REASON_CONFIG_TOTAL_SIZE = 12,
    RAID0_REASON_CONFIG_CRC = 13,
    RAID0_REASON_CONFIG_ENTRY = 14,
    RAID0_REASON_CONFIG_DEVICE_PATH = 15,
    RAID0_REASON_CONFIG_SELF_REFERENCE = 16,
    RAID0_REASON_CONFIG_DUPLICATE_MEMBER = 17,
    RAID0_REASON_CONFIG_TRAILING_DATA = 18,
    RAID0_REASON_SERVICES_UNSUPPORTED = 19,
    RAID0_REASON_ALLOC_FAILED = 20,
    RAID0_REASON_MEMBER_NOT_FOUND = 21,
    RAID0_REASON_MEMBER_AMBIGUOUS = 22,
    RAID0_REASON_MEMBER_DUPLICATE = 23,
    RAID0_REASON_MEMBER_CALLBACKS = 24,
    RAID0_REASON_MEMBER_NO_MEDIA = 25,
    RAID0_REASON_MEMBER_NOT_WHOLE_DISK = 26,
    RAID0_REASON_MEMBER_REMOVABLE = 27,
    RAID0_REASON_MEMBER_BLOCK_SIZE = 28,
    RAID0_REASON_MEMBER_CAPACITY = 29,
    RAID0_REASON_MEMBER_READ_ONLY = 30,
    RAID0_REASON_MEMBER_IO_ALIGN = 31,
    RAID0_REASON_GEOMETRY_MISMATCH = 32,
    RAID0_REASON_STRIPE_TOO_LARGE = 33,
    RAID0_REASON_MEMBER_SELF = 34,
    RAID0_REASON_INSTALL_FAILED = 35,
    RAID0_REASON_EVENT_FAILED = 36
};

#endif
