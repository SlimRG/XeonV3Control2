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
typedef UINT8 BOOLEAN;
typedef UINT64 EFI_STATUS;
typedef void* EFI_HANDLE;
typedef void* EFI_EVENT;
typedef UINT16 CHAR16;

#define EFI_SUCCESS 0ULL
#define EFI_VARIABLE_BOOTSERVICE_ACCESS 0x00000002U
#define EFI_VARIABLE_RUNTIME_ACCESS 0x00000004U
#define EVT_NOTIFY_SIGNAL 0x00000200U
#define TPL_CALLBACK 8U

#define REPORT_SIGNATURE 0x31534754U /* "TGS1" */
#define REPORT_VERSION 2U
#define PROBE_VERSION 0x00010002U /* Stage47B all-CPU ReadyToBoot DXE companion */
#define MAX_PACKAGE_REPORTS 8U
#define AP_TIMEOUT_US 250000U

#define CPUID1_ECX_SMX (1U << 6)
#define CR4_SMXE (1ULL << 14)
#define IA32_FEATURE_CONTROL 0x3AU
#define FEATURE_CONTROL_LOCK (1ULL << 0)
#define FEATURE_CONTROL_VMX_IN_SMX (1ULL << 1)
#define FEATURE_CONTROL_VMX_OUTSIDE_SMX (1ULL << 2)
#define FEATURE_CONTROL_SENTER_LOCAL_MASK (0x7FULL << 8)
#define FEATURE_CONTROL_SENTER_GLOBAL (1ULL << 15)

#define GETSEC_CAP_CHIPSET_PRESENT (1U << 0)

#define SAMPLE_FLAG_CPUID_SMX_SUPPORTED (1U << 0)
#define SAMPLE_FLAG_CR4_SMXE_WAS_SET (1U << 1)
#define SAMPLE_FLAG_CR4_SMXE_TEMPORARILY_SET (1U << 2)
#define SAMPLE_FLAG_GETSEC_CAPABILITIES_EXECUTED (1U << 3)
#define SAMPLE_FLAG_TXT_CHIPSET_PRESENT (1U << 4)
#define SAMPLE_FLAG_FEATURE_CONTROL_READ (1U << 5)

/* Keep bits 0..4 backward-compatible with the v1 BSP report. */
#define FLAG_BSP_CPUID_SMX_SUPPORTED (1U << 0)
#define FLAG_BSP_CR4_SMXE_WAS_SET (1U << 1)
#define FLAG_BSP_CR4_SMXE_TEMPORARILY_SET (1U << 2)
#define FLAG_BSP_GETSEC_CAPABILITIES_EXECUTED (1U << 3)
#define FLAG_BSP_TXT_CHIPSET_PRESENT (1U << 4)
#define FLAG_MP_SERVICES_PRESENT (1U << 5)
#define FLAG_ALL_ENABLED_PROCESSORS_COMPLETED (1U << 6)
#define FLAG_ALL_ENABLED_PROCESSORS_GETSEC_EXECUTED (1U << 7)
#define FLAG_ALL_ENABLED_PROCESSORS_CHIPSET_PRESENT (1U << 8)
#define FLAG_CAPABILITY_ASYMMETRY (1U << 9)
#define FLAG_FEATURE_CONTROL_ASYMMETRY (1U << 10)
#define FLAG_PACKAGE_ASYMMETRY (1U << 11)
#define FLAG_TXT_PUBLIC_CHANGED_DURING_PROBE (1U << 12)
#define FLAG_PACKAGE_STORAGE_OVERFLOW (1U << 13)

#define PROCESSOR_AS_BSP_BIT 0x00000001U
#define PROCESSOR_ENABLED_BIT 0x00000002U

#define TXT_PUBLIC_BASE 0xFED30000ULL
#define TXT_ESTS (TXT_PUBLIC_BASE + 0x008ULL)
#define TXT_SPAD_EXIST (TXT_PUBLIC_BASE + 0x010ULL)
#define TXT_ERRORCODE (TXT_PUBLIC_BASE + 0x030ULL)
#define TXT_SPAD_HIGH (TXT_PUBLIC_BASE + 0x0A4ULL)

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

typedef void (EFIAPI *EFI_EVENT_NOTIFY)(EFI_EVENT Event, void* Context);
typedef EFI_STATUS (EFIAPI *EFI_CREATE_EVENT_EX)(UINT32 Type, UINTN NotifyTpl, EFI_EVENT_NOTIFY NotifyFunction,
                                                  void* NotifyContext, EFI_GUID* EventGroup, EFI_EVENT* Event);
typedef EFI_STATUS (EFIAPI *EFI_LOCATE_PROTOCOL)(EFI_GUID* Protocol, void* Registration, void** Interface);
typedef EFI_STATUS (EFIAPI *EFI_SET_VARIABLE)(CHAR16* VariableName, EFI_GUID* VendorGuid,
                                               UINT32 Attributes, UINTN DataSize, void* Data);

typedef struct {
    EFI_TABLE_HEADER Hdr;
    void* RaiseTPL;
    void* RestoreTPL;
    void* AllocatePages;
    void* FreePages;
    void* GetMemoryMap;
    void* AllocatePool;
    void* FreePool;
    void* CreateEvent;
    void* SetTimer;
    void* WaitForEvent;
    void* SignalEvent;
    void* CloseEvent;
    void* CheckEvent;
    void* InstallProtocolInterface;
    void* ReinstallProtocolInterface;
    void* UninstallProtocolInterface;
    void* HandleProtocol;
    void* Reserved;
    void* RegisterProtocolNotify;
    void* LocateHandle;
    void* LocateDevicePath;
    void* InstallConfigurationTable;
    void* LoadImage;
    void* StartImage;
    void* Exit;
    void* UnloadImage;
    void* ExitBootServices;
    void* GetNextMonotonicCount;
    void* Stall;
    void* SetWatchdogTimer;
    void* ConnectController;
    void* DisconnectController;
    void* OpenProtocol;
    void* CloseProtocol;
    void* OpenProtocolInformation;
    void* ProtocolsPerHandle;
    void* LocateHandleBuffer;
    EFI_LOCATE_PROTOCOL LocateProtocol;
    void* InstallMultipleProtocolInterfaces;
    void* UninstallMultipleProtocolInterfaces;
    void* CalculateCrc32;
    void* CopyMem;
    void* SetMem;
    EFI_CREATE_EVENT_EX CreateEventEx;
} EFI_BOOT_SERVICES;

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
    EFI_BOOT_SERVICES* BootServices;
    UINTN NumberOfTableEntries;
    void* ConfigurationTable;
} EFI_SYSTEM_TABLE;

typedef struct {
    UINT32 Package;
    UINT32 Core;
    UINT32 Thread;
} EFI_CPU_PHYSICAL_LOCATION;

typedef struct {
    UINT64 ProcessorId;
    UINT32 StatusFlag;
    EFI_CPU_PHYSICAL_LOCATION Location;
} EFI_PROCESSOR_INFORMATION;

typedef struct _EFI_MP_SERVICES_PROTOCOL EFI_MP_SERVICES_PROTOCOL;
typedef void (EFIAPI *EFI_AP_PROCEDURE)(void* Buffer);
typedef EFI_STATUS (EFIAPI *MP_GET_NUMBER_OF_PROCESSORS)(EFI_MP_SERVICES_PROTOCOL* This, UINTN* NumberOfProcessors, UINTN* NumberOfEnabledProcessors);
typedef EFI_STATUS (EFIAPI *MP_GET_PROCESSOR_INFO)(EFI_MP_SERVICES_PROTOCOL* This, UINTN ProcessorNumber, EFI_PROCESSOR_INFORMATION* ProcessorInfo);
typedef EFI_STATUS (EFIAPI *MP_STARTUP_THIS_AP)(EFI_MP_SERVICES_PROTOCOL* This, EFI_AP_PROCEDURE Procedure, UINTN ProcessorNumber,
                                                 EFI_EVENT WaitEvent, UINTN TimeoutInMicroseconds, void* ProcedureArgument, BOOLEAN* Finished);
typedef EFI_STATUS (EFIAPI *MP_WHO_AM_I)(EFI_MP_SERVICES_PROTOCOL* This, UINTN* ProcessorNumber);
struct _EFI_MP_SERVICES_PROTOCOL {
    MP_GET_NUMBER_OF_PROCESSORS GetNumberOfProcessors;
    MP_GET_PROCESSOR_INFO GetProcessorInfo;
    void* StartupAllAPs;
    MP_STARTUP_THIS_AP StartupThisAP;
    void* SwitchBSP;
    void* EnableDisableAP;
    MP_WHO_AM_I WhoAmI;
};

#pragma pack(push, 1)
typedef struct {
    UINT32 PackageId;
    UINT32 EnabledProcessorCount;
    UINT32 CompletedProcessorCount;
    UINT32 SmxSupportedCount;
    UINT32 FeatureControlReadCount;
    UINT32 GetsecExecutedCount;
    UINT32 ChipsetPresentCount;
    UINT32 CapabilityAnd;
    UINT32 CapabilityOr;
    UINT32 FirstProcessorNumber;
    UINT32 FirstCpuid1Eax;
    UINT32 FirstCpuid1Ecx;
    UINT64 FeatureControlAnd;
    UINT64 FeatureControlOr;
    UINT64 FirstOriginalCr4;
    UINT64 FirstIa32FeatureControl;
    UINT32 FirstGetsecCapabilitiesEax;
    UINT32 Reserved;
} TXT_GETSEC_PACKAGE_REPORT;

typedef struct {
    UINT32 Signature;
    UINT16 Version;
    UINT16 Size;
    UINT32 ProbeVersion;
    UINT32 Flags;
    UINT32 BspCpuid1Eax;
    UINT32 BspCpuid1Ecx;
    UINT64 BspOriginalCr4;
    UINT64 BspIa32FeatureControl;
    UINT32 BspGetsecCapabilitiesEax;
    UINT32 Reserved0;
    UINT64 MpServicesLocateStatus;
    UINT64 MpGetNumberOfProcessorsStatus;
    UINT64 MpWhoAmIStatus;
    UINT32 ProcessorCount;
    UINT32 EnabledProcessorCount;
    UINT32 BspProcessorNumber;
    UINT32 ProcessorInfoFailureCount;
    UINT32 CompletedProcessorCount;
    UINT32 SmxSupportedCount;
    UINT32 FeatureControlReadCount;
    UINT32 GetsecExecutedCount;
    UINT32 ChipsetPresentCount;
    UINT32 StartupFailureCount;
    UINT32 PackageCount;
    UINT32 StoredPackageCount;
    UINT32 FirstFailedProcessorNumber;
    UINT64 FirstStartupThisApStatus;
    UINT32 GetsecCapabilitiesAnd;
    UINT32 GetsecCapabilitiesOr;
    UINT64 Ia32FeatureControlAnd;
    UINT64 Ia32FeatureControlOr;
    UINT32 PreTxtEsts;
    UINT32 PreTxtSpadExist;
    UINT32 PreTxtErrorCode;
    UINT32 PreTxtSpadHigh;
    UINT32 PostTxtEsts;
    UINT32 PostTxtSpadExist;
    UINT32 PostTxtErrorCode;
    UINT32 PostTxtSpadHigh;
    TXT_GETSEC_PACKAGE_REPORT Packages[MAX_PACKAGE_REPORTS];
    UINT32 ReportCrc32;
} TXT_GETSEC_REPORT;
#pragma pack(pop)

_Static_assert(sizeof(TXT_GETSEC_PACKAGE_REPORT) == 88U, "Unexpected package report layout");
_Static_assert(sizeof(TXT_GETSEC_REPORT) == 896U, "Unexpected report layout");

typedef struct {
    UINT32 Completed;
    UINT32 Flags;
    UINT32 Cpuid1Eax;
    UINT32 Cpuid1Ecx;
    UINT64 OriginalCr4;
    UINT64 Ia32FeatureControl;
    UINT32 GetsecCapabilitiesEax;
    UINT32 Reserved;
} CPU_PROBE_SAMPLE;

static EFI_GUID gReportVendorGuid = {0xe3e41d6bU, 0xc7b4U, 0x4ab0U, {0x92U,0xeaU,0xeaU,0x8dU,0x82U,0x35U,0xb6U,0x9dU}};
static EFI_GUID gReadyToBootEventGuid = {0x7ce88fb3U, 0x4bd7U, 0x4679U, {0x87U,0xa8U,0xa8U,0xd8U,0xdeU,0xe5U,0x0dU,0x2bU}};
static EFI_GUID gMpServicesGuid = {0x3fdda605U, 0xa76eU, 0x4f46U, {0xadU,0x29U,0x12U,0xf4U,0x53U,0x1bU,0x3dU,0x08U}};
static CHAR16 gReportVariableName[] = {'X','e','o','n','V','3','T','x','t','G','e','t','s','e','c','P','r','o','b','e',0};
static void* volatile gRelocationAnchor = (void*)&gReportVariableName;

static void Zero(void* data, UINTN size)
{
    UINT8* bytes = (UINT8*)data;
    UINTN i;
    for (i = 0; i < size; ++i) bytes[i] = 0;
}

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

static UINT64 ReadCr4(void)
{
    UINT64 value;
    __asm__ volatile ("mov %%cr4, %0" : "=r"(value));
    return value;
}

static void WriteCr4(UINT64 value)
{
    __asm__ volatile ("mov %0, %%cr4" :: "r"(value) : "memory");
}

static UINT64 ReadMsr(UINT32 msr)
{
    UINT32 low;
    UINT32 high;
    __asm__ volatile ("rdmsr" : "=a"(low), "=d"(high) : "c"(msr));
    return ((UINT64)high << 32) | low;
}

static UINT32 GetsecCapabilities(void)
{
    UINT32 eax = 0U;
    UINT32 ebx = 0U;
    /* GETSEC[CAPABILITIES]: query-only leaf; never SENTER/SEXIT/ACM. */
    __asm__ volatile (".byte 0x0f, 0x37" : "+a"(eax), "+b"(ebx) :: "ecx", "edx", "memory");
    return eax;
}

static UINT32 MmioRead32(UINT64 address)
{
    return *(volatile UINT32*)(UINTN)address;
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

static void ProbeCurrentProcessor(CPU_PROBE_SAMPLE* sample)
{
    UINT32 ebx;
    UINT32 edx;
    UINT64 probeCr4;
    Zero(sample, sizeof(*sample));

    Cpuid(1U, &sample->Cpuid1Eax, &ebx, &sample->Cpuid1Ecx, &edx);

    /* IA32_FEATURE_CONTROL is architecturally present on the target Haswell-EP CPUs.
     * Read only: this probe never writes this MSR. */
    sample->Ia32FeatureControl = ReadMsr(IA32_FEATURE_CONTROL);
    sample->Flags |= SAMPLE_FLAG_FEATURE_CONTROL_READ;

    if ((sample->Cpuid1Ecx & CPUID1_ECX_SMX) != 0U) {
        sample->Flags |= SAMPLE_FLAG_CPUID_SMX_SUPPORTED;
        sample->OriginalCr4 = ReadCr4();
        probeCr4 = sample->OriginalCr4;
        if ((probeCr4 & CR4_SMXE) != 0ULL) {
            sample->Flags |= SAMPLE_FLAG_CR4_SMXE_WAS_SET;
        } else {
            WriteCr4(probeCr4 | CR4_SMXE);
            sample->Flags |= SAMPLE_FLAG_CR4_SMXE_TEMPORARILY_SET;
        }

        sample->GetsecCapabilitiesEax = GetsecCapabilities();
        sample->Flags |= SAMPLE_FLAG_GETSEC_CAPABILITIES_EXECUTED;
        if ((sample->GetsecCapabilitiesEax & GETSEC_CAP_CHIPSET_PRESENT) != 0U) {
            sample->Flags |= SAMPLE_FLAG_TXT_CHIPSET_PRESENT;
        }

        if ((sample->Flags & SAMPLE_FLAG_CR4_SMXE_TEMPORARILY_SET) != 0U) {
            WriteCr4(sample->OriginalCr4);
        }
    }
    sample->Completed = 1U;
}

static void EFIAPI ProbeAp(void* Buffer)
{
    ProbeCurrentProcessor((CPU_PROBE_SAMPLE*)Buffer);
}

static TXT_GETSEC_PACKAGE_REPORT* FindOrAddPackage(TXT_GETSEC_REPORT* report, UINT32 packageId)
{
    UINT32 i;
    for (i = 0; i < report->StoredPackageCount; ++i) {
        if (report->Packages[i].PackageId == packageId) return &report->Packages[i];
    }
    if (report->StoredPackageCount >= MAX_PACKAGE_REPORTS) {
        report->Flags |= FLAG_PACKAGE_STORAGE_OVERFLOW;
        return 0;
    }

    {
        TXT_GETSEC_PACKAGE_REPORT* item = &report->Packages[report->StoredPackageCount++];
        Zero(item, sizeof(*item));
        item->PackageId = packageId;
        item->CapabilityAnd = 0xFFFFFFFFU;
        item->FeatureControlAnd = 0xFFFFFFFFFFFFFFFFULL;
        item->FirstProcessorNumber = 0xFFFFFFFFU;
        report->PackageCount = report->StoredPackageCount;
        return item;
    }
}

static void AccumulateSample(TXT_GETSEC_REPORT* report, TXT_GETSEC_PACKAGE_REPORT* package,
                             UINT32 processorNumber, const CPU_PROBE_SAMPLE* sample)
{
    if (sample->Completed == 0U) return;

    ++report->CompletedProcessorCount;
    if (package != 0) ++package->CompletedProcessorCount;

    if ((sample->Flags & SAMPLE_FLAG_CPUID_SMX_SUPPORTED) != 0U) {
        ++report->SmxSupportedCount;
        if (package != 0) ++package->SmxSupportedCount;
    }
    if ((sample->Flags & SAMPLE_FLAG_FEATURE_CONTROL_READ) != 0U) {
        if (report->FeatureControlReadCount == 0U) report->Ia32FeatureControlAnd = sample->Ia32FeatureControl;
        else report->Ia32FeatureControlAnd &= sample->Ia32FeatureControl;
        report->Ia32FeatureControlOr |= sample->Ia32FeatureControl;
        ++report->FeatureControlReadCount;

        if (package != 0) {
            if (package->FeatureControlReadCount == 0U) package->FeatureControlAnd = sample->Ia32FeatureControl;
            else package->FeatureControlAnd &= sample->Ia32FeatureControl;
            package->FeatureControlOr |= sample->Ia32FeatureControl;
            ++package->FeatureControlReadCount;
        }
    }
    if ((sample->Flags & SAMPLE_FLAG_GETSEC_CAPABILITIES_EXECUTED) != 0U) {
        if (report->GetsecExecutedCount == 0U) report->GetsecCapabilitiesAnd = sample->GetsecCapabilitiesEax;
        else report->GetsecCapabilitiesAnd &= sample->GetsecCapabilitiesEax;
        report->GetsecCapabilitiesOr |= sample->GetsecCapabilitiesEax;
        ++report->GetsecExecutedCount;

        if (package != 0) {
            if (package->GetsecExecutedCount == 0U) package->CapabilityAnd = sample->GetsecCapabilitiesEax;
            else package->CapabilityAnd &= sample->GetsecCapabilitiesEax;
            package->CapabilityOr |= sample->GetsecCapabilitiesEax;
            ++package->GetsecExecutedCount;
        }
    }
    if ((sample->Flags & SAMPLE_FLAG_TXT_CHIPSET_PRESENT) != 0U) {
        ++report->ChipsetPresentCount;
        if (package != 0) ++package->ChipsetPresentCount;
    }

    if (package != 0 && package->FirstProcessorNumber == 0xFFFFFFFFU) {
        package->FirstProcessorNumber = processorNumber;
        package->FirstCpuid1Eax = sample->Cpuid1Eax;
        package->FirstCpuid1Ecx = sample->Cpuid1Ecx;
        package->FirstOriginalCr4 = sample->OriginalCr4;
        package->FirstIa32FeatureControl = sample->Ia32FeatureControl;
        package->FirstGetsecCapabilitiesEax = sample->GetsecCapabilitiesEax;
    }
}

static int PackageEvidenceDiffers(const TXT_GETSEC_PACKAGE_REPORT* a, const TXT_GETSEC_PACKAGE_REPORT* b)
{
    int aChipsetAll = (a->GetsecExecutedCount != 0U && a->ChipsetPresentCount == a->GetsecExecutedCount);
    int bChipsetAll = (b->GetsecExecutedCount != 0U && b->ChipsetPresentCount == b->GetsecExecutedCount);
    return a->CapabilityAnd != b->CapabilityAnd ||
           a->CapabilityOr != b->CapabilityOr ||
           a->FeatureControlAnd != b->FeatureControlAnd ||
           a->FeatureControlOr != b->FeatureControlOr ||
           aChipsetAll != bChipsetAll;
}

static void FinalizeReport(TXT_GETSEC_REPORT* report)
{
    UINT32 i;
    int complete = (report->Flags & FLAG_MP_SERVICES_PRESENT) != 0U &&
                   report->MpGetNumberOfProcessorsStatus == EFI_SUCCESS &&
                   report->EnabledProcessorCount != 0U &&
                   report->ProcessorInfoFailureCount == 0U &&
                   report->StartupFailureCount == 0U &&
                   report->CompletedProcessorCount == report->EnabledProcessorCount;

    if (complete) report->Flags |= FLAG_ALL_ENABLED_PROCESSORS_COMPLETED;
    if (complete && report->GetsecExecutedCount == report->EnabledProcessorCount)
        report->Flags |= FLAG_ALL_ENABLED_PROCESSORS_GETSEC_EXECUTED;
    if (complete && report->GetsecExecutedCount == report->EnabledProcessorCount &&
        report->ChipsetPresentCount == report->EnabledProcessorCount)
        report->Flags |= FLAG_ALL_ENABLED_PROCESSORS_CHIPSET_PRESENT;

    if (report->GetsecExecutedCount > 1U && report->GetsecCapabilitiesAnd != report->GetsecCapabilitiesOr)
        report->Flags |= FLAG_CAPABILITY_ASYMMETRY;
    if (report->FeatureControlReadCount > 1U && report->Ia32FeatureControlAnd != report->Ia32FeatureControlOr)
        report->Flags |= FLAG_FEATURE_CONTROL_ASYMMETRY;

    for (i = 1U; i < report->StoredPackageCount; ++i) {
        if (PackageEvidenceDiffers(&report->Packages[0], &report->Packages[i])) {
            report->Flags |= FLAG_PACKAGE_ASYMMETRY;
            break;
        }
    }

    if (report->PreTxtEsts != report->PostTxtEsts ||
        report->PreTxtSpadExist != report->PostTxtSpadExist ||
        report->PreTxtErrorCode != report->PostTxtErrorCode ||
        report->PreTxtSpadHigh != report->PostTxtSpadHigh)
        report->Flags |= FLAG_TXT_PUBLIC_CHANGED_DURING_PROBE;

    if (report->GetsecExecutedCount == 0U) report->GetsecCapabilitiesAnd = 0U;
    if (report->FeatureControlReadCount == 0U) report->Ia32FeatureControlAnd = 0ULL;
    for (i = 0U; i < report->StoredPackageCount; ++i) {
        if (report->Packages[i].GetsecExecutedCount == 0U) report->Packages[i].CapabilityAnd = 0U;
        if (report->Packages[i].FeatureControlReadCount == 0U) report->Packages[i].FeatureControlAnd = 0ULL;
    }
}

static void CopyBspFlags(TXT_GETSEC_REPORT* report, const CPU_PROBE_SAMPLE* bsp)
{
    if ((bsp->Flags & SAMPLE_FLAG_CPUID_SMX_SUPPORTED) != 0U) report->Flags |= FLAG_BSP_CPUID_SMX_SUPPORTED;
    if ((bsp->Flags & SAMPLE_FLAG_CR4_SMXE_WAS_SET) != 0U) report->Flags |= FLAG_BSP_CR4_SMXE_WAS_SET;
    if ((bsp->Flags & SAMPLE_FLAG_CR4_SMXE_TEMPORARILY_SET) != 0U) report->Flags |= FLAG_BSP_CR4_SMXE_TEMPORARILY_SET;
    if ((bsp->Flags & SAMPLE_FLAG_GETSEC_CAPABILITIES_EXECUTED) != 0U) report->Flags |= FLAG_BSP_GETSEC_CAPABILITIES_EXECUTED;
    if ((bsp->Flags & SAMPLE_FLAG_TXT_CHIPSET_PRESENT) != 0U) report->Flags |= FLAG_BSP_TXT_CHIPSET_PRESENT;
    report->BspCpuid1Eax = bsp->Cpuid1Eax;
    report->BspCpuid1Ecx = bsp->Cpuid1Ecx;
    report->BspOriginalCr4 = bsp->OriginalCr4;
    report->BspIa32FeatureControl = bsp->Ia32FeatureControl;
    report->BspGetsecCapabilitiesEax = bsp->GetsecCapabilitiesEax;
}

static void ProbeProcessors(EFI_SYSTEM_TABLE* systemTable, TXT_GETSEC_REPORT* report)
{
    EFI_MP_SERVICES_PROTOCOL* mp = 0;
    EFI_BOOT_SERVICES* bs = systemTable->BootServices;
    UINTN processorCount = 0U;
    UINTN enabledCount = 0U;
    UINTN bspNumber = (UINTN)-1;
    UINTN i;
    CPU_PROBE_SAMPLE sample;
    EFI_PROCESSOR_INFORMATION info;

    report->BspProcessorNumber = 0xFFFFFFFFU;
    report->FirstFailedProcessorNumber = 0xFFFFFFFFU;
    report->MpServicesLocateStatus = bs->LocateProtocol(&gMpServicesGuid, 0, (void**)&mp);
    if (report->MpServicesLocateStatus != EFI_SUCCESS || mp == 0 || mp->GetNumberOfProcessors == 0 ||
        mp->GetProcessorInfo == 0 || mp->StartupThisAP == 0 || mp->WhoAmI == 0) {
        /* Fallback still captures the BSP so a missing MP protocol is explicit rather than silent. */
        TXT_GETSEC_PACKAGE_REPORT* package = FindOrAddPackage(report, 0U);
        report->ProcessorCount = 1U;
        report->EnabledProcessorCount = 1U;
        if (package != 0) package->EnabledProcessorCount = 1U;
        ProbeCurrentProcessor(&sample);
        CopyBspFlags(report, &sample);
        AccumulateSample(report, package, 0U, &sample);
        return;
    }

    report->Flags |= FLAG_MP_SERVICES_PRESENT;
    report->MpGetNumberOfProcessorsStatus = mp->GetNumberOfProcessors(mp, &processorCount, &enabledCount);
    if (report->MpGetNumberOfProcessorsStatus != EFI_SUCCESS) {
        TXT_GETSEC_PACKAGE_REPORT* package = FindOrAddPackage(report, 0U);
        report->ProcessorCount = 1U;
        report->EnabledProcessorCount = 1U;
        if (package != 0) package->EnabledProcessorCount = 1U;
        ProbeCurrentProcessor(&sample);
        CopyBspFlags(report, &sample);
        AccumulateSample(report, package, 0U, &sample);
        return;
    }

    report->ProcessorCount = (UINT32)(processorCount > 0xFFFFFFFFULL ? 0xFFFFFFFFULL : processorCount);
    report->EnabledProcessorCount = (UINT32)(enabledCount > 0xFFFFFFFFULL ? 0xFFFFFFFFULL : enabledCount);
    report->MpWhoAmIStatus = mp->WhoAmI(mp, &bspNumber);
    if (report->MpWhoAmIStatus != EFI_SUCCESS || bspNumber >= processorCount) {
        bspNumber = (UINTN)-1;
        for (i = 0U; i < processorCount; ++i) {
            if (mp->GetProcessorInfo(mp, i, &info) == EFI_SUCCESS && (info.StatusFlag & PROCESSOR_AS_BSP_BIT) != 0U) {
                bspNumber = i;
                break;
            }
        }
    }
    if (bspNumber != (UINTN)-1 && bspNumber <= 0xFFFFFFFFULL) report->BspProcessorNumber = (UINT32)bspNumber;

    /* Probe BSP first so each package's first sample is deterministic where possible. */
    if (bspNumber != (UINTN)-1) {
        EFI_STATUS bspInfoStatus = mp->GetProcessorInfo(mp, bspNumber, &info);
        TXT_GETSEC_PACKAGE_REPORT* package = 0;
        if (bspInfoStatus == EFI_SUCCESS) {
            package = FindOrAddPackage(report, info.Location.Package);
            if (package != 0) ++package->EnabledProcessorCount;
        } else {
            ++report->ProcessorInfoFailureCount;
            package = FindOrAddPackage(report, 0xFFFFFFFFU);
            if (package != 0) ++package->EnabledProcessorCount;
        }
        ProbeCurrentProcessor(&sample);
        CopyBspFlags(report, &sample);
        AccumulateSample(report, package, (UINT32)bspNumber, &sample);
    }

    for (i = 0U; i < processorCount; ++i) {
        TXT_GETSEC_PACKAGE_REPORT* package;
        EFI_STATUS status;
        if (i == bspNumber) continue;
        status = mp->GetProcessorInfo(mp, i, &info);
        if (status != EFI_SUCCESS) {
            ++report->ProcessorInfoFailureCount;
            continue;
        }
        if ((info.StatusFlag & PROCESSOR_ENABLED_BIT) == 0U) continue;

        package = FindOrAddPackage(report, info.Location.Package);
        if (package != 0) ++package->EnabledProcessorCount;
        Zero(&sample, sizeof(sample));
        status = mp->StartupThisAP(mp, ProbeAp, i, 0, AP_TIMEOUT_US, &sample, 0);
        if (status != EFI_SUCCESS || sample.Completed == 0U) {
            ++report->StartupFailureCount;
            if (report->FirstFailedProcessorNumber == 0xFFFFFFFFU) {
                report->FirstFailedProcessorNumber = (UINT32)(i > 0xFFFFFFFFULL ? 0xFFFFFFFFULL : i);
                report->FirstStartupThisApStatus = status;
            }
            continue;
        }
        AccumulateSample(report, package, (UINT32)i, &sample);
    }

    /* If WhoAmI failed so badly that BSP could not be identified, preserve a BSP-only sample explicitly. */
    if (bspNumber == (UINTN)-1) {
        ProbeCurrentProcessor(&sample);
        CopyBspFlags(report, &sample);
    }
}

static void EFIAPI TxtGetsecReadyToBoot(EFI_EVENT Event, void* Context)
{
    EFI_SYSTEM_TABLE* systemTable = (EFI_SYSTEM_TABLE*)Context;
    TXT_GETSEC_REPORT report;
    (void)Event;

    if (systemTable == 0 || systemTable->RuntimeServices == 0 || systemTable->RuntimeServices->SetVariable == 0 ||
        systemTable->BootServices == 0 || systemTable->BootServices->LocateProtocol == 0) {
        return;
    }

    Zero(&report, sizeof(report));
    report.Signature = REPORT_SIGNATURE;
    report.Version = REPORT_VERSION;
    report.Size = (UINT16)sizeof(report);
    report.ProbeVersion = PROBE_VERSION;
    report.GetsecCapabilitiesAnd = 0xFFFFFFFFU;
    report.Ia32FeatureControlAnd = 0xFFFFFFFFFFFFFFFFULL;

    /* Same fixed TXT public registers used by the Grantley reference stack. Read-only. */
    report.PreTxtEsts = MmioRead32(TXT_ESTS);
    report.PreTxtSpadExist = MmioRead32(TXT_SPAD_EXIST);
    report.PreTxtErrorCode = MmioRead32(TXT_ERRORCODE);
    report.PreTxtSpadHigh = MmioRead32(TXT_SPAD_HIGH);

    ProbeProcessors(systemTable, &report);

    report.PostTxtEsts = MmioRead32(TXT_ESTS);
    report.PostTxtSpadExist = MmioRead32(TXT_SPAD_EXIST);
    report.PostTxtErrorCode = MmioRead32(TXT_ERRORCODE);
    report.PostTxtSpadHigh = MmioRead32(TXT_SPAD_HIGH);
    FinalizeReport(&report);

    report.ReportCrc32 = 0U;
    report.ReportCrc32 = Crc32(&report, sizeof(report));
    (void)systemTable->RuntimeServices->SetVariable(
        gReportVariableName,
        &gReportVendorGuid,
        EFI_VARIABLE_BOOTSERVICE_ACCESS | EFI_VARIABLE_RUNTIME_ACCESS,
        sizeof(report),
        &report);
}

EFI_STATUS EFIAPI TxtGetsecDxeEntry(EFI_HANDLE ImageHandle, EFI_SYSTEM_TABLE* SystemTable)
{
    EFI_EVENT readyEvent = 0;
    (void)ImageHandle;
    (void)gRelocationAnchor;

    if (SystemTable == 0 || SystemTable->BootServices == 0 || SystemTable->RuntimeServices == 0) {
        return EFI_SUCCESS;
    }
    if (SystemTable->BootServices->Hdr.HeaderSize < sizeof(EFI_BOOT_SERVICES) ||
        SystemTable->BootServices->CreateEventEx == 0) {
        return EFI_SUCCESS;
    }

    /* Dispatch is inert: perform the bounded read-only/query probe only at ReadyToBoot. */
    (void)SystemTable->BootServices->CreateEventEx(
        EVT_NOTIFY_SIGNAL,
        TPL_CALLBACK,
        TxtGetsecReadyToBoot,
        SystemTable,
        &gReadyToBootEventGuid,
        &readyEvent);
    return EFI_SUCCESS;
}
