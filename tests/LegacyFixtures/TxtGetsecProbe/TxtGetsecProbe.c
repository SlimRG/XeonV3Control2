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

#define REPORT_SIGNATURE 0x31534754U /* "TGS1" */
#define REPORT_VERSION 1U
#define PROBE_VERSION 0x00010000U

#define CPUID1_ECX_SMX (1U << 6)
#define CR4_SMXE (1ULL << 14)
#define FLAG_CPUID_SMX_SUPPORTED (1U << 0)
#define FLAG_CR4_SMXE_WAS_SET (1U << 1)
#define FLAG_CR4_SMXE_TEMPORARILY_SET (1U << 2)
#define FLAG_GETSEC_CAPABILITIES_EXECUTED (1U << 3)
#define FLAG_TXT_CHIPSET_PRESENT (1U << 4)

#define GETSEC_CAP_CHIPSET_PRESENT (1U << 0)
#define GETSEC_CAP_ENTERACCS (1U << 2)
#define GETSEC_CAP_EXITAC (1U << 3)
#define GETSEC_CAP_SENTER (1U << 4)
#define GETSEC_CAP_SEXIT (1U << 5)
#define GETSEC_CAP_PARAMETERS (1U << 6)
#define GETSEC_CAP_SMCTRL (1U << 7)
#define GETSEC_CAP_WAKEUP (1U << 8)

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

typedef EFI_STATUS (EFIAPI *EFI_TEXT_STRING)(void* This, CHAR16* String);
typedef EFI_STATUS (EFIAPI *EFI_SET_VARIABLE)(CHAR16* VariableName, EFI_GUID* VendorGuid,
                                               UINT32 Attributes, UINTN DataSize, void* Data);

typedef struct {
    void* Reset;
    EFI_TEXT_STRING OutputString;
    void* TestString;
    void* QueryMode;
    void* SetMode;
    void* SetAttribute;
    void* ClearScreen;
    void* SetCursorPosition;
    void* EnableCursor;
    void* Mode;
} EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL;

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
    EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL* ConOut;
    EFI_HANDLE StandardErrorHandle;
    EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL* StdErr;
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
    UINT32 ProbeVersion;
    UINT32 Flags;
    UINT32 Cpuid1Eax;
    UINT32 Cpuid1Ecx;
    UINT64 OriginalCr4;
    UINT32 GetsecCapabilitiesEax;
    UINT32 Reserved0;
    UINT64 Reserved1;
    UINT32 Reserved2;
    UINT32 ReportCrc32;
} TXT_GETSEC_REPORT;
#pragma pack(pop)

_Static_assert(sizeof(TXT_GETSEC_REPORT) == 56U, "Unexpected report layout");

static EFI_GUID gReportVendorGuid = {0xe3e41d6bU, 0xc7b4U, 0x4ab0U, {0x92U,0xeaU,0xeaU,0x8dU,0x82U,0x35U,0xb6U,0x9dU}};
static CHAR16 gReportVariableName[] = {'X','e','o','n','V','3','T','x','t','G','e','t','s','e','c','P','r','o','b','e',0};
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

static UINT32 GetsecCapabilities(void)
{
    UINT32 eax = 0U;
    UINT32 ebx = 0U;
    /* GETSEC[CAPABILITIES]: EAX=0, EBX=0.  Query-only leaf; no SENTER/SEXIT. */
    __asm__ volatile (".byte 0x0f, 0x37" : "+a"(eax), "+b"(ebx) :: "ecx", "edx", "memory");
    return eax;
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

static void Output(EFI_SYSTEM_TABLE* st, CHAR16* text)
{
    if (st != 0 && st->ConOut != 0 && st->ConOut->OutputString != 0) {
        (void)st->ConOut->OutputString(st->ConOut, text);
    }
}

static void OutputAscii(EFI_SYSTEM_TABLE* st, const char* text)
{
    CHAR16 buffer[192];
    UINTN i = 0;
    while (text[i] != 0 && i + 1U < (sizeof(buffer) / sizeof(buffer[0]))) {
        buffer[i] = (CHAR16)(UINT8)text[i];
        ++i;
    }
    buffer[i] = 0;
    Output(st, buffer);
}

static void OutputHex32(EFI_SYSTEM_TABLE* st, UINT32 value)
{
    static const char hex[] = "0123456789ABCDEF";
    char text[11];
    UINT32 shift;
    UINTN i = 0;
    text[i++] = '0';
    text[i++] = 'x';
    for (shift = 28U; ; shift -= 4U) {
        text[i++] = hex[(value >> shift) & 0xFU];
        if (shift == 0U) break;
    }
    text[i] = 0;
    OutputAscii(st, text);
}

static void OutputHex64(EFI_SYSTEM_TABLE* st, UINT64 value)
{
    static const char hex[] = "0123456789ABCDEF";
    char text[19];
    UINT32 shift;
    UINTN i = 0;
    text[i++] = '0';
    text[i++] = 'x';
    for (shift = 60U; ; shift -= 4U) {
        text[i++] = hex[(UINT32)((value >> shift) & 0xFULL)];
        if (shift == 0U) break;
    }
    text[i] = 0;
    OutputAscii(st, text);
}

static void OutputBool(EFI_SYSTEM_TABLE* st, UINT32 value)
{
    OutputAscii(st, value != 0U ? "1" : "0");
}

EFI_STATUS EFIAPI TxtGetsecProbeEntry(EFI_HANDLE ImageHandle, EFI_SYSTEM_TABLE* SystemTable)
{
    TXT_GETSEC_REPORT report;
    UINT8* bytes = (UINT8*)&report;
    UINTN i;
    UINT32 ebx;
    UINT32 edx;
    EFI_STATUS variableStatus = 1ULL;
    (void)ImageHandle;
    (void)gRelocationAnchor;

    for (i = 0; i < sizeof(report); ++i) bytes[i] = 0;
    report.Signature = REPORT_SIGNATURE;
    report.Version = REPORT_VERSION;
    report.Size = (UINT16)sizeof(report);
    report.ProbeVersion = PROBE_VERSION;

    Cpuid(1U, &report.Cpuid1Eax, &ebx, &report.Cpuid1Ecx, &edx);
    if ((report.Cpuid1Ecx & CPUID1_ECX_SMX) != 0U) {
        UINT64 probeCr4;
        report.Flags |= FLAG_CPUID_SMX_SUPPORTED;
        report.OriginalCr4 = ReadCr4();
        probeCr4 = report.OriginalCr4;
        if ((probeCr4 & CR4_SMXE) != 0ULL) {
            report.Flags |= FLAG_CR4_SMXE_WAS_SET;
        } else {
            probeCr4 |= CR4_SMXE;
            WriteCr4(probeCr4);
            report.Flags |= FLAG_CR4_SMXE_TEMPORARILY_SET;
        }

        report.GetsecCapabilitiesEax = GetsecCapabilities();
        report.Flags |= FLAG_GETSEC_CAPABILITIES_EXECUTED;
        if ((report.GetsecCapabilitiesEax & GETSEC_CAP_CHIPSET_PRESENT) != 0U) {
            report.Flags |= FLAG_TXT_CHIPSET_PRESENT;
        }

        if ((report.Flags & FLAG_CR4_SMXE_TEMPORARILY_SET) != 0U) {
            WriteCr4(report.OriginalCr4);
        }
    }

    report.ReportCrc32 = 0U;
    report.ReportCrc32 = Crc32(&report, sizeof(report));

    if (SystemTable != 0 && SystemTable->RuntimeServices != 0 &&
        SystemTable->RuntimeServices->SetVariable != 0) {
        variableStatus = SystemTable->RuntimeServices->SetVariable(
            gReportVariableName,
            &gReportVendorGuid,
            EFI_VARIABLE_BOOTSERVICE_ACCESS | EFI_VARIABLE_RUNTIME_ACCESS,
            sizeof(report),
            &report);
    }

    OutputAscii(SystemTable, "\r\nXeonV3 TXT GETSEC capability probe v1\r\n");
    OutputAscii(SystemTable, "CPUID.1:ECX SMX = ");
    OutputBool(SystemTable, (report.Flags & FLAG_CPUID_SMX_SUPPORTED) != 0U);
    OutputAscii(SystemTable, "\r\n");
    if ((report.Flags & FLAG_GETSEC_CAPABILITIES_EXECUTED) != 0U) {
        OutputAscii(SystemTable, "GETSEC[CAPABILITIES].EAX = ");
        OutputHex32(SystemTable, report.GetsecCapabilitiesEax);
        OutputAscii(SystemTable, "\r\nTXT-capable chipset present (bit0) = ");
        OutputBool(SystemTable, report.GetsecCapabilitiesEax & GETSEC_CAP_CHIPSET_PRESENT);
        OutputAscii(SystemTable, "\r\nENTERACCS/EXITAC/SENTER/SEXIT/PARAMETERS/SMCTRL/WAKEUP = ");
        OutputBool(SystemTable, report.GetsecCapabilitiesEax & GETSEC_CAP_ENTERACCS);
        OutputAscii(SystemTable, "/");
        OutputBool(SystemTable, report.GetsecCapabilitiesEax & GETSEC_CAP_EXITAC);
        OutputAscii(SystemTable, "/");
        OutputBool(SystemTable, report.GetsecCapabilitiesEax & GETSEC_CAP_SENTER);
        OutputAscii(SystemTable, "/");
        OutputBool(SystemTable, report.GetsecCapabilitiesEax & GETSEC_CAP_SEXIT);
        OutputAscii(SystemTable, "/");
        OutputBool(SystemTable, report.GetsecCapabilitiesEax & GETSEC_CAP_PARAMETERS);
        OutputAscii(SystemTable, "/");
        OutputBool(SystemTable, report.GetsecCapabilitiesEax & GETSEC_CAP_SMCTRL);
        OutputAscii(SystemTable, "/");
        OutputBool(SystemTable, report.GetsecCapabilitiesEax & GETSEC_CAP_WAKEUP);
        OutputAscii(SystemTable, "\r\n");
    } else {
        OutputAscii(SystemTable, "GETSEC was NOT executed because CPUID does not expose SMX.\r\n");
    }
    OutputAscii(SystemTable, "Volatile UEFI report variable write status = ");
    OutputHex64(SystemTable, variableStatus);
    OutputAscii(SystemTable, "\r\nBoot Windows WITHOUT reset, then use Copy full information.\r\n\r\n");
    return EFI_SUCCESS;
}
