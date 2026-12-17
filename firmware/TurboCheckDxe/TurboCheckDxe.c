#include <stdint.h>
#include <stddef.h>

#if defined(_MSC_VER)
#define EFIAPI __cdecl
#else
#define EFIAPI __attribute__((ms_abi))
#endif

typedef uint8_t UINT8;
typedef uint16_t UINT16;
typedef uint32_t UINT32;
typedef uint64_t UINT64;
typedef size_t UINTN;
typedef UINT64 EFI_STATUS;
typedef void* EFI_HANDLE;
typedef UINT16 CHAR16;

#define EFI_SUCCESS 0ULL
#define EFI_VARIABLE_BOOTSERVICE_ACCESS 0x00000002U
#define EFI_VARIABLE_RUNTIME_ACCESS 0x00000004U
#define REPORT_SIGNATURE 0x31434254U /* "TBC1" */
#define REPORT_VERSION 1U
#define DRIVER_VERSION 0x00010000U
#define TARGET_SIGNATURE 0x000306F2U
#define FLAG_TARGET_CPU (1U << 0)
#define FLAG_TURBO_CPUID (1U << 1)
#define FLAG_MSR_SNAPSHOT (1U << 2)
#define FLAG_TURBO_DISABLED (1U << 3)
#define FLAG_V4_CPU (1U << 4) /* Broadwell-EP/E: Unlock does not apply */

typedef struct {
    UINT32 Data1;
    UINT16 Data2;
    UINT16 Data3;
    UINT8 Data4[8];
} EFI_GUID;

typedef struct {
    UINT64 Signature;
    UINT32 Revision;
    UINT32 HeaderSize;
    UINT32 CRC32;
    UINT32 Reserved;
} EFI_TABLE_HEADER;

typedef EFI_STATUS (EFIAPI *EFI_SET_VARIABLE)(CHAR16* VariableName, EFI_GUID* VendorGuid,
                                               UINT32 Attributes, UINTN DataSize, void* Data);

typedef struct {
    EFI_TABLE_HEADER Hdr;
    void* GetTime;
    void* SetTime;
    void* GetWakeupTime;
    void* SetWakeupTime;
    void* SetVirtualAddressMap;
    void* ConvertPointer;
    void* GetVariable;
    void* GetNextVariableName;
    EFI_SET_VARIABLE SetVariable;
    void* GetNextHighMonotonicCount;
    void* ResetSystem;
    void* UpdateCapsule;
    void* QueryCapsuleCapabilities;
    void* QueryVariableInfo;
} EFI_RUNTIME_SERVICES;

typedef struct {
    EFI_TABLE_HEADER Hdr;
    CHAR16* FirmwareVendor;
    UINT32 FirmwareRevision;
    EFI_HANDLE ConsoleInHandle;
    void* ConIn;
    EFI_HANDLE ConsoleOutHandle;
    void* ConOut;
    EFI_HANDLE StandardErrorHandle;
    void* StdErr;
    EFI_RUNTIME_SERVICES* RuntimeServices;
    void* BootServices;
    UINTN NumberOfTableEntries;
    void* ConfigurationTable;
} EFI_SYSTEM_TABLE;

#pragma pack(push, 1)
typedef struct {
    UINT32 Signature;
    UINT16 Version;
    UINT16 Size;
    UINT32 DriverVersion;
    UINT32 Flags;
    UINT32 Cpuid1Eax;
    UINT32 Cpuid1Ecx;
    UINT32 Cpuid6Eax;
    UINT32 Cpuid6Ecx;
    UINT64 PlatformInfo;
    UINT64 MiscEnable;
    UINT64 TurboRatioLimit1;
    UINT64 TurboRatioLimit2;
    UINT64 TurboRatioLimit3;
    UINT64 UncoreRatioLimit;
    UINT64 MicrocodeSignature;
    UINT32 Reserved2;
    UINT32 ReportCrc32;
} TURBO_CHECK_REPORT;
#pragma pack(pop)

_Static_assert(sizeof(TURBO_CHECK_REPORT) == 96U, "Unexpected report layout");

static EFI_GUID gReportVendorGuid = {0x5a02a733U, 0x58d8U, 0x42d8U, {0xb6U,0x8bU,0x31U,0xa3U,0x8fU,0xf2U,0x62U,0x5eU}};
static CHAR16 gReportVariableName[] = {'X','e','o','n','V','3','T','u','r','b','o','C','h','e','c','k',0};
static void* volatile gRelocationAnchor = (void*)&gReportVariableName;

static void Cpuid(UINT32 leaf, UINT32* eax, UINT32* ebx, UINT32* ecx, UINT32* edx)
{
    UINT32 a;
    UINT32 b;
    UINT32 c;
    UINT32 d;
    __asm__ volatile ("cpuid" : "=a"(a), "=b"(b), "=c"(c), "=d"(d) : "a"(leaf), "c"(0U));
    *eax = a;
    *ebx = b;
    *ecx = c;
    *edx = d;
}

static UINT64 ReadMsr(UINT32 index)
{
    UINT32 low;
    UINT32 high;
    __asm__ volatile ("rdmsr" : "=a"(low), "=d"(high) : "c"(index));
    return ((UINT64)high << 32) | low;
}

static UINT32 Crc32(const void* data, UINTN size)
{
    const UINT8* p = (const UINT8*)data;
    UINT32 crc = 0xFFFFFFFFU;
    UINTN i;
    for (i = 0; i < size; ++i) {
        UINT32 x = (crc ^ p[i]) & 0xFFU;
        UINT32 bit;
        for (bit = 0; bit < 8U; ++bit) x = (x >> 1) ^ ((x & 1U) ? 0xEDB88320U : 0U);
        crc = (crc >> 8) ^ x;
    }
    return ~crc;
}

EFI_STATUS EFIAPI TurboCheckEntry(EFI_HANDLE ImageHandle, EFI_SYSTEM_TABLE* SystemTable)
{
    TURBO_CHECK_REPORT report;
    UINT8* bytes = (UINT8*)&report;
    UINTN i;
    UINT32 ebx;
    UINT32 edx;
    (void)ImageHandle;
    (void)gRelocationAnchor;

    if (SystemTable == 0 || SystemTable->RuntimeServices == 0 ||
        SystemTable->RuntimeServices->SetVariable == 0) return EFI_SUCCESS;
    for (i = 0; i < sizeof(report); ++i) bytes[i] = 0;
    report.Signature = REPORT_SIGNATURE;
    report.Version = REPORT_VERSION;
    report.Size = (UINT16)sizeof(report);
    report.DriverVersion = DRIVER_VERSION;
    Cpuid(1U, &report.Cpuid1Eax, &ebx, &report.Cpuid1Ecx, &edx);
    Cpuid(6U, &report.Cpuid6Eax, &ebx, &report.Cpuid6Ecx, &edx);
    if ((report.Cpuid6Eax & (1U << 1)) != 0U) report.Flags |= FLAG_TURBO_CPUID;

    /* Fail closed: these MSRs are read only on the validated Xeon E5 v3 signature. */
    if (report.Cpuid1Eax == TARGET_SIGNATURE) {
        report.Flags |= FLAG_TARGET_CPU;
        report.PlatformInfo = ReadMsr(0xCEU);
        report.MiscEnable = ReadMsr(0x1A0U);
        report.TurboRatioLimit1 = ReadMsr(0x1ADU);
        report.TurboRatioLimit2 = ReadMsr(0x1AEU);
        report.TurboRatioLimit3 = ReadMsr(0x1AFU);
        report.UncoreRatioLimit = ReadMsr(0x620U);
        report.MicrocodeSignature = ReadMsr(0x8BU);
        report.Flags |= FLAG_MSR_SNAPSHOT;
        if ((report.MiscEnable & (1ULL << 38)) != 0ULL) report.Flags |= FLAG_TURBO_DISABLED;
    } else if (((report.Cpuid1Eax >> 8) & 0xFU) == 6U &&
        ((((report.Cpuid1Eax >> 16) & 0xFU) << 4) | ((report.Cpuid1Eax >> 4) & 0xFU)) == 0x4FU) {
        /* Xeon E5 v4 (Broadwell-EP): explicit "Unlock does not apply" status. */
        report.Flags |= FLAG_V4_CPU;
    }
    report.ReportCrc32 = 0U;
    report.ReportCrc32 = Crc32(&report, sizeof(report));

    /* Volatile report only: no persistent NVRAM or CPU-setting changes. */
    (void)SystemTable->RuntimeServices->SetVariable(
        gReportVariableName,
        &gReportVendorGuid,
        EFI_VARIABLE_BOOTSERVICE_ACCESS | EFI_VARIABLE_RUNTIME_ACCESS,
        sizeof(report),
        &report);
    return EFI_SUCCESS;
}
