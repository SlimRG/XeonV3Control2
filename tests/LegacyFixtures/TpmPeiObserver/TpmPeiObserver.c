/*
 * XeonV3Control2 TPM PEI route fixer + bounded diagnostics.
 *
 * The only hardware mutation in this PEIM is a fail-closed Wellsburg LPC Generic
 * Memory Range (LGMR, D31:F0 + 98h) fallback.  Intel C610 documents LGMR as one
 * 64 KiB memory range forwarded as standard LPC Memory cycles.  On the verified
 * F8D Plus, the stock descriptor already selects TPM-on-LPC, but FED40000h still
 * returns all ones and ESP32 sees no correlated LPC transaction.  This PEIM can
 * therefore map FED40000h-FED4FFFFh through LGMR as an experimental fallback.
 *
 * Safety boundary:
 * - exact Wellsburg LPC ID and PCI segment 0 are required;
 * - an already-enabled LGMR at another base is treated as a conflict and is never
 *   stolen;
 * - only D31:F0 +98h is written; LT_CONTROL, IO-SAD, RCBA security registers,
 *   soft straps, SPI flash, TPM locality and NVRAM are never written;
 * - write/readback mismatch triggers a best-effort rollback to the original LGMR;
 * - the Stage 26 four-read pre-latch LT_CONTROL observation remains bounded and
 *   is retained as evidence only.
 *
 * Trace ABI v6 adds explicit route-fix before/after/status fields.
 */

typedef unsigned char      UINT8;
typedef unsigned short     UINT16;
typedef unsigned int       UINT32;
typedef unsigned long long UINT64;
typedef unsigned int       UINTN;
typedef unsigned int       EFI_STATUS;
typedef void               VOID;
typedef void*              EFI_PEI_FILE_HANDLE;

#define EFIAPI __attribute__((cdecl))
#define EFI_SUCCESS 0U
#define EFI_ERROR(Status) (((Status) & 0x80000000U) != 0U)
#define EFI_NOT_READY 0x80000006U
#define EFI_NOT_FOUND 0x8000000EU

#define EFI_HOB_TYPE_GUID_EXTENSION 0x0004U

#define EFI_PEI_PPI_DESCRIPTOR_NOTIFY_CALLBACK 0x00000020U
#define EFI_PEI_PPI_DESCRIPTOR_NOTIFY_DISPATCH 0x00000040U
#define EFI_PEI_PPI_DESCRIPTOR_TERMINATE_LIST  0x80000000U

#define TPM_TIS_BASE 0xFED40000U
#define TPM_LOCALITY_COUNT 5U
#define TPM_LOCALITY_STRIDE 0x1000U

/* Grantley/Wellsburg XTPM decode path recovered from the actual firmware.
 * In both the clean Huananzhi X9F8P012 PchInitPeim and all supplied ASUS
 * Z10PA-D8 PchInitPeim versions, policy byte +0x44 == 1 gates
 * RCBA + 0x232C bit 3 after the Wellsburg revision classifier accepts the PCH.
 * Stage 9 observes this state only; it never writes the register or policy. */
#define PCH_RCBA_DEFAULT_BASE       0xFED1C000U
#define PCH_RCBA_BASE_MASK          0xFFFFC000U
#define PCH_RCBA_XTPM_CONTROL       0x232CU
#define XTPM_SNAPSHOT_READ          (1U << 0)
#define XTPM_SNAPSHOT_PCI_RCBA      (1U << 1)
#define XTPM_SNAPSHOT_DEFAULT_RCBA  (1U << 2)
#define XTPM_SNAPSHOT_POLICY_KNOWN  (1U << 3)
#define XTPM_SNAPSHOT_POLICY_ENABLE (1U << 4)

#define TRACE_SIGNATURE 0x31545050U /* "PPT1" */
#define TRACE_VERSION 6U
#define TRACE_MAX_STAGES 8U
#define POLICY_SNAPSHOT_BYTES 72U
#define POLICY_SNAPSHOT_FLAG_OBSERVED_PPI (1U << 0)
#define POLICY_SNAPSHOT_FLAG_LOCATED_PPI  (1U << 1)

#define POLICY_CHILD_COUNT 13U
#define POLICY_CHILD_DATA_BYTES 383U

#define POLICY_CHILD_0C_SIZE 1U
#define POLICY_CHILD_10_SIZE 8U
#define POLICY_CHILD_10_00_SIZE 3U
#define POLICY_CHILD_10_04_SIZE 2U
#define POLICY_CHILD_14_SIZE 8U
#define POLICY_CHILD_1C_SIZE 8U
#define POLICY_CHILD_1C_04_SIZE 37U
#define POLICY_CHILD_20_SIZE 8U
#define POLICY_CHILD_20_04_SIZE 37U
#define POLICY_CHILD_34_SIZE 32U
#define POLICY_CHILD_38_SIZE 3U
#define POLICY_CHILD_3C_SIZE 8U
#define POLICY_CHILD_40_SIZE 228U

#define POLICY_CHILD_0C_DATA_OFFSET 0U
#define POLICY_CHILD_10_DATA_OFFSET 1U
#define POLICY_CHILD_10_00_DATA_OFFSET 9U
#define POLICY_CHILD_10_04_DATA_OFFSET 12U
#define POLICY_CHILD_14_DATA_OFFSET 14U
#define POLICY_CHILD_1C_DATA_OFFSET 22U
#define POLICY_CHILD_1C_04_DATA_OFFSET 30U
#define POLICY_CHILD_20_DATA_OFFSET 67U
#define POLICY_CHILD_20_04_DATA_OFFSET 75U
#define POLICY_CHILD_34_DATA_OFFSET 112U
#define POLICY_CHILD_38_DATA_OFFSET 144U
#define POLICY_CHILD_3C_DATA_OFFSET 147U
#define POLICY_CHILD_40_DATA_OFFSET 155U

#define STAGE_OBSERVER_ENTRY        0U
#define STAGE_PCH_PLATFORM_POLICY   1U
#define STAGE_PCH_INIT              2U
#define STAGE_PEI_TPM_PPI2          3U
#define STAGE_PEI_TCG_PPI           4U
#define STAGE_PCI_CFG2_READY         6U

#define PCI_BUS 0U
#define PCI_DEVICE 31U
#define PCI_FUNCTION 0U
#define PCI_LGMR_OFFSET 0x98U
#define WELLSBURG_8D40 0x8D408086U
#define WELLSBURG_8D44 0x8D448086U
#define WELLSBURG_8D47 0x8D478086U
#define TPM_LGMR_BASE 0xFED40000U
#define TPM_LGMR_VALUE (TPM_LGMR_BASE | 1U)
#define LGMR_BASE_MASK 0xFFFF0000U
#define LGMR_RESERVED_MASK 0x0000FFFEU
#define LGMR_ENABLE 1U

#define ROUTE_FIX_ATTEMPTED       (1U << 0)
#define ROUTE_FIX_WELLSBURG       (1U << 1)
#define ROUTE_FIX_LGMR_READ       (1U << 2)
#define ROUTE_FIX_CONFLICT        (1U << 3)
#define ROUTE_FIX_ELIGIBLE        (1U << 4)
#define ROUTE_FIX_WRITE_ISSUED    (1U << 5)
#define ROUTE_FIX_READBACK_OK     (1U << 6)
#define ROUTE_FIX_TPM_RESPONDED   (1U << 7)
#define ROUTE_FIX_ALREADY_ACTIVE  (1U << 8)
#define ROUTE_FIX_WRITE_FAILED    (1U << 9)
#define ROUTE_FIX_ROLLBACK_TRIED  (1U << 10)
#define ROUTE_FIX_ROLLBACK_OK     (1U << 11)
#define ROUTE_FIX_PRIOR_WRITE_OWNED (1U << 12)
#define ROUTE_FIX_REVERTED_NO_RESPONSE (1U << 13)
#define ROUTE_FIX_NOT_NEEDED      (1U << 14)

/* Stage 25/26 bounded pre-latch path for the exact F8D Plus/Grantley topology. */
#define LEGACY_IIO_BUS                 0x00U
#define IIO_DEVICE5                    5U
#define IIO_DEVICE5_FUNCTION           0U
#define IIO_CPUBUSNO_OFFSET            0x108U
#define EXPECTED_LEGACY_UNCORE_BUS     0x7FU
#define IOSAD_DEVICE                   15U
#define IOSAD_FUNCTION                 5U
#define IOSAD_LT_CONTROL_OFFSET        0x0D0U
#define IOSAD_HSX_VENDOR_DEVICE        0x2FFD8086U
#define IOSAD_BDX_VENDOR_DEVICE        0x6FFD8086U

/* High bits of the existing v4 XtpmSnapshotFlags carry Stage 25/26 data. */
#define PRELATCH_ATTEMPTED             (1U << 8)
#define PRELATCH_ROOT_ID_READ           (1U << 9)
#define PRELATCH_ROOT_ID_VALID          (1U << 10)
#define PRELATCH_CPUBUSNO_READ          (1U << 11)
#define PRELATCH_CPUBUSNO_VALID         (1U << 12)
#define PRELATCH_IOSAD_ID_READ          (1U << 13)
#define PRELATCH_IOSAD_ID_VALID         (1U << 14)
#define PRELATCH_LT_CONTROL_READ        (1U << 15)
#define PRELATCH_UNCORE_BUS_SHIFT       16U
#define PRELATCH_LT_CONTROL_SHIFT       24U

#define PCI_WIDTH_UINT8 0U
#define PCI_WIDTH_UINT16 1U
#define PCI_WIDTH_UINT32 2U

#pragma pack(push, 1)
typedef struct {
    UINT32 Data1;
    UINT16 Data2;
    UINT16 Data3;
    UINT8 Data4[8];
} EFI_GUID;
#pragma pack(pop)

typedef struct {
    UINT64 Signature;
    UINT32 Revision;
    UINT32 HeaderSize;
    UINT32 CRC32;
    UINT32 Reserved;
} EFI_TABLE_HEADER;

typedef struct _EFI_PEI_SERVICES EFI_PEI_SERVICES;
typedef struct _EFI_PEI_PPI_DESCRIPTOR EFI_PEI_PPI_DESCRIPTOR;
typedef struct _EFI_PEI_NOTIFY_DESCRIPTOR EFI_PEI_NOTIFY_DESCRIPTOR;
typedef struct _EFI_PEI_PCI_CFG2_PPI EFI_PEI_PCI_CFG2_PPI;

typedef EFI_STATUS (EFIAPI *EFI_PEIM_NOTIFY_ENTRY_POINT)(
    EFI_PEI_SERVICES **PeiServices,
    EFI_PEI_NOTIFY_DESCRIPTOR *NotifyDescriptor,
    VOID *Ppi);

struct _EFI_PEI_NOTIFY_DESCRIPTOR {
    UINTN Flags;
    EFI_GUID *Guid;
    EFI_PEIM_NOTIFY_ENTRY_POINT Notify;
};

struct _EFI_PEI_PPI_DESCRIPTOR {
    UINTN Flags;
    EFI_GUID *Guid;
    VOID *Ppi;
};

typedef EFI_STATUS (EFIAPI *EFI_PEI_INSTALL_PPI)(
    const EFI_PEI_SERVICES **PeiServices,
    const EFI_PEI_PPI_DESCRIPTOR *PpiList);
typedef EFI_STATUS (EFIAPI *EFI_PEI_REINSTALL_PPI)(
    const EFI_PEI_SERVICES **PeiServices,
    const EFI_PEI_PPI_DESCRIPTOR *OldPpi,
    const EFI_PEI_PPI_DESCRIPTOR *NewPpi);
typedef EFI_STATUS (EFIAPI *EFI_PEI_LOCATE_PPI)(
    const EFI_PEI_SERVICES **PeiServices,
    const EFI_GUID *Guid,
    UINTN Instance,
    EFI_PEI_PPI_DESCRIPTOR **PpiDescriptor,
    VOID **Ppi);
typedef EFI_STATUS (EFIAPI *EFI_PEI_NOTIFY_PPI)(
    const EFI_PEI_SERVICES **PeiServices,
    const EFI_PEI_NOTIFY_DESCRIPTOR *NotifyList);
typedef EFI_STATUS (EFIAPI *EFI_PEI_GET_BOOT_MODE)(
    const EFI_PEI_SERVICES **PeiServices, UINT32 *BootMode);
typedef EFI_STATUS (EFIAPI *EFI_PEI_SET_BOOT_MODE)(
    const EFI_PEI_SERVICES **PeiServices, UINT32 BootMode);
typedef EFI_STATUS (EFIAPI *EFI_PEI_GET_HOB_LIST)(
    const EFI_PEI_SERVICES **PeiServices, VOID **HobList);
typedef EFI_STATUS (EFIAPI *EFI_PEI_CREATE_HOB)(
    const EFI_PEI_SERVICES **PeiServices,
    UINT16 Type,
    UINT16 Length,
    VOID **Hob);

struct _EFI_PEI_SERVICES {
    EFI_TABLE_HEADER Hdr;
    EFI_PEI_INSTALL_PPI InstallPpi;
    EFI_PEI_REINSTALL_PPI ReInstallPpi;
    EFI_PEI_LOCATE_PPI LocatePpi;
    EFI_PEI_NOTIFY_PPI NotifyPpi;
    EFI_PEI_GET_BOOT_MODE GetBootMode;
    EFI_PEI_SET_BOOT_MODE SetBootMode;
    EFI_PEI_GET_HOB_LIST GetHobList;
    EFI_PEI_CREATE_HOB CreateHob;
};

typedef enum {
    EfiPeiPciCfgWidthUint8 = 0,
    EfiPeiPciCfgWidthUint16 = 1,
    EfiPeiPciCfgWidthUint32 = 2,
    EfiPeiPciCfgWidthUint64 = 3
} EFI_PEI_PCI_CFG_PPI_WIDTH;

typedef EFI_STATUS (EFIAPI *EFI_PEI_PCI_CFG2_PPI_IO)(
    const EFI_PEI_SERVICES **PeiServices,
    const EFI_PEI_PCI_CFG2_PPI *This,
    EFI_PEI_PCI_CFG_PPI_WIDTH Width,
    UINT64 Address,
    VOID *Buffer);
typedef EFI_STATUS (EFIAPI *EFI_PEI_PCI_CFG2_PPI_RW)(
    const EFI_PEI_SERVICES **PeiServices,
    const EFI_PEI_PCI_CFG2_PPI *This,
    EFI_PEI_PCI_CFG_PPI_WIDTH Width,
    UINT64 Address,
    VOID *SetBits,
    VOID *ClearBits);

struct _EFI_PEI_PCI_CFG2_PPI {
    EFI_PEI_PCI_CFG2_PPI_IO Read;
    EFI_PEI_PCI_CFG2_PPI_IO Write;
    EFI_PEI_PCI_CFG2_PPI_RW Modify;
    UINT16 Segment;
};

typedef struct {
    UINT16 HobType;
    UINT16 HobLength;
    UINT32 Reserved;
} EFI_HOB_GENERIC_HEADER;

typedef struct {
    EFI_HOB_GENERIC_HEADER Header;
    EFI_GUID Name;
} EFI_HOB_GUID_TYPE;

#pragma pack(push, 1)
typedef struct {
    UINT8 Access;
    UINT8 Rid;
    UINT16 Reserved;
    UINT32 Status;
    UINT32 DidVid;
    UINT32 InterfaceId;
} PEI_TPM_LOCALITY;

typedef struct {
    UINT32 Signature;
    UINT16 Version;
    UINT16 Size;
    UINT32 Stage;
    UINT32 Sequence;
    UINT32 ObservedPpi;
    UINT32 PciCfg2LocateStatus;
    UINT16 PciSegment;
    UINT16 Reserved0;
    UINT32 LpcReadStatusMask;
    UINT32 LpcVidDid;
    UINT16 LpcIoDecode80;
    UINT16 LpcEnable82;
    UINT32 Gen1Decode84;
    UINT32 Gen2Decode88;
    UINT32 Gen3Decode8C;
    UINT32 Gen4Decode90;
    UINT32 Lgmr98;
    UINT32 RcbaF0;
    UINT32 LocalityReadableMask;
    UINT32 LocalityRespondingMask;
    PEI_TPM_LOCALITY Localities[TPM_LOCALITY_COUNT];
    UINT32 PolicyLocateStatus;
    UINT32 PolicyPpi;
    UINT16 PolicySnapshotBytes;
    UINT16 PolicySnapshotFlags;
    UINT32 PolicySnapshotHash;
    UINT8 PolicySnapshot[POLICY_SNAPSHOT_BYTES];
    UINT32 PolicyChildSnapshotMask;
    UINT32 PolicyChildSnapshotHash;
    UINT32 PolicyChildAddresses[POLICY_CHILD_COUNT];
    UINT32 PolicyChildHashes[POLICY_CHILD_COUNT];
    UINT8 PolicyChildSnapshot[POLICY_CHILD_DATA_BYTES];
    UINT8 PolicyChildReserved;
    UINT32 XtpmControl232C;
    UINT32 XtpmSnapshotFlags;
    UINT32 RouteFixFlags;
    UINT32 RouteFixLgmrBefore;
    UINT32 RouteFixLgmrRequested;
    UINT32 RouteFixLgmrAfter;
    UINT32 RouteFixTpmDidVidAfter;
    UINT32 RouteFixInterfaceIdAfter;
    UINT32 RouteFixStatus;
} PEI_TPM_TRACE_RECORD;
#pragma pack(pop)

_Static_assert(sizeof(PEI_TPM_TRACE_RECORD) == 772U, "Unexpected PEI trace layout");

#define EFI_PEI_PCI_CFG_ADDRESS(bus,dev,func,reg) \
    ((((UINT64)(bus)) << 24) | (((UINT64)(dev)) << 16) | \
     (((UINT64)(func)) << 8) | \
     (((UINT64)(reg) < 256ULL) ? (UINT64)(reg) : ((UINT64)(reg) << 32)))

static const EFI_GUID gPchPlatformPolicyPpiGuid =
    {0x15344673U,0xd365U,0x4be2U,{0x85U,0x13U,0x14U,0x97U,0xccU,0x07U,0x61U,0x1dU}};
static const EFI_GUID gPchInitPpiGuid =
    {0x09ea894aU,0xbe0dU,0x4230U,{0xa0U,0x03U,0xedU,0xc6U,0x93U,0xb4U,0x8eU,0x95U}};
static const EFI_GUID gPeiTpmPpi2Guid =
    {0xca4853f4U,0xe94bU,0x42b4U,{0x86U,0x42U,0xcdU,0xe2U,0x8aU,0x7fU,0xacU,0x2dU}};
static const EFI_GUID gPeiTcgPpiGuid =
    {0x177d39d2U,0x43b8U,0x40c8U,{0x9aU,0xe1U,0x3cU,0x51U,0x98U,0xd6U,0x94U,0x1eU}};
static const EFI_GUID gPciCfg2PpiGuid =
    {0x057a449aU,0x1fdcU,0x4c06U,{0xbfU,0xc9U,0xf5U,0x3fU,0x6aU,0x99U,0xbbU,0x92U}};

/* GUID tagging PEI trace HOBs. Must match the bundled DXE v6 collector. */
static const EFI_GUID gTraceHobGuid =
    {0x8b68d6e2U,0xf23dU,0x48a7U,{0x9eU,0xc8U,0x45U,0xa8U,0x4cU,0x5fU,0xa1U,0x73U}};

static int GuidEqual(const EFI_GUID *a, const EFI_GUID *b)
{
    const UINT8 *x = (const UINT8*)a;
    const UINT8 *y = (const UINT8*)b;
    UINTN i;
    for (i = 0; i < 16U; ++i) {
        if (x[i] != y[i]) return 0;
    }
    return 1;
}

static UINT8 Mmio8(UINT32 address)
{
    return *(volatile UINT8*)(UINTN)address;
}

static UINT32 Mmio32(UINT32 address)
{
    return *(volatile UINT32*)(UINTN)address;
}

static int LocalityLooksPresent(const PEI_TPM_LOCALITY *loc)
{
    if (loc->DidVid != 0xFFFFFFFFU && loc->DidVid != 0U) return 1;
    if (loc->InterfaceId != 0xFFFFFFFFU && loc->InterfaceId != 0U) return 1;
    if (loc->Access != 0xFFU && loc->Access != 0U) return 1;
    return 0;
}

static UINT32 Fnv1a32(const UINT8 *data, UINTN bytes)
{
    UINT32 hash = 2166136261U;
    UINTN i;
    for (i = 0; i < bytes; ++i) {
        hash ^= data[i];
        hash *= 16777619U;
    }
    return hash;
}

static void CaptureXtpmState(UINT32 stage, PEI_TPM_TRACE_RECORD *rec)
{
    UINT32 rcbaBase = 0U;

    rec->XtpmControl232C = 0xFFFFFFFFU;
    rec->XtpmSnapshotFlags &= ~0x1FU;

    if (rec->PolicySnapshotBytes > 0x44U) {
        rec->XtpmSnapshotFlags |= XTPM_SNAPSHOT_POLICY_KNOWN;
        if (rec->PolicySnapshot[0x44U] == 1U) {
            rec->XtpmSnapshotFlags |= XTPM_SNAPSHOT_POLICY_ENABLE;
        }
    }

    if ((rec->LpcReadStatusMask & (1U << 8)) != 0U &&
        rec->RcbaF0 != 0U && rec->RcbaF0 != 0xFFFFFFFFU &&
        (rec->RcbaF0 & 1U) != 0U) {
        rcbaBase = rec->RcbaF0 & PCH_RCBA_BASE_MASK;
        rec->XtpmSnapshotFlags |= XTPM_SNAPSHOT_PCI_RCBA;
    } else if (stage >= STAGE_PCH_PLATFORM_POLICY) {
        /* In the PCH_INIT callback PCI_CFG2 is not locatable on this AMI X99
         * firmware.  The verified F8D Plus policy and D31:F0 RCBA use the
         * architectural FED1C000h base, so use it only as a read-only fallback. */
        rcbaBase = PCH_RCBA_DEFAULT_BASE;
        rec->XtpmSnapshotFlags |= XTPM_SNAPSHOT_DEFAULT_RCBA;
    }

    if (rcbaBase != 0U) {
        rec->XtpmControl232C = Mmio32(rcbaBase + PCH_RCBA_XTPM_CONTROL);
        rec->XtpmSnapshotFlags |= XTPM_SNAPSHOT_READ;
    }
}

static void CapturePolicySnapshot(
    const EFI_PEI_SERVICES **PeiServices,
    const EFI_PEI_SERVICES *svc,
    UINT32 stage,
    VOID *observedPpi,
    PEI_TPM_TRACE_RECORD *rec)
{
    VOID *policy = (VOID*)0;
    EFI_STATUS st = EFI_NOT_READY;
    UINTN i;

    rec->PolicyLocateStatus = EFI_NOT_READY;
    if (stage == STAGE_PCH_PLATFORM_POLICY && observedPpi != (VOID*)0) {
        policy = observedPpi;
        st = EFI_SUCCESS;
        rec->PolicySnapshotFlags |= POLICY_SNAPSHOT_FLAG_OBSERVED_PPI;
    } else if (svc->LocatePpi != (VOID*)0) {
        st = svc->LocatePpi(
            PeiServices,
            &gPchPlatformPolicyPpiGuid,
            0U,
            (EFI_PEI_PPI_DESCRIPTOR**)0,
            &policy);
        if (!EFI_ERROR(st) && policy != (VOID*)0) {
            rec->PolicySnapshotFlags |= POLICY_SNAPSHOT_FLAG_LOCATED_PPI;
        }
    }

    rec->PolicyLocateStatus = st;
    rec->PolicyPpi = (UINT32)(UINTN)policy;
    if (EFI_ERROR(st) || policy == (VOID*)0) return;

    for (i = 0; i < POLICY_SNAPSHOT_BYTES; ++i) {
        rec->PolicySnapshot[i] = ((volatile UINT8*)policy)[i];
    }
    rec->PolicySnapshotBytes = (UINT16)POLICY_SNAPSHOT_BYTES;
    rec->PolicySnapshotHash = Fnv1a32(rec->PolicySnapshot, POLICY_SNAPSHOT_BYTES);
}


static UINT32 ReadUnaligned32(const volatile UINT8 *address)
{
    UINT32 value = 0U;
    value |= (UINT32)address[0];
    value |= (UINT32)address[1] << 8;
    value |= (UINT32)address[2] << 16;
    value |= (UINT32)address[3] << 24;
    return value;
}

static int PolicyPointerLooksUsable(UINT32 address, UINT32 bytes)
{
    if (address < 0x00100000U || bytes == 0U) return 0;
    if (address > 0xFFF00000U) return 0;
    if (address > 0xFFFFFFFFU - bytes) return 0;
    return 1;
}

static void CopyPolicyChild(
    PEI_TPM_TRACE_RECORD *rec,
    UINT32 index,
    UINT32 address,
    UINT32 bytes,
    UINT32 dataOffset)
{
    UINT32 i;
    UINT32 hash;

    if (index >= POLICY_CHILD_COUNT ||
        dataOffset > POLICY_CHILD_DATA_BYTES ||
        bytes > POLICY_CHILD_DATA_BYTES - dataOffset) {
        return;
    }

    rec->PolicyChildAddresses[index] = address;
    if (!PolicyPointerLooksUsable(address, bytes)) return;

    for (i = 0; i < bytes; ++i) {
        rec->PolicyChildSnapshot[dataOffset + i] =
            ((volatile UINT8*)(UINTN)address)[i];
    }

    hash = Fnv1a32(&rec->PolicyChildSnapshot[dataOffset], bytes);
    rec->PolicyChildHashes[index] = hash;
    rec->PolicyChildSnapshotMask |= (1U << index);
}

static void CapturePolicyChildren(
    UINT32 stage,
    PEI_TPM_TRACE_RECORD *rec)
{
    const volatile UINT8 *policy;
    UINT32 p0c, p10, p14, p1c, p20, p34, p38, p3c, p40;
    UINT32 p10_00 = 0U;
    UINT32 p10_04 = 0U;
    UINT32 p1c_04 = 0U;
    UINT32 p20_04 = 0U;

    /*
     * Only dereference children at the exact PCH_PLATFORM_POLICY_PPI
     * notification.  Static reverse engineering of SYSTEM and ASUS proves the
     * allocation sizes used below.  We intentionally do not chase these
     * pointers after temporary-memory migration.
     */
    if (stage != STAGE_PCH_PLATFORM_POLICY ||
        rec->PolicySnapshotBytes != POLICY_SNAPSHOT_BYTES ||
        !PolicyPointerLooksUsable(rec->PolicyPpi, POLICY_SNAPSHOT_BYTES)) {
        return;
    }

    policy = (const volatile UINT8*)(UINTN)rec->PolicyPpi;
    p0c = ReadUnaligned32(policy + 0x0CU);
    p10 = ReadUnaligned32(policy + 0x10U);
    p14 = ReadUnaligned32(policy + 0x14U);
    p1c = ReadUnaligned32(policy + 0x1CU);
    p20 = ReadUnaligned32(policy + 0x20U);
    p34 = ReadUnaligned32(policy + 0x34U);
    p38 = ReadUnaligned32(policy + 0x38U);
    p3c = ReadUnaligned32(policy + 0x3CU);
    p40 = ReadUnaligned32(policy + 0x40U);

    if (PolicyPointerLooksUsable(p10, POLICY_CHILD_10_SIZE)) {
        p10_00 = ReadUnaligned32((const volatile UINT8*)(UINTN)p10);
        p10_04 = ReadUnaligned32((const volatile UINT8*)(UINTN)p10 + 4U);
    }
    if (PolicyPointerLooksUsable(p1c, POLICY_CHILD_1C_SIZE)) {
        p1c_04 = ReadUnaligned32((const volatile UINT8*)(UINTN)p1c + 4U);
    }
    if (PolicyPointerLooksUsable(p20, POLICY_CHILD_20_SIZE)) {
        p20_04 = ReadUnaligned32((const volatile UINT8*)(UINTN)p20 + 4U);
    }

    CopyPolicyChild(rec, 0U,  p0c,    POLICY_CHILD_0C_SIZE,    POLICY_CHILD_0C_DATA_OFFSET);
    CopyPolicyChild(rec, 1U,  p10,    POLICY_CHILD_10_SIZE,    POLICY_CHILD_10_DATA_OFFSET);
    CopyPolicyChild(rec, 2U,  p10_00, POLICY_CHILD_10_00_SIZE, POLICY_CHILD_10_00_DATA_OFFSET);
    CopyPolicyChild(rec, 3U,  p10_04, POLICY_CHILD_10_04_SIZE, POLICY_CHILD_10_04_DATA_OFFSET);
    CopyPolicyChild(rec, 4U,  p14,    POLICY_CHILD_14_SIZE,    POLICY_CHILD_14_DATA_OFFSET);
    CopyPolicyChild(rec, 5U,  p1c,    POLICY_CHILD_1C_SIZE,    POLICY_CHILD_1C_DATA_OFFSET);
    CopyPolicyChild(rec, 6U,  p1c_04, POLICY_CHILD_1C_04_SIZE, POLICY_CHILD_1C_04_DATA_OFFSET);
    CopyPolicyChild(rec, 7U,  p20,    POLICY_CHILD_20_SIZE,    POLICY_CHILD_20_DATA_OFFSET);
    CopyPolicyChild(rec, 8U,  p20_04, POLICY_CHILD_20_04_SIZE, POLICY_CHILD_20_04_DATA_OFFSET);
    CopyPolicyChild(rec, 9U,  p34,    POLICY_CHILD_34_SIZE,    POLICY_CHILD_34_DATA_OFFSET);
    CopyPolicyChild(rec, 10U, p38,    POLICY_CHILD_38_SIZE,    POLICY_CHILD_38_DATA_OFFSET);
    CopyPolicyChild(rec, 11U, p3c,    POLICY_CHILD_3C_SIZE,    POLICY_CHILD_3C_DATA_OFFSET);
    CopyPolicyChild(rec, 12U, p40,    POLICY_CHILD_40_SIZE,    POLICY_CHILD_40_DATA_OFFSET);

    rec->PolicyChildSnapshotHash =
        Fnv1a32(rec->PolicyChildSnapshot, POLICY_CHILD_DATA_BYTES);
}

static EFI_STATUS PciRead(
    const EFI_PEI_SERVICES **PeiServices,
    EFI_PEI_PCI_CFG2_PPI *pci,
    EFI_PEI_PCI_CFG_PPI_WIDTH width,
    UINT32 reg,
    VOID *buffer)
{
    if (pci == (VOID*)0 || pci->Read == (VOID*)0) return EFI_NOT_READY;
    return pci->Read(
        PeiServices,
        pci,
        width,
        EFI_PEI_PCI_CFG_ADDRESS(PCI_BUS, PCI_DEVICE, PCI_FUNCTION, reg),
        buffer);
}

static int IsWellsburgLpc(UINT32 id)
{
    return id == WELLSBURG_8D40 || id == WELLSBURG_8D44 || id == WELLSBURG_8D47;
}

static int LgmrConflicts(UINT32 value)
{
    if ((value & LGMR_RESERVED_MASK) != 0U) return 1;
    return (value & LGMR_ENABLE) != 0U && (value & LGMR_BASE_MASK) != TPM_LGMR_BASE;
}

static int TpmIdentityResponds(UINT32 didVid, UINT32 interfaceId)
{
    return (didVid != 0U && didVid != 0xFFFFFFFFU) ||
        (interfaceId != 0U && interfaceId != 0xFFFFFFFFU);
}

static int FindOwnedLgmrBaseline(
    const EFI_PEI_SERVICES **PeiServices,
    UINT32 *baseline)
{
    VOID *list = (VOID*)0;
    UINT8 *cursor;
    UINT32 visited;
    UINT32 ownedBaseline = 0xFFFFFFFFU;
    int owned = 0;

    if (baseline != (VOID*)0) *baseline = 0xFFFFFFFFU;
    if (PeiServices == (VOID*)0 || *PeiServices == (VOID*)0 ||
        (*PeiServices)->GetHobList == (VOID*)0 ||
        EFI_ERROR((*PeiServices)->GetHobList(PeiServices, &list)) ||
        list == (VOID*)0) {
        return 0;
    }

    cursor = (UINT8*)list;
    for (visited = 0U; visited < 4096U; ++visited) {
        EFI_HOB_GENERIC_HEADER *header = (EFI_HOB_GENERIC_HEADER*)cursor;
        if (header->HobType == 0xFFFFU) break;
        if (header->HobLength < sizeof(*header) || (header->HobLength & 7U) != 0U) return 0;

        if (header->HobType == EFI_HOB_TYPE_GUID_EXTENSION &&
            header->HobLength >= sizeof(EFI_HOB_GUID_TYPE) + sizeof(PEI_TPM_TRACE_RECORD) &&
            GuidEqual(&((EFI_HOB_GUID_TYPE*)cursor)->Name, &gTraceHobGuid)) {
            PEI_TPM_TRACE_RECORD *old =
                (PEI_TPM_TRACE_RECORD*)(cursor + sizeof(EFI_HOB_GUID_TYPE));
            if (old->Signature == TRACE_SIGNATURE &&
                old->Version == TRACE_VERSION &&
                old->Size == sizeof(PEI_TPM_TRACE_RECORD)) {
                if ((old->RouteFixFlags & (ROUTE_FIX_WRITE_ISSUED | ROUTE_FIX_READBACK_OK)) ==
                        (ROUTE_FIX_WRITE_ISSUED | ROUTE_FIX_READBACK_OK) &&
                    old->RouteFixLgmrBefore != TPM_LGMR_VALUE &&
                    old->RouteFixLgmrAfter == TPM_LGMR_VALUE) {
                    owned = 1;
                    ownedBaseline = old->RouteFixLgmrBefore;
                }
                if ((old->RouteFixFlags &
                        (ROUTE_FIX_ROLLBACK_OK | ROUTE_FIX_REVERTED_NO_RESPONSE)) != 0U &&
                    old->RouteFixLgmrAfter != TPM_LGMR_VALUE) {
                    owned = 0;
                    ownedBaseline = 0xFFFFFFFFU;
                }
            }
        }
        cursor += header->HobLength;
    }

    if (owned && baseline != (VOID*)0) *baseline = ownedBaseline;
    return owned;
}

static int RestoreLgmr(
    const EFI_PEI_SERVICES **PeiServices,
    EFI_PEI_PCI_CFG2_PPI *pci,
    UINT32 original,
    PEI_TPM_TRACE_RECORD *rec)
{
    EFI_STATUS st;
    UINT32 restored = 0xFFFFFFFFU;

    rec->RouteFixFlags |= ROUTE_FIX_ROLLBACK_TRIED;
    st = pci->Write(
        PeiServices, pci, EfiPeiPciCfgWidthUint32,
        EFI_PEI_PCI_CFG_ADDRESS(PCI_BUS, PCI_DEVICE, PCI_FUNCTION, PCI_LGMR_OFFSET),
        &original);
    rec->RouteFixStatus = st;
    if (EFI_ERROR(st)) return 0;

    st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, PCI_LGMR_OFFSET, &restored);
    rec->RouteFixStatus = st;
    rec->RouteFixLgmrAfter = restored;
    if (!EFI_ERROR(st) && restored == original) {
        rec->RouteFixFlags |= ROUTE_FIX_ROLLBACK_OK;
        return 1;
    }
    return 0;
}

static void ApplyLgmrFallback(
    const EFI_PEI_SERVICES **PeiServices,
    EFI_PEI_PCI_CFG2_PPI *pci,
    PEI_TPM_TRACE_RECORD *rec,
    int probeTpm)
{
    EFI_STATUS st;
    UINT32 id = 0xFFFFFFFFU;
    UINT32 before = 0xFFFFFFFFU;
    UINT32 after = 0xFFFFFFFFU;
    UINT32 ownedBaseline = 0xFFFFFFFFU;
    int priorOwned = 0;
    int wroteHere = 0;

    rec->RouteFixFlags |= ROUTE_FIX_ATTEMPTED;
    rec->RouteFixLgmrRequested = TPM_LGMR_VALUE;
    rec->RouteFixStatus = EFI_NOT_READY;
    if (pci == (VOID*)0 || pci->Read == (VOID*)0 || pci->Write == (VOID*)0 || pci->Segment != 0U) return;

    st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, 0x00U, &id);
    rec->RouteFixStatus = st;
    if (EFI_ERROR(st) || !IsWellsburgLpc(id)) return;
    rec->RouteFixFlags |= ROUTE_FIX_WELLSBURG;

    st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, PCI_LGMR_OFFSET, &before);
    rec->RouteFixStatus = st;
    rec->RouteFixLgmrBefore = before;
    if (EFI_ERROR(st) || before == 0xFFFFFFFFU) return;
    rec->RouteFixFlags |= ROUTE_FIX_LGMR_READ;

    if (LgmrConflicts(before)) {
        rec->RouteFixFlags |= ROUTE_FIX_CONFLICT;
        return;
    }
    rec->RouteFixFlags |= ROUTE_FIX_ELIGIBLE;

    if (before == TPM_LGMR_VALUE) {
        priorOwned = FindOwnedLgmrBaseline(PeiServices, &ownedBaseline);
        rec->RouteFixFlags |= ROUTE_FIX_ALREADY_ACTIVE;
        if (priorOwned) rec->RouteFixFlags |= ROUTE_FIX_PRIOR_WRITE_OWNED;
    }

    /*
     * Once PEI is late enough for a bounded TPM identity read, never introduce
     * a generic LPC decode if the architectural fixed TPM range already works.
     * A prior Stage-60-owned mapping is not "baseline": it is the experiment
     * under test and must be retained only if it actually makes TPM respond.
     */
    if (probeTpm) {
        rec->RouteFixTpmDidVidAfter = Mmio32(TPM_TIS_BASE + 0xF00U);
        rec->RouteFixInterfaceIdAfter = Mmio32(TPM_TIS_BASE + 0x030U);
        if (TpmIdentityResponds(rec->RouteFixTpmDidVidAfter, rec->RouteFixInterfaceIdAfter)) {
            rec->RouteFixFlags |= ROUTE_FIX_TPM_RESPONDED;
            rec->RouteFixLgmrAfter = before;
            if (!priorOwned) {
                rec->RouteFixFlags |= ROUTE_FIX_NOT_NEEDED;
                return;
            }
            rec->RouteFixFlags |= ROUTE_FIX_READBACK_OK;
            return;
        }
    }

    if (before == TPM_LGMR_VALUE) {
        after = before;
    } else {
        UINT32 requested = TPM_LGMR_VALUE;
        rec->RouteFixFlags |= ROUTE_FIX_WRITE_ISSUED;
        st = pci->Write(
            PeiServices, pci, EfiPeiPciCfgWidthUint32,
            EFI_PEI_PCI_CFG_ADDRESS(PCI_BUS, PCI_DEVICE, PCI_FUNCTION, PCI_LGMR_OFFSET),
            &requested);
        rec->RouteFixStatus = st;
        if (EFI_ERROR(st)) {
            rec->RouteFixFlags |= ROUTE_FIX_WRITE_FAILED;
            return;
        }
        wroteHere = 1;
        st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, PCI_LGMR_OFFSET, &after);
        rec->RouteFixStatus = st;
        if (EFI_ERROR(st) || after != TPM_LGMR_VALUE) {
            rec->RouteFixFlags |= ROUTE_FIX_WRITE_FAILED;
            (void)RestoreLgmr(PeiServices, pci, before, rec);
            return;
        }
    }

    rec->RouteFixLgmrAfter = after;
    rec->RouteFixFlags |= ROUTE_FIX_READBACK_OK;
    if (!probeTpm) return;

    rec->RouteFixTpmDidVidAfter = Mmio32(TPM_TIS_BASE + 0xF00U);
    rec->RouteFixInterfaceIdAfter = Mmio32(TPM_TIS_BASE + 0x030U);
    if (TpmIdentityResponds(rec->RouteFixTpmDidVidAfter, rec->RouteFixInterfaceIdAfter)) {
        rec->RouteFixFlags |= ROUTE_FIX_TPM_RESPONDED;
        return;
    }

    /*
     * LGMR is a diagnostic fallback, not the architectural TPM selector.
     * If it does not create a TPM response, do not leave a speculative decode
     * behind for DXE/OS.  Restore only state we can prove was introduced by us.
     */
    if (wroteHere) {
        if (RestoreLgmr(PeiServices, pci, before, rec)) {
            rec->RouteFixFlags |= ROUTE_FIX_REVERTED_NO_RESPONSE;
        }
    } else if (priorOwned) {
        if (RestoreLgmr(PeiServices, pci, ownedBaseline, rec)) {
            rec->RouteFixFlags |= ROUTE_FIX_REVERTED_NO_RESPONSE;
        }
    }
}

/*
 * Stage 25/26: bounded pre-latch LT_CONTROL observation.
 *
 * The failed Stage 18 observer walked all 256 buses through the platform PCI_CFG2
 * provider.  That provider performs direct configuration MMIO reads and cannot
 * bound a stalled transaction.  This implementation never scans.  It touches
 * only the legacy root known for this board (00:05.0), requires CPUBUSNO to
 * report the verified legacy uncore bus 7F with its validity bit set, and only
 * then reads the known CBOBC IO-SAD function 7F:0F.5.  This function itself is
 * still read-only; the separate LGMR fallback never touches LT_CONTROL/IO-SAD.
 */
static void CapturePreLatchLt(
    const EFI_PEI_SERVICES **PeiServices,
    EFI_PEI_PCI_CFG2_PPI *pci,
    PEI_TPM_TRACE_RECORD *rec)
{
    EFI_STATUS st;
    UINT32 rootId = 0xFFFFFFFFU;
    UINT32 cpuBusNo = 0xFFFFFFFFU;
    UINT32 ioSadId = 0xFFFFFFFFU;
    UINT32 ltControl = 0xFFFFFFFFU;
    UINT8 uncoreBus;

    rec->XtpmSnapshotFlags |= PRELATCH_ATTEMPTED;
    if (pci == (VOID*)0 || pci->Read == (VOID*)0 || pci->Segment != 0U) return;

    st = pci->Read(PeiServices, pci, EfiPeiPciCfgWidthUint32,
        EFI_PEI_PCI_CFG_ADDRESS(LEGACY_IIO_BUS, IIO_DEVICE5, IIO_DEVICE5_FUNCTION, 0U),
        &rootId);
    if (EFI_ERROR(st)) return;
    rec->XtpmSnapshotFlags |= PRELATCH_ROOT_ID_READ;
    if (rootId == 0xFFFFFFFFU || (rootId & 0xFFFFU) != 0x8086U) return;
    rec->XtpmSnapshotFlags |= PRELATCH_ROOT_ID_VALID;

    st = pci->Read(PeiServices, pci, EfiPeiPciCfgWidthUint32,
        EFI_PEI_PCI_CFG_ADDRESS(LEGACY_IIO_BUS, IIO_DEVICE5, IIO_DEVICE5_FUNCTION, IIO_CPUBUSNO_OFFSET),
        &cpuBusNo);
    if (EFI_ERROR(st)) return;
    rec->XtpmSnapshotFlags |= PRELATCH_CPUBUSNO_READ;
    uncoreBus = (UINT8)((cpuBusNo >> 8) & 0xFFU);
    if ((cpuBusNo & 0xFFU) != LEGACY_IIO_BUS ||
        (cpuBusNo & 0x00010000U) == 0U ||
        uncoreBus != EXPECTED_LEGACY_UNCORE_BUS) return;
    rec->XtpmSnapshotFlags |= PRELATCH_CPUBUSNO_VALID;
    rec->XtpmSnapshotFlags |= ((UINT32)uncoreBus << PRELATCH_UNCORE_BUS_SHIFT);

    st = pci->Read(PeiServices, pci, EfiPeiPciCfgWidthUint32,
        EFI_PEI_PCI_CFG_ADDRESS(uncoreBus, IOSAD_DEVICE, IOSAD_FUNCTION, 0U),
        &ioSadId);
    if (EFI_ERROR(st)) return;
    rec->XtpmSnapshotFlags |= PRELATCH_IOSAD_ID_READ;
    if (ioSadId != IOSAD_HSX_VENDOR_DEVICE && ioSadId != IOSAD_BDX_VENDOR_DEVICE) return;
    rec->XtpmSnapshotFlags |= PRELATCH_IOSAD_ID_VALID;

    st = pci->Read(PeiServices, pci, EfiPeiPciCfgWidthUint32,
        EFI_PEI_PCI_CFG_ADDRESS(uncoreBus, IOSAD_DEVICE, IOSAD_FUNCTION, IOSAD_LT_CONTROL_OFFSET),
        &ltControl);
    if (EFI_ERROR(st) || ltControl == 0xFFFFFFFFU) return;
    rec->XtpmSnapshotFlags |= PRELATCH_LT_CONTROL_READ;
    rec->XtpmSnapshotFlags |= ((ltControl & 0xFFU) << PRELATCH_LT_CONTROL_SHIFT);
}

/* XIP code has no writable static counter. Count our existing HOBs to retain
 * actual capture order, including notifications for already installed PPIs. */
static UINT32 NextSequence(const EFI_PEI_SERVICES **PeiServices)
{
    VOID *list = (VOID*)0;
    UINT8 *cursor;
    UINT32 count = 0U;
    UINT32 visited;
    if ((*PeiServices)->GetHobList == (VOID*)0 ||
        EFI_ERROR((*PeiServices)->GetHobList(PeiServices, &list)) || list == (VOID*)0) return 0U;
    cursor = (UINT8*)list;
    for (visited = 0U; visited < 4096U; ++visited) {
        EFI_HOB_GENERIC_HEADER *header = (EFI_HOB_GENERIC_HEADER*)cursor;
        if (header->HobType == 0xFFFFU) return count + 1U;
        if (header->HobLength < sizeof(*header) || (header->HobLength & 7U) != 0U) return 0U;
        if (header->HobType == EFI_HOB_TYPE_GUID_EXTENSION &&
            header->HobLength >= sizeof(EFI_HOB_GUID_TYPE) &&
            GuidEqual(&((EFI_HOB_GUID_TYPE*)cursor)->Name, &gTraceHobGuid)) ++count;
        cursor += header->HobLength;
    }
    return 0U;
}

static void Capture(
    EFI_PEI_SERVICES **MutablePeiServices,
    UINT32 stage,
    VOID *observedPpi)
{
    const EFI_PEI_SERVICES **PeiServices =
        (const EFI_PEI_SERVICES**)MutablePeiServices;
    const EFI_PEI_SERVICES *svc;
    EFI_HOB_GUID_TYPE *hob;
    PEI_TPM_TRACE_RECORD *rec;
    EFI_PEI_PCI_CFG2_PPI *pci = (VOID*)0;
    EFI_STATUS st;
    UINTN i;
    UINT16 total;
    UINT32 sequence;

    if (PeiServices == (VOID*)0 || *PeiServices == (VOID*)0) return;
    svc = *PeiServices;
    if (svc->CreateHob == (VOID*)0) return;
    sequence = NextSequence(PeiServices);
    if (sequence == 0U || sequence > TRACE_MAX_STAGES) return;

    total = (UINT16)((sizeof(EFI_HOB_GUID_TYPE) + sizeof(PEI_TPM_TRACE_RECORD) + 7U) & ~7U);
    hob = (VOID*)0;
    st = svc->CreateHob(
        PeiServices,
        EFI_HOB_TYPE_GUID_EXTENSION,
        total,
        (VOID**)&hob);
    if (EFI_ERROR(st) || hob == (VOID*)0) return;

    hob->Name = gTraceHobGuid;
    rec = (PEI_TPM_TRACE_RECORD*)((UINT8*)hob + sizeof(EFI_HOB_GUID_TYPE));

    /* CreateHob owns the header; initialize only our payload. */
    {
        UINT8 *p = (UINT8*)rec;
        for (i = 0; i < sizeof(*rec); ++i) p[i] = 0;
    }

    rec->Signature = TRACE_SIGNATURE;
    rec->Version = TRACE_VERSION;
    rec->Size = (UINT16)sizeof(*rec);
    rec->Stage = stage;
    rec->Sequence = sequence;
    rec->ObservedPpi = (UINT32)(UINTN)observedPpi;
    rec->PciCfg2LocateStatus = EFI_NOT_READY;
    rec->PciSegment = 0xFFFFU;
    rec->LpcVidDid = 0xFFFFFFFFU;
    rec->LpcIoDecode80 = 0xFFFFU;
    rec->LpcEnable82 = 0xFFFFU;
    rec->Gen1Decode84 = 0xFFFFFFFFU;
    rec->Gen2Decode88 = 0xFFFFFFFFU;
    rec->Gen3Decode8C = 0xFFFFFFFFU;
    rec->Gen4Decode90 = 0xFFFFFFFFU;
    rec->Lgmr98 = 0xFFFFFFFFU;
    rec->RcbaF0 = 0xFFFFFFFFU;
    rec->PolicyLocateStatus = EFI_NOT_READY;
    rec->XtpmSnapshotFlags = PRELATCH_ATTEMPTED;
    rec->RouteFixLgmrBefore = 0xFFFFFFFFU;
    rec->RouteFixLgmrRequested = TPM_LGMR_VALUE;
    rec->RouteFixLgmrAfter = 0xFFFFFFFFU;
    rec->RouteFixTpmDidVidAfter = 0xFFFFFFFFU;
    rec->RouteFixInterfaceIdAfter = 0xFFFFFFFFU;
    rec->RouteFixStatus = EFI_NOT_READY;

    /*
     * PCI_CFG2-ready remains bounded: keep the four-read LT observation, then
     * touch only D31:F0 ID/LGMR for the documented 64 KiB LPC fallback.  Do not
     * probe TPM MMIO this early; later PEI stages perform the response check.
     */
    if (stage == STAGE_PCI_CFG2_READY && observedPpi != (VOID*)0) {
        pci = (EFI_PEI_PCI_CFG2_PPI*)observedPpi;
        rec->PciCfg2LocateStatus = EFI_SUCCESS;
        rec->PciSegment = pci->Segment;
        CapturePreLatchLt(PeiServices, pci, rec);
        ApplyLgmrFallback(PeiServices, pci, rec, 0);
        return;
    }

    if (svc->LocatePpi != (VOID*)0) {
        st = svc->LocatePpi(
            PeiServices,
            &gPciCfg2PpiGuid,
            0U,
            (EFI_PEI_PPI_DESCRIPTOR**)0,
            (VOID**)&pci);
        rec->PciCfg2LocateStatus = st;

        if (!EFI_ERROR(st) && pci != (VOID*)0) {
            rec->PciSegment = pci->Segment;
            CapturePreLatchLt(PeiServices, pci, rec);
            if (stage == STAGE_PEI_TPM_PPI2 || stage == STAGE_PEI_TCG_PPI) {
                ApplyLgmrFallback(PeiServices, pci, rec, 1);
            }

            st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, 0x00U, &rec->LpcVidDid);
            if (!EFI_ERROR(st)) rec->LpcReadStatusMask |= (1U << 0);

            st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint16, 0x80U, &rec->LpcIoDecode80);
            if (!EFI_ERROR(st)) rec->LpcReadStatusMask |= (1U << 1);

            st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint16, 0x82U, &rec->LpcEnable82);
            if (!EFI_ERROR(st)) rec->LpcReadStatusMask |= (1U << 2);

            st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, 0x84U, &rec->Gen1Decode84);
            if (!EFI_ERROR(st)) rec->LpcReadStatusMask |= (1U << 3);

            st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, 0x88U, &rec->Gen2Decode88);
            if (!EFI_ERROR(st)) rec->LpcReadStatusMask |= (1U << 4);

            st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, 0x8CU, &rec->Gen3Decode8C);
            if (!EFI_ERROR(st)) rec->LpcReadStatusMask |= (1U << 5);

            st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, 0x90U, &rec->Gen4Decode90);
            if (!EFI_ERROR(st)) rec->LpcReadStatusMask |= (1U << 6);

            st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, 0x98U, &rec->Lgmr98);
            if (!EFI_ERROR(st)) rec->LpcReadStatusMask |= (1U << 7);

            st = PciRead(PeiServices, pci, EfiPeiPciCfgWidthUint32, 0xF0U, &rec->RcbaF0);
            if (!EFI_ERROR(st)) rec->LpcReadStatusMask |= (1U << 8);
        }
    }

    for (i = 0; i < TPM_LOCALITY_COUNT; ++i) {
        UINT32 base = TPM_TIS_BASE + (UINT32)i * TPM_LOCALITY_STRIDE;
        PEI_TPM_LOCALITY *loc = &rec->Localities[i];

        /*
         * Passive raw observations only. These are the same register classes
         * already read successfully by the DXE diagnostic.
         */
        loc->Access = Mmio8(base + 0x000U);
        loc->Status = Mmio32(base + 0x018U);
        loc->DidVid = Mmio32(base + 0xF00U);
        loc->InterfaceId = Mmio32(base + 0x030U);
        loc->Rid = Mmio8(base + 0xF04U);
        rec->LocalityReadableMask |= (1U << i);
        if (LocalityLooksPresent(loc)) {
            rec->LocalityRespondingMask |= (1U << i);
        }
    }


    CapturePolicySnapshot(PeiServices, svc, stage, observedPpi, rec);
    CapturePolicyChildren(stage, rec);
    CaptureXtpmState(stage, rec);
}

static EFI_STATUS EFIAPI TraceNotify(
    EFI_PEI_SERVICES **PeiServices,
    EFI_PEI_NOTIFY_DESCRIPTOR *NotifyDescriptor,
    VOID *Ppi)
{
    UINT32 stage = 0xFFFFFFFFU;

    if (NotifyDescriptor != (VOID*)0 && NotifyDescriptor->Guid != (VOID*)0) {
        if (GuidEqual(NotifyDescriptor->Guid, &gPchPlatformPolicyPpiGuid)) {
            stage = STAGE_PCH_PLATFORM_POLICY;
        } else if (GuidEqual(NotifyDescriptor->Guid, &gPchInitPpiGuid)) {
            stage = STAGE_PCH_INIT;
        } else if (GuidEqual(NotifyDescriptor->Guid, &gPeiTpmPpi2Guid)) {
            stage = STAGE_PEI_TPM_PPI2;
        } else if (GuidEqual(NotifyDescriptor->Guid, &gPeiTcgPpiGuid)) {
            stage = STAGE_PEI_TCG_PPI;
        } else if (GuidEqual(NotifyDescriptor->Guid, &gPciCfg2PpiGuid)) {
            stage = STAGE_PCI_CFG2_READY;
        }
    }

    Capture(PeiServices, stage, Ppi);
    return EFI_SUCCESS;
}

static const EFI_PEI_NOTIFY_DESCRIPTOR gNotifyList[] = {
    {
        EFI_PEI_PPI_DESCRIPTOR_NOTIFY_CALLBACK,
        (EFI_GUID*)&gPciCfg2PpiGuid,
        TraceNotify
    },
    {
        EFI_PEI_PPI_DESCRIPTOR_NOTIFY_DISPATCH,
        (EFI_GUID*)&gPchPlatformPolicyPpiGuid,
        TraceNotify
    },
    {
        EFI_PEI_PPI_DESCRIPTOR_NOTIFY_DISPATCH,
        (EFI_GUID*)&gPchInitPpiGuid,
        TraceNotify
    },
    {
        EFI_PEI_PPI_DESCRIPTOR_NOTIFY_DISPATCH,
        (EFI_GUID*)&gPeiTpmPpi2Guid,
        TraceNotify
    },
    {
        EFI_PEI_PPI_DESCRIPTOR_NOTIFY_DISPATCH |
            EFI_PEI_PPI_DESCRIPTOR_TERMINATE_LIST,
        (EFI_GUID*)&gPeiTcgPpiGuid,
        TraceNotify
    }
};

EFI_STATUS EFIAPI TpmPeiObserverEntry(
    EFI_PEI_FILE_HANDLE FileHandle,
    const EFI_PEI_SERVICES **PeiServices)
{
    EFI_STATUS st;
    (void)FileHandle;

    if (PeiServices == (VOID*)0 || *PeiServices == (VOID*)0) return EFI_SUCCESS;

    Capture((EFI_PEI_SERVICES**)PeiServices, STAGE_OBSERVER_ENTRY, (VOID*)0);

    if ((*PeiServices)->NotifyPpi == (VOID*)0) return EFI_SUCCESS;
    st = (*PeiServices)->NotifyPpi(PeiServices, gNotifyList);

    /*
     * The route fixer must never make platform boot depend on the experiment.
     * Notification-registration failure or a rejected LGMR mutation is diagnostic
     * only; the PEIM itself always returns success.
     */
    (void)st;
    return EFI_SUCCESS;
}
