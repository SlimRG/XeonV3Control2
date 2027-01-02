#ifndef _WIN32
#define _GNU_SOURCE
#endif
#include <assert.h>
#include <stdio.h>
#include <setjmp.h>
#include <string.h>
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#include <sys/mman.h>
#endif

#define TURBO_UNLOCK_TEST
#include "TurboUnlockDxe.c"

typedef struct {
    uint32_t Signature, Microcode;
    uint64_t FlexRatio, PlatformInfo, Mailbox, Mailbox3, Limits[3], Uncore, Rapl, RaplUnits, Icc, PowerCtl, A01, Epb;
    uint8_t Ratio;
    unsigned Writes;
    uint32_t Uv[UV_DOMAIN_COUNT];
    unsigned Fivr3Writes;
    uint32_t FivrPayload[4];
    unsigned FivrParams;
    int UnknownFault;
    int FaultsDisabled;
    uint32_t SvidPayload;
    unsigned SvidWrites;
    int RejectSvid;
    int RejectSvidOnce;
    uint8_t RejectSvidCode;
    int RejectFivrRestoreOnce;
    int RejectUv;
    int RejectUvZero;
    uint8_t RejectCacheCode;
    unsigned UvWrites[UV_DOMAIN_COUNT];
    unsigned UvReads;
    int VaryUvReadback, CoreResetsSa;
    int RejectWrite;
    int RejectRapl;
    int RejectIcc;
    uint64_t RejectedSelector;
    unsigned RejectedSelectorWrites;
} TEST_CPU;

enum { F8dSockets = 2, F8dCoresPerSocket = 18, F8dThreadsPerCore = 2,
    F8dProcessorCount = F8dSockets * F8dCoresPerSocket * F8dThreadsPerCore };

static TEST_CPU cpus[5];
static EFI_PROCESSOR_INFORMATION processors[MaxThreads];
static size_t total, bsp, running, failedAp, failedReachAp, failedLockAp, patchedProcessor, row;
static jmp_buf apTimeout;
static int abortUvWrite;
static size_t stall;
static const void *eventContext;
static EFI_EVENT_NOTIFY notify;
static char output[10][640];
static EFI_EVENT_NOTIFY notifyEndOfDxe;
static int nativeS3, skipEndOfDxe, rejectEndOfDxe;
static int useVariables, variablePresent, rejectVariableWrite, rejectDiagWrite, useGop;
static size_t variableStoredSize; /* 0: the full record */
static size_t variableReads, variableWrites, blits, textBadges, freedHandleLists, diagArmed, diagCleared;
static S3_TABLE_DUMP savedTableDump;
static EFI_TEXT_OUTPUT_MODE textMode;
static SETUP_SETTINGS savedSettings;
static BOOT_DIAGNOSTIC savedDiagnostic;
static size_t savedDiagnosticSize, diagWrites;
enum { EfiPageSize = 4096 };
typedef struct {
    S3_CPU_DATA Data, OtherData;
    S3_REGISTER_TABLE Pre[MaxThreads], Post[MaxThreads];
    S3_MSR_ENTRY Entries[MaxThreads][12];
    _Alignas(EfiPageSize) uint8_t Pages[MAX_SOCKETS][EfiPageSize];
} TEST_NVS;
static TEST_NVS *nvs;
static uint64_t nvsAddress;
static EFI_MEMORY_DESCRIPTOR mapBuffer;
static size_t allocatedPages, freedPages, failPageAt;
static int diagVariablePresent;
static EFI_STATUS EFIAPI AllocateTestPages(uint32_t mode, uint32_t type, size_t count, uint64_t *address)
{
    assert(count == 1);
    if (mode == AllocateAddress) {
        assert(type == RuntimeServicesData);
        return EFI_NOT_FOUND; // the fixed reservation is unavailable in tests
    }
    assert(mode == AllocateMaxAddress && *address == UINT32_MAX &&
           (type == AcpiNvs || type == RuntimeServicesData));
    if (allocatedPages == failPageAt) return EFI_UNSUPPORTED;
    assert(allocatedPages < MAX_SOCKETS);
    *address = (uintptr_t)nvs->Pages[allocatedPages++];
    return EFI_SUCCESS;
}
static EFI_STATUS EFIAPI FreeTestPages(uint64_t address, size_t count)
{
    assert(count == 1 && freedPages < allocatedPages);
    assert(address == (uintptr_t)nvs->Pages[freedPages++]);
    return EFI_SUCCESS;
}

static size_t pcdDataToken; /* 0: use 0x1C */
static size_t pcdWrongWidthToken;
static uint64_t pcdSecondAddress;

static size_t TestDataToken(void)
{
    return pcdDataToken ? pcdDataToken : 0x1C;
}

static EFI_STATUS EFIAPI GetNextPcdToken(const EFI_GUID *guid, size_t *token)
{
    assert(guid == NULL);
    for (size_t candidate = *token + 1; candidate <= 0x1C; ++candidate) {
        if (candidate == TestDataToken() || candidate == pcdWrongWidthToken || (candidate == 0x1B && pcdSecondAddress != 0)) {
            *token = candidate;
            return EFI_SUCCESS;
        }
    }
    return EFI_NOT_FOUND;
}

static size_t EFIAPI GetPcdSize(size_t token)
{
    assert(token == TestDataToken() || token == pcdWrongWidthToken || (token == 0x1B && pcdSecondAddress != 0));
    return token == pcdWrongWidthToken ? sizeof(uint32_t) : sizeof(uint64_t);
}

static uint64_t EFIAPI GetPcd64(size_t token)
{
    if (token == 0x1B && pcdSecondAddress != 0) return pcdSecondAddress;
    assert(token == TestDataToken() && token != pcdWrongWidthToken);
    return nvsAddress;
}

static AMI_PCD_PROTOCOL pcd = {.Get64 = GetPcd64, .GetSize = GetPcdSize, .GetNextToken = GetNextPcdToken};

static uint8_t hiiExportBuffer[768];
static uint8_t intelSetupWork[0x2000];
static EFI_HANDLE hiiHandles[1];
static size_t hiiExportSize;

static EFI_STATUS EFIAPI AllocatePool(uint32_t type, size_t size, void **buffer)
{
    assert(type == BootServicesData);
    if (hiiExportSize != 0) {
        if (size == hiiExportSize) {
            assert(hiiExportSize <= sizeof(hiiExportBuffer));
            *buffer = hiiExportBuffer;
            return EFI_SUCCESS;
        }
        if (size == sizeof(intelSetupWork)) {
            *buffer = intelSetupWork;
            return EFI_SUCCESS;
        }
    }
    assert(size >= sizeof(mapBuffer));
    *buffer = &mapBuffer;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI FreePool(void *buffer)
{
    assert(buffer == &mapBuffer || (hiiExportSize != 0 &&
        (buffer == hiiExportBuffer || buffer == intelSetupWork || buffer == hiiHandles)));
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI GetMemoryMap(size_t *size, void *buffer, size_t *key, size_t *stride, uint32_t *version)
{
    *key = 1;
    *stride = sizeof(mapBuffer);
    *version = 1;
    assert(buffer == NULL || *size >= sizeof(mapBuffer));
    *size = sizeof(mapBuffer);
    if (buffer == NULL) return EFI_BUFFER_TOO_SMALL;
    *(EFI_MEMORY_DESCRIPTOR *)buffer = (EFI_MEMORY_DESCRIPTOR){.Type = AcpiNvs, .PhysicalStart = (uintptr_t)nvs,
        .NumberOfPages = (sizeof(*nvs) + EfiPageSize - 1) / EfiPageSize};
    return EFI_SUCCESS;
}

static CPU_REGISTERS Cpuid(uint32_t leaf)
{
    if (leaf == 0) return (CPU_REGISTERS){6, 0x756E6547, 0x6C65746E, 0x49656E69};
    if (leaf == 1) return (CPU_REGISTERS){cpus[processors[running].Package].Signature, 0, 0, 1U << 5};
    assert(leaf == 6);
    return (CPU_REGISTERS){2, 0, 0, 0};
}

static int UvPackageId(uint32_t *id) { *id = processors[running].Package; return 1; }

static uint8_t mTestPostCode;
static void WritePostCode(uint8_t code) { mTestPostCode = code; }

static uint64_t ReadMsr(uint32_t index)
{
    TEST_CPU *cpu = &cpus[processors[running].Package];
    if (index == MSR_BIOS_SIGN_ID) return (uint64_t)(running == patchedProcessor ? 0x43 : cpu->Microcode) << 32;
    if (index == MSR_FLEX_RATIO) return cpu->FlexRatio;
    if (index == MSR_OC_MAILBOX) return cpu->Mailbox;
    if (index == MSR_PLATFORM_INFO) return cpu->PlatformInfo;
    if (index == MSR_UNCORE_RATIO_LIMIT) return cpu->Uncore;
    if (index == MSR_PACKAGE_POWER_LIMIT) return cpu->Rapl;
    if (index == MSR_PKG_CURRENT_LIMIT) return cpu->Icc;
    if (index == MSR_POWER_CTL) return cpu->PowerCtl;
    if (index == MSR_EPB_CONTROL) return cpu->A01;
    if (index == MSR_EPB) return cpu->Epb;
    if (index == MSR_RAPL_POWER_UNIT) return cpu->RaplUnits;
    assert(index >= MSR_TURBO_RATIO_LIMIT && index <= MSR_TURBO_RATIO_LIMIT + 2);
    return cpu->Limits[index - MSR_TURBO_RATIO_LIMIT];
}

static void WriteMsr(uint32_t index, uint64_t value)
{
    TEST_CPU *cpu = &cpus[processors[running].Package];
    if (index == MSR_BIOS_SIGN_ID) { assert(value == 0); return; }
    if (index == MSR_PACKAGE_POWER_LIMIT) { if (!cpu->RejectRapl) cpu->Rapl = value; return; }
    if (index == MSR_PKG_CURRENT_LIMIT) { if (!cpu->RejectIcc) cpu->Icc = value; return; }
    if (index == MSR_POWER_CTL) { cpu->PowerCtl = value; return; }
    if (index == MSR_EPB_CONTROL) { cpu->A01 = value; return; }
    if (index == MSR_EPB) { cpu->Epb = value; return; }
    if (index == MSR_UNCORE_RATIO_LIMIT) { cpu->Uncore = value; return; }
    if (index == MSR_FLEX_RATIO) { cpu->FlexRatio = value; return; }
    if (index == MSR_OC_MAILBOX) {
        uint32_t cmd = (uint32_t)(value >> 32) & 0xFFU;
        uint32_t domain = (uint32_t)(value >> 40) & 7U;
        if (cmd == 1) cpu->Mailbox = cpu->Ratio;
        else if (cmd == 0x10) {
            assert(domain == 0 || domain == 2 || domain == 3);
            cpu->Mailbox = domain == 3 ? cpu->Mailbox3 : cpu->Uv[domain / 2];
            if (cpu->VaryUvReadback) cpu->Mailbox ^= cpu->UvReads++ & 1U;
        } else if (cmd == 0x11) {
            cpu->Mailbox = 0;
            if (domain == 0 || domain == 2) {
                size_t uvIndex = domain / 2;
                ++cpu->UvWrites[uvIndex];
                if (domain == 0 && cpu->CoreResetsSa) cpu->Mailbox3 = 0;
                if (domain == 2 && cpu->RejectFivrRestoreOnce && (uint32_t)value == 0) {
                    --cpu->RejectFivrRestoreOnce;
                    cpu->Mailbox = UINT64_C(1) << 32;
                } else if (domain == 2 && cpu->RejectCacheCode != 0) cpu->Mailbox = (uint64_t)cpu->RejectCacheCode << 32;
                else if (!cpu->RejectUv && !(cpu->RejectUvZero && ((uint32_t)value & UV_MASK) == 0)) cpu->Uv[uvIndex] = (uint32_t)value;
                if (abortUvWrite && running != bsp) {
                    abortUvWrite = 0;
                    longjmp(apTimeout, 1);
                }
            } else {
                assert(domain == 3);
                cpu->Mailbox3 = (uint32_t)value;
                ++cpu->Fivr3Writes;
                if (abortUvWrite && running != bsp) {
                    abortUvWrite = 0;
                    longjmp(apTimeout, 1);
                }
            }
        } else if (cmd == 0x14) {
            assert(domain == 0 && !(uint32_t)value && cpu->FivrParams);
            cpu->Mailbox = cpu->FaultsDisabled ? 2 : cpu->UnknownFault ? 0 : cpu->FivrPayload[cpu->FivrParams - 1];
        } else if (cmd == 0x15) {
            assert(domain == 0 && cpu->FivrParams < 4);
            /* FIVR faults (OVP/OCP) must stay enabled on every write, in every scenario. */
            assert(((uint32_t)value & FIVR_FAULTS_ENABLE) != 0);
            cpu->FivrPayload[cpu->FivrParams++] = (uint32_t)value;
            cpu->Mailbox = 0;
        } else {
            assert(cmd == 0x13 && domain == 0);
            ++cpu->SvidWrites;
            cpu->SvidPayload = (uint32_t)value;
            int reject = cpu->RejectSvid || cpu->RejectSvidOnce;
            if (cpu->RejectSvidOnce) --cpu->RejectSvidOnce;
            cpu->Mailbox = reject ? ((uint64_t)(cpu->RejectSvidCode ? cpu->RejectSvidCode : 0x02) << 32) : 0;
        }
        return;
    }
    assert(index >= MSR_TURBO_RATIO_LIMIT && index <= MSR_TURBO_RATIO_LIMIT + 2);
    ++cpu->Writes;
    if (index == MSR_TURBO_RATIO_LIMIT + 2 && cpu->RejectedSelector != 0 && value == cpu->RejectedSelector) {
        ++cpu->RejectedSelectorWrites;
        return;
    }
    if (!cpu->RejectWrite) cpu->Limits[index - MSR_TURBO_RATIO_LIMIT] = value;
}

static EFI_STATUS EFIAPI Count(EFI_MP_SERVICES *mp, size_t *count, size_t *enabled)
{
    (void)mp;
    *count = *enabled = total;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI Info(EFI_MP_SERVICES *mp, size_t index, EFI_PROCESSOR_INFORMATION *info)
{
    (void)mp;
    *info = processors[index];
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI WhoAmI(EFI_MP_SERVICES *mp, size_t *index)
{
    (void)mp;
    *index = running;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI Start(EFI_MP_SERVICES *mp, EFI_AP_PROCEDURE procedure, size_t index,
                               EFI_EVENT wait, size_t timeout, void *context, uint8_t *finished)
{
    (void)mp;
    assert(wait == NULL && finished == NULL && index != bsp && running == bsp && timeout > 0);
    if (index == failedAp) return EFI_ERROR_BIT | 18;
    if (index == failedReachAp && procedure == ReachSocket) return EFI_ERROR_BIT | 18;
    if (index == failedLockAp && procedure == LockSocket) return EFI_ERROR_BIT | 18;
    running = index;
    if (setjmp(apTimeout)) {
        running = bsp;
        return EFI_ERROR_BIT | 18;
    }
    procedure(context);
    running = bsp;
    return EFI_SUCCESS;
}

static EFI_MP_SERVICES mp = {
    .GetNumberOfProcessors = Count, .GetProcessorInfo = Info, .StartupThisAP = Start, .WhoAmI = WhoAmI
};

static EFI_STATUS EFIAPI Locate(const EFI_GUID *guid, void *registration, void **interface)
{
    if (guid->Data1 == mPcdGuid.Data1) {
        assert(registration == NULL);
        *interface = nativeS3 ? &pcd : NULL;
        return nativeS3 ? EFI_SUCCESS : EFI_UNSUPPORTED;
    }
    assert(guid->Data1 == 0x3FDDA605 && registration == NULL);
    *interface = &mp;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI Subscribe(uint32_t type, size_t tpl, EFI_EVENT_NOTIFY callback,
                                   const void *context, const EFI_GUID *guid, EFI_EVENT *event)
{
    if (guid->Data1 == mEndOfDxeGuid.Data1) {
        assert(notifyEndOfDxe == NULL && tpl == TPL_CALLBACK && type == EVT_NOTIFY_SIGNAL && context == eventContext);
        if (rejectEndOfDxe) return EFI_UNSUPPORTED;
        notifyEndOfDxe = callback;
        *event = &notifyEndOfDxe;
        return EFI_SUCCESS;
    }
    assert(notify == NULL && type == 0x200 && tpl == 8 && guid->Data1 == 0x7CE88FB3);
    eventContext = context;
    notify = callback;
    *event = &notify;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI Close(EFI_EVENT event)
{
    if (event == &notifyEndOfDxe) {
        assert(notifyEndOfDxe != NULL);
        notifyEndOfDxe = NULL;
        return EFI_SUCCESS;
    }
    assert(event == &notify && notify != NULL);
    notify = NULL;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI MoveCursor(EFI_TEXT_OUTPUT *console, size_t x, size_t y)
{
    assert(row == 0 && ((x == 0 && y == 0) || (x == 76 && y == 0) || (x == 7 && y == 4)));
    console->Mode->CursorColumn = (int32_t)x;
    console->Mode->CursorRow = (int32_t)y;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI QueryTextMode(EFI_TEXT_OUTPUT *console, size_t mode, size_t *columns, size_t *rows)
{
    assert(console->Mode == &textMode && mode == 0);
    *columns = 80;
    *rows = 25;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SetTextAttribute(EFI_TEXT_OUTPUT *console, size_t attribute)
{
    console->Mode->Attribute = (int32_t)attribute;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI Print(EFI_TEXT_OUTPUT *console, const CHAR16 *line)
{
    if (line[1] == 0) {
        int index = console->Mode->CursorColumn - 76;
        assert(index >= 0 && index < 3 && console->Mode->CursorRow == 0);
        assert(line[0] == "[S]"[index]);
        assert((console->Mode->Attribute == 0x0F) == (index == 1));
        if (index == 2) ++textBadges;
        ++console->Mode->CursorColumn;
        return EFI_SUCCESS;
    }
    assert(row < sizeof(output) / sizeof(output[0]));
    size_t length = 0;
    while (*line != '\r') {
        assert(*line != 0 && length + 1 < sizeof(output[0]));
        output[row][length++] = (char)*line++;
    }
    assert(line[1] == '\n' && line[2] == 0);
    output[row++][length] = 0;
    return EFI_SUCCESS;
}

static size_t ExpectedBootRows(size_t actual)
{
    size_t rows = 7u + (mUvConfig.Count != 0 || strstr(output[5], "Bug FIVR write failed") != NULL);
    if (mUvConfig.Reserved[0] != 0 || strstr(output[5], "Bug FIVR write failed") != NULL) ++rows;
    // The Ring line is the optional last line.
    if (actual > rows && strncmp(output[actual - 1], "Ring: ", 6) == 0) ++rows;
    return rows;
}

static EFI_STATUS EFIAPI Stall(size_t microseconds)
{
    if (useVariables) {
        assert(stall == 0 && row >= 7);
        stall = microseconds;
        return EFI_SUCCESS;
    }
    assert(row == ExpectedBootRows(row) && stall == 0 && microseconds == 10000000);
    stall = microseconds;
    return EFI_SUCCESS;
}

static uint8_t svidResetMarker;
static uint8_t intelSetupSaved[0x2000];
static const EFI_GUID intelSetupGuid = {0x04030201, 0x0605, 0x0807, {9,10,11,12,13,14,15,16}};
static int intelSetupPresent;
static size_t intelSetupWrites;

static int SameGuid(const EFI_GUID *left, const EFI_GUID *right)
{
    return left->Data1 == right->Data1 && left->Data2 == right->Data2 && left->Data3 == right->Data3 &&
        memcmp(left->Data4, right->Data4, sizeof(left->Data4)) == 0;
}

static EFI_STATUS EFIAPI GetTestVariable(const CHAR16 *name, const EFI_GUID *guid, uint32_t *attributes,
    size_t *size, void *data)
{
    if (name == mSvidResetName) {
        assert(guid == &mSvidResetGuid && *size == 1);
        if (!svidResetMarker) return EFI_NOT_FOUND;
        *attributes = EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS;
        *(uint8_t *)data = svidResetMarker;
        return EFI_SUCCESS;
    }
    if (name == mIntelSetupName) {
        assert(SameGuid(guid, &intelSetupGuid));
        if (!intelSetupPresent) return EFI_NOT_FOUND;
        if (data == NULL || *size < sizeof(intelSetupSaved)) {
            *size = sizeof(intelSetupSaved);
            return EFI_BUFFER_TOO_SMALL;
        }
        *attributes = SETUP_ATTRIBUTES;
        memcpy(data, intelSetupSaved, sizeof(intelSetupSaved));
        *size = sizeof(intelSetupSaved);
        return EFI_SUCCESS;
    }
    assert(name == mSetupName && guid == &mSetupGuid);
    ++variableReads;
    if (!variablePresent) return EFI_NOT_FOUND;
    size_t stored = variableStoredSize != 0 ? variableStoredSize : sizeof(savedSettings);
    assert(*size >= stored);
    *attributes = SETUP_ATTRIBUTES;
    memcpy(data, &savedSettings, stored);
    *size = stored;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SetTestVariable(const CHAR16 *name, const EFI_GUID *guid, uint32_t attributes,
    size_t size, const void *data)
{
    if (name == mSvidResetName) {
        assert(guid == &mSvidResetGuid);
        svidResetMarker = size == 1 ? *(const uint8_t *)data : 0;
        return EFI_SUCCESS;
    }
    if (name == mS3DiagName) {
        if (rejectDiagWrite) return EFI_DEVICE_ERROR;
        assert(guid == &mS3DiagGuid);
        if (size == 0 && data == NULL && attributes == 0) {
            if (!diagVariablePresent) return EFI_NOT_FOUND;
            diagVariablePresent = 0;
            ++diagCleared;
            return EFI_SUCCESS;
        }
        assert(attributes == S3_DIAG_ATTRIBUTES && size == sizeof(S3_DIAG_POINTER) && data != NULL);
        S3_DIAG_POINTER pointer;
        memcpy(&pointer, data, sizeof(pointer));
        if (pointer.Address == 0 && pointer.Token == 0) {
            diagVariablePresent = 1;
            ++diagCleared;
            return EFI_SUCCESS;
        }
        assert(pointer.Address == (uintptr_t)mS3DiagPage && pointer.Token != 0);
        uint64_t stored = 0;
        for (size_t i = 0; i < sizeof(stored); ++i)
            stored |= (uint64_t)mS3DiagPage[S3_DIAG_TOKEN_OFFSET + i] << (i * 8);
        assert(pointer.Token == stored && memcmp(mS3DiagPage, S3_DIAG_MAGIC, 8) == 0);
        diagVariablePresent = 1;
        ++diagArmed;
        return EFI_SUCCESS;
    }
    if (name == mS3TableName) {
        assert(guid == &mS3TableGuid && size == sizeof(S3_TABLE_DUMP));
        memcpy(&savedTableDump, data, size);
        return EFI_SUCCESS;
    }
    if (name == mIntelSetupName) {
        assert(SameGuid(guid, &intelSetupGuid) && attributes == SETUP_ATTRIBUTES && size == sizeof(intelSetupSaved));
        memcpy(intelSetupSaved, data, size);
        ++intelSetupWrites;
        return EFI_SUCCESS;
    }
    if (name == mDiagName) {
        assert(guid == &mDiagGuid && attributes == DIAG_ATTRIBUTES &&
            size >= 8 && size <= sizeof(BOOT_DIAGNOSTIC));
        memcpy(&savedDiagnostic, data, size);
        savedDiagnosticSize = size;
        ++diagWrites;
        return EFI_SUCCESS;
    }
    assert(name == mSetupName && guid == &mSetupGuid);
    ++variableWrites;
    if (rejectVariableWrite) return EFI_DEVICE_ERROR;
    if (size != 0) {
        assert(size == sizeof(savedSettings) && attributes == SETUP_ATTRIBUTES);
        memcpy(&savedSettings, data, size);
    } else assert(attributes == 0 && data == NULL);
    variablePresent = size != 0;
    variableStoredSize = size;
    return EFI_SUCCESS;
}

static GOP_PIXEL badgePixels[32 * 36];
static GOP_PIXEL qrPixels[512 * 512];
static const GOP_PIXEL backdrop = {12, 34, 56, 0};
static EFI_HANDLE graphicsHandles[] = {&useGop, &blits};
static size_t badgeBlits, qrBlits;

static EFI_STATUS EFIAPI AllocateBadge(uint32_t type, size_t size, void **buffer)
{
    assert(type == BootServicesData);
    if (size == sizeof(badgePixels)) {
        *buffer = badgePixels;
        return EFI_SUCCESS;
    }
    assert(size <= sizeof(qrPixels));
    *buffer = qrPixels;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI FreeBadge(void *buffer)
{
    if (buffer == graphicsHandles) ++freedHandleLists;
    else assert(buffer == badgePixels || buffer == qrPixels);
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI BlitBadge(GOP *gop, GOP_PIXEL *pixels, uint32_t operation, size_t sx, size_t sy,
    size_t dx, size_t dy, size_t width, size_t height, size_t stride)
{
    (void)gop;
    assert(stride == width * sizeof(GOP_PIXEL));
    if (operation == GopVideoToBltBuffer) {
        assert(pixels == badgePixels && badgeBlits == 0 && width == 32 && height == 36 &&
            sx == 756 && sy == 12 && dx == 0 && dy == 0);
        for (size_t i = 0; i < width * height; ++i) pixels[i] = backdrop;
        ++badgeBlits;
    } else if (pixels == badgePixels) {
        assert(badgeBlits == 1 && width == 32 && height == 36 && dx == 756 && dy == 12 && sx == 0 && sy == 0);
        assert(memcmp(&pixels[0], &backdrop, sizeof(backdrop)) == 0 && pixels[18 * width + 15].Red == 255);
        ++badgeBlits;
    } else {
        // The diagnostic QR is square, drawn at the left margin.
        assert(pixels == qrPixels && width == height && width > 21 && dx == dy && sx == 0 && sy == 0);
        ++qrBlits;
    }
    ++blits;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI HandleGop(EFI_HANDLE handle, const EFI_GUID *guid, void **interface)
{
    static GOP_INFO info = {.HorizontalResolution = 800, .VerticalResolution = 600};
    static GOP_MODE mode = {.Info = &info, .InfoSize = sizeof(info)};
    static GOP graphics = {.Blt = BlitBadge, .Mode = &mode};
    assert((handle == &useGop || handle == &blits) && guid == &mGopGuid);
    if (useGop == 2 && handle == &useGop) return EFI_UNSUPPORTED;
    *interface = &graphics;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI LocateGopHandles(uint32_t type, const EFI_GUID *guid, void *key,
    size_t *count, EFI_HANDLE **handles)
{
    assert(useGop == 2 && type == 2 && guid == &mGopGuid && key == NULL);
    *count = sizeof(graphicsHandles) / sizeof(graphicsHandles[0]);
    *handles = graphicsHandles;
    return EFI_SUCCESS;
}

static void BootWithLock(int display, void (*lockSmm)(void *), void *lockContext)
{
    EFI_BOOT_SERVICES services = {.CloseEvent = Close, .Stall = Stall, .LocateProtocol = Locate, .CreateEventEx = Subscribe};
    services.GetMemoryMap = GetMemoryMap;
    services.AllocatePool = AllocatePool;
    services.FreePool = FreePool;
    services.AllocatePages = AllocateTestPages;
    services.FreePages = FreeTestPages;
    EFI_TEXT_OUTPUT console = {.OutputString = Print, .SetCursorPosition = MoveCursor,
        .QueryMode = QueryTextMode, .SetAttribute = SetTextAttribute, .Mode = &textMode};
    EFI_SYSTEM_TABLE system = {.ConOut = display ? &console : NULL, .BootServices = &services};
    EFI_RUNTIME_SERVICES runtime = {.GetVariable = GetTestVariable, .SetVariable = SetTestVariable};
    if (useVariables) system.RuntimeServices = &runtime;
    if (useGop) {
        system.ConsoleOutHandle = &useGop;
        services.HandleProtocol = HandleGop;
        services.AllocatePool = AllocateBadge;
        services.FreePool = FreeBadge;
        if (useGop == 2) services.LocateHandleBuffer = LocateGopHandles;
    }
    assert(TurboUnlockEntry(NULL, &system) == EFI_SUCCESS && notify != NULL);
    if (!rejectEndOfDxe) {
        assert(notifyEndOfDxe != NULL);
        if (!skipEndOfDxe) notifyEndOfDxe(&notifyEndOfDxe, (void *)eventContext);
    }
    if (skipEndOfDxe) notifyEndOfDxe = NULL;
    assert(notifyEndOfDxe == NULL && row == 0 && stall == 0);
    if (lockSmm != NULL) lockSmm(lockContext);
    notify(&notify, (void *)eventContext);
    assert(notify == NULL && running == bsp);
    if (!useVariables) {
        assert(row == 0 && stall == 0);
    }
    // Reproduce the diagnostic text for tests that assert on it, while the
    // compact display itself no longer prints it.
    if (display && (mLastBootResult.Topology != NULL || mLastBootResult.Error != NULL)) {
        row = 0;
        DIAGNOSTIC_OUTPUT diagnostics = {.Console = &console};
        RenderDiagnostics(&mLastBootResult, &diagnostics);
    }
}

static void Boot(int display)
{
    BootWithLock(display, NULL, NULL);
}

static void Reset(size_t count)
{
    nativeS3 = 0;
    allocatedPages = freedPages = 0;
    failPageAt = SIZE_MAX;
    skipEndOfDxe = rejectEndOfDxe = 0;
    useVariables = variablePresent = rejectVariableWrite = rejectDiagWrite = useGop = 0;
    diagVariablePresent = 0;
    variableStoredSize = 0;
    variableReads = variableWrites = blits = 0;
    badgeBlits = qrBlits = 0;
    textBadges = freedHandleLists = diagArmed = diagCleared = 0;
    diagWrites = 0;
    savedDiagnosticSize = 0;
    memset(&savedDiagnostic, 0, sizeof(savedDiagnostic));
    textMode = (EFI_TEXT_OUTPUT_MODE){.Mode = 0, .Attribute = 7, .CursorColumn = 7, .CursorRow = 4};
    savedSettings = mSetupDefaults;
    mS3Status = S3Waiting;
    memset(cpus, 0, sizeof(cpus));
    svidResetMarker = 0;
    memset(processors, 0, sizeof(processors));
    total = count;
    running = bsp = count - 1;
    failedAp = patchedProcessor = SIZE_MAX;
    failedReachAp = failedLockAp = SIZE_MAX;
    mTestPostCode = 0;
    row = stall = 0;
    for (size_t index = 0; index < count; ++index) {
        processors[index].StatusFlag = PROCESSOR_ENABLED_BIT;
        processors[index].ProcessorId = 8 + 2 * index;
        processors[index].Package = (uint32_t)(count - index - 1);
        processors[index].Core = 11;
        // TEST_CPU models sockets; large MP counts reuse them across many threads.
        if (index >= sizeof(cpus) / sizeof(cpus[0])) continue;
        cpus[index].Signature = TARGET_SIGNATURE;
        cpus[index].Ratio = (uint8_t)(34 + index);
        cpus[index].PlatformInfo = UINT64_C(0x10001600);
        cpus[index].Limits[0] = UINT64_C(0x1212121212121212);
        cpus[index].Limits[1] = UINT64_C(0x1313131313131313);
        cpus[index].Limits[2] = UINT64_C(0x40000000FFFF1414);
        cpus[index].Uncore = UINT64_C(0x101C);
    }
}

static void ExpectActivation(const char *value)
{
    if (strcmp(output[5], value) != 0) fprintf(stderr, "expected: %s\nactual:   %s\n", value, output[5]);
    assert(strcmp(output[5], value) == 0);
    assert(strncmp(output[6], "S3: ", 4) == 0);
}

static void TestFailureSummary(void)
{
    Reset(2);
    EFI_TEXT_OUTPUT console = {.OutputString = Print, .SetCursorPosition = MoveCursor, .Mode = &textMode};
    TOPOLOGY topology = {.Count = 2, .Order = {1, 0}};
    BOOT_RESULT result = {&topology, NULL, "socket setup", 0};
    topology.Sockets[0].Stage = Ready;
    topology.Sockets[1].Stage = FivrWriteFailed;
    topology.Sockets[1].FivrStage = FivrWriteFailed;
    static const struct {
        UV_COMMAND_STATUS Outcome;
        const char *Expected;
        const char *Fivr;
    } cases[] = {
        {UvBusyBefore, "Activate TurboBoost: CPU0 Bug FIVR write failed / CPU1 skipped", "Bug FIVR: CPU0 mailbox busy"},
        {UvBusyAfter, "Activate TurboBoost: CPU0 Bug FIVR write failed / CPU1 skipped", "Bug FIVR: CPU0 timeout"},
        {UvRejected, "Activate TurboBoost: CPU0 Bug FIVR write failed / CPU1 skipped", "Bug FIVR: CPU0 0x13 -> 0x02"}
    };
    mSetupBoot = mSetupDefaults;
    mSetupBoot.Values.Undervolt = UvAll;
    for (size_t i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        topology.Sockets[1].FivrFailure = cases[i].Outcome;
        topology.Sockets[1].FivrFailureCommand = 0x13;
        topology.Sockets[1].FivrCompletion = 0x02;
        row = 0;
        DIAGNOSTIC_OUTPUT diagnostics = {.Console = &console};
        RenderDiagnostics(&result, &diagnostics);
        ExpectActivation(cases[i].Expected);
        assert(row == 10 && strcmp(output[7], "Undervolt: CPU0 profile skipped, state unverified") == 0);
        assert(strcmp(output[8], cases[i].Fivr) == 0);
    }
    mSetupBoot = mSetupDefaults;
}

static void TestFivrFailureSurvivesUvApply(void)
{
    Reset(2);
    mUvConfig.Count = 0;
    mUvConfig.Reserved[0] = mUvConfig.Reserved[1] = 0;
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 1;
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    savedSettings.Values.Undervolt = UvAll;
    savedSettings.Values.All[0] = 60;
    savedSettings.Values.All[1] = 60;
    useVariables = variablePresent = 1;
    cpus[0].RejectSvid = cpus[1].RejectSvid = 1;
    cpus[0].RejectSvidCode = 0x02; /* later successful offset writes must preserve this failure */
    cpus[1].RejectSvidCode = 0x07; /* previously reported only as step 0x08 */
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 x34 / CPU1 x35");
    const char *fivr = NULL;
    for (size_t i = 0; i < row; ++i)
        if (strncmp(output[i], "Bug FIVR: ", 10) == 0) fivr = output[i];
    assert(fivr != NULL && strcmp(fivr, "Bug FIVR: CPU0 0x13 -> 0x02 / CPU1 0x13 -> 0x07") == 0);
    assert(cpus[0].UvWrites[0] != 0 && cpus[1].UvWrites[0] != 0);
    mUvConfig.Count = 0;
    mUvConfig.Reserved[0] = mUvConfig.Reserved[1] = 0;
}

static void ChangeSettingsDuringBoot(void *context)
{
    (void)context;
    savedSettings.Values.Enabled = 1;
}

static SETUP_SETTINGS browserValues;

static EFI_STATUS EFIAPI TestConfigToBlock(HII_ROUTING *routing, const CHAR16 *config, uint8_t *block,
    size_t *size, const CHAR16 **progress)
{
    assert(routing == mRouting && *size == sizeof(browserValues));
    memcpy(block, &browserValues, *size);
    while (*config != 0) ++config;
    *progress = config;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI TestBlockToConfig(HII_ROUTING *routing, const CHAR16 *config, const uint8_t *block,
    size_t size, CHAR16 **results, const CHAR16 **progress)
{
    static CHAR16 result[1];
    assert(routing == mRouting && size == sizeof(browserValues));
    memcpy(&browserValues, block, size);
    while (*config != 0) ++config;
    *progress = config;
    *results = result;
    return EFI_SUCCESS;
}

static char setupVccinText[32];

static EFI_STATUS EFIAPI TestSetSetupString(HII_STRING *strings, void *form, uint16_t token, const char *language,
    const CHAR16 *text, const void *font)
{
    (void)font;
    assert(strings == mHiiString && form == mSetupForm && strcmp(language, "en-US") == 0);
    if (token == SetupVccinToken) {
        size_t i = 0;
        while (text[i] != 0 && i + 1 < sizeof(setupVccinText)) {
            setupVccinText[i] = (char)text[i];
            ++i;
        }
        assert(text[i] == 0);
        setupVccinText[i] = 0;
    }
    return EFI_SUCCESS;
}

static void TestSetupVccinDisplay(void)
{
    Reset(1);
    EFI_RUNTIME_SERVICES runtime = {.GetVariable = GetTestVariable, .SetVariable = SetTestVariable};
    EFI_SYSTEM_TABLE system = {.RuntimeServices = &runtime};
    HII_ROUTING routing = {.BlockToConfig = TestBlockToConfig};
    HII_STRING strings = {.SetString = TestSetSetupString};
    mSetupSystem = &system;
    mRouting = &routing;
    mHiiString = &strings;
    mSetupForm = &system;
    useVariables = 1;
    mUvConfig.Reserved[0] = 1;
    mUvConfig.Reserved[1] = 0x74D;
    const CHAR16 *progress;
    CHAR16 *results;

    assert(SetupExtract(&mSetupAccess, NULL, &progress, &results) == EFI_SUCCESS);
    assert(SetupWord(browserValues.Vccin) == 0x74D);
    assert(strcmp(setupVccinText, "1.825 V") == 0);
    assert(!variablePresent && variableWrites == 0);

    variablePresent = 1;
    savedSettings.BugFivr = 1;
    assert(SetupExtract(&mSetupAccess, NULL, &progress, &results) == EFI_SUCCESS);
    assert(SetupWord(browserValues.Vccin) == 0x74D);
    assert(strcmp(setupVccinText, "1.825 V") == 0);
    assert(SetupWord(savedSettings.Vccin) == 0 && variableWrites == 0);

    savedSettings.Vccin[0] = 0x80;
    savedSettings.Vccin[1] = 0x07;
    assert(SetupExtract(&mSetupAccess, NULL, &progress, &results) == EFI_SUCCESS);
    assert(SetupWord(browserValues.Vccin) == 0x780);
    assert(strcmp(setupVccinText, "1.875 V") == 0);

    savedSettings = mSetupDefaults;
    mUvConfig.Reserved[0] = mUvConfig.Reserved[1] = 0;
    assert(SetupExtract(&mSetupAccess, NULL, &progress, &results) == EFI_SUCCESS);
    assert(SetupWord(browserValues.Vccin) == 0 && strcmp(setupVccinText, "Not configured") == 0);
    mSetupForm = NULL;
    mHiiString = NULL;
    mRouting = NULL;
    mSetupSystem = NULL;
}

static void TestBadgeColors(void)
{
    enum { width = 86, height = 96 };
    GOP_PIXEL pixels[width * height] = {0}, neutral[width * height] = {0};
    RenderBadge(neutral, width, height, BadgeDisabled);
    for (int status = BadgeGood; status <= BadgeFailed; ++status) {
        memset(pixels, 0, sizeof(pixels));
        RenderBadge(pixels, width, height, (BADGE_STATUS)status);
        GOP_PIXEL rim = pixels[height / 2 * width + 1];
        if (status == BadgeGood) assert(rim.Green > rim.Blue && rim.Blue > rim.Red);
        if (status == BadgeWarning) assert(rim.Red > rim.Green && rim.Green > rim.Blue);
        if (status == BadgeFailed) assert(rim.Red > rim.Blue && rim.Blue > rim.Green);
        for (int i = 0; i < width * height; ++i) {
            GOP_PIXEL p = neutral[i];
            assert(p.Blue == p.Green && p.Green == p.Red);
            // Every non-frame pixel must remain monochrome and identical.
            if (pixels[i].Blue == pixels[i].Green && pixels[i].Green == pixels[i].Red)
                assert(pixels[i].Red == p.Red);
        }
        for (int y = 24; y < 73; ++y)
            assert(memcmp(&pixels[y * width + 10], &neutral[y * width + 10],
                (width - 20) * sizeof(GOP_PIXEL)) == 0);
    }
}

static void TestSetup(void)
{
    SETUP_VALUES appearance = mSetupDefaults.Values;
    SetupImageAppearance(&appearance, DisplayCompact, 5);
    assert(appearance.Display == DisplayCompact && appearance.Pause == 5);
    SetupImageAppearance(&appearance, DisplayFull, 7);
    SetupImageAppearance(&appearance, 2, 0);
    assert(appearance.Display == DisplayCompact && appearance.Pause == 5);
    SetupImageAppearance(&appearance, DisplayFull, 0);
    assert(appearance.Display == DisplayFull && appearance.Pause == 0);
    Reset(1);
    useVariables = 1;
    Boot(1);
    assert(mSetupSource == SetupImage && stall == 0 && variableReads == 1 && variableWrites == 0);

    Reset(2);
    useVariables = variablePresent = 1;
    savedSettings.Values.Enabled = 0;
    savedSettings.Values.Pause = 2;
    BootWithLock(1, ChangeSettingsDuringBoot, NULL);
    ExpectActivation("Activate TurboBoost: disabled");
    assert(mSetupSource == SetupNvram && stall == 0 && variableReads == 1 && variableWrites == 0);
    assert(cpus[0].Writes == 0 && cpus[1].Writes == 0);

    Reset(1);
    useVariables = variablePresent = useGop = 1;
    savedSettings.Values.Enabled = 0;
    savedSettings.Values.Display = DisplayCompact;
    Boot(1);
    GOP_PIXEL rim = badgePixels[18 * 32];
    assert(row > 0 && stall == 0 && blits == 3 && qrBlits == 1 && rim.Red != 0 && rim.Red == rim.Green && rim.Red == rim.Blue);

    Reset(1);
    useVariables = variablePresent = 1;
    useGop = 2;
    savedSettings.Values.Display = DisplayCompact;
    Boot(0);
    assert(row == 0 && stall == 0 && blits == 3 && qrBlits == 1 && textBadges == 0 && freedHandleLists == 2);

    Reset(1);
    useVariables = variablePresent = 1;
    savedSettings.Values.Display = DisplayCompact;
    Boot(1);
    assert(row > 0 && stall == 0 && blits == 0 && textBadges == 1 && cpus[0].Writes != 0);
    assert(textMode.Attribute == 7 && textMode.CursorColumn == 7 && textMode.CursorRow == 4);

    Reset(1);
    useVariables = variablePresent = 1;
    variableStoredSize = 52; // a record from an older driver build
    savedSettings.TStates = savedSettings.PowerTechnology = 0;
    savedSettings.PerfPLimit = savedSettings.FivrEfficiency = 0;
    Boot(0);
    assert(mSetupSource == SetupNvram && cpus[0].Writes != 0);
    variableStoredSize = 0;

    Reset(1);
    useVariables = variablePresent = 1;
    savedSettings.Version = 9;
    Boot(1);
    assert(mSetupSource == SetupInvalid && row == 8 && cpus[0].Writes == 0 && variableWrites == 0);

    Reset(2);
    useVariables = variablePresent = 1;
    savedSettings.Count = 2;
    savedSettings.Values.Undervolt = UvPerSocket;
    savedSettings.Values.Pause = 0;
    savedSettings.PackageIds[0] = 1;
    savedSettings.PackageIds[1] = 0;
    savedSettings.Values.Socket[0][0] = 60;
    savedSettings.Values.Socket[1][1] = 35;
    Boot(1);
    assert(row == 9 && stall == 0 && strcmp(output[7], "Undervolt: CPU0 0/-35 | CPU1 -60/0") == 0);
    assert(cpus[0].Uv[0] == 0 && cpus[0].Uv[1] != 0 && cpus[1].Uv[0] != 0 && cpus[1].Uv[1] == 0);
    assert(cpus[0].Fivr3Writes == 0 && cpus[1].Fivr3Writes == 0);

    Reset(2);
    useVariables = variablePresent = 1;
    savedSettings.Count = 1;
    savedSettings.Values.Undervolt = UvPerSocket;
    savedSettings.Values.Socket[0][0] = 60;
    Boot(1);
    assert(mSetupSocketMismatch && strcmp(output[7], "Undervolt: skipped (socket profile mismatch)") == 0);
    assert(cpus[0].Uv[0] == 0 && cpus[1].Uv[0] == 0);

    Reset(1);
    EFI_RUNTIME_SERVICES runtime = {.GetVariable = GetTestVariable, .SetVariable = SetTestVariable};
    EFI_SYSTEM_TABLE system = {.RuntimeServices = &runtime};
    HII_ROUTING routing = {.ConfigToBlock = TestConfigToBlock};
    mRouting = &routing;
    mSetupSystem = &system;
    mSetupBootRead = 0;
    CHAR16 config[192];
    *Append(SetupConfigHeader(config), "&OFFSET=0&WIDTH=1&VALUE=00") = 0;
    const CHAR16 *progress;
    browserValues = mSetupDefaults;
    browserValues.Values.Pause = 3;
    assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_INVALID_PARAMETER && variableWrites == 0);
    browserValues.Values.Pause = 5;
    assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_SUCCESS && variableWrites == 1);
    assert(variablePresent && savedSettings.Values.Pause == 5 && mSetupBoot.Values.Pause == 10);
    browserValues.Values.Pause = 0;
    rejectVariableWrite = 1;
    assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_DEVICE_ERROR && savedSettings.Values.Pause == 5);
    rejectVariableWrite = 0;
    // A value above the SA limit is rejected, and the saved profile stays.
    browserValues.Values.Reserved = 61; // above the SA limit
    assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_INVALID_PARAMETER);
    assert(variableWrites == 2 && variablePresent && savedSettings.Values.Pause == 5);
    browserValues.Values.Reserved = 0;
    browserValues.Values.Display = DisplayCompact;
    browserValues.Values.Undervolt = UvPerSocket;
    mSetupCount = 0;
    assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_INVALID_PARAMETER);
    mSetupCount = 2;
    mSetupIds[0] = 3;
    mSetupIds[1] = 1;
    browserValues.Values.Socket[1][1] = 35;
    assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_SUCCESS);
    assert(savedSettings.Count == 2 && savedSettings.PackageIds[1] == 1);
    mSetupIds[0] = 1;
    mSetupIds[1] = 3;
    SETUP_SETTINGS readBackSettings;
    SetupReadMenu(&readBackSettings);
    SETUP_VALUES readBack = readBackSettings.Values;
    assert(readBack.Display == DisplayCompact && readBack.Socket[0][1] == 35 && !readBack.Socket[1][1]);

    browserValues = mSetupDefaults;
    browserValues.BugFivr = 1;
    size_t writes = variableWrites;
    assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_INVALID_PARAMETER);
    assert(variableWrites == writes);
    mUvConfig.Reserved[0] = 1;
    mUvConfig.Reserved[1] = 0x74D;
    browserValues.Vccin[0] = 1;
    assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_INVALID_PARAMETER);
    assert(variableWrites == writes);
    browserValues.Vccin[0] = 0;
    assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_SUCCESS);
    assert(variableWrites == writes + 1 && savedSettings.BugFivr == 1 && SetupWord(savedSettings.Vccin) == 0x74D);
    mUvConfig.Reserved[0] = mUvConfig.Reserved[1] = 0;

    mSetupCount = 0;
    mRouting = NULL;
    mSetupSystem = NULL;
}

static void TestFirstBootUsesSavedPerSocketOffsets(void)
{
    static const struct {
        uint8_t CacheReduction;
        int ExpectedCache;
        const char *ExpectedDiagnostic;
    } cases[] = {
        {90, -90, "Undervolt: -90/-90"},
        {0, -100, "Undervolt: -90/-100"}
    };

    for (size_t i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        Reset(1);
        EFI_RUNTIME_SERVICES runtime = {.GetVariable = GetTestVariable, .SetVariable = SetTestVariable};
        EFI_SYSTEM_TABLE system = {.RuntimeServices = &runtime};
        HII_ROUTING routing = {.ConfigToBlock = TestConfigToBlock};
        mSetupSystem = &system;
        mRouting = &routing;
        mSetupBootRead = 0;
        mSetupCount = 1;
        mSetupIds[0] = 0;
        browserValues = mSetupDefaults;
        browserValues.Values.Undervolt = UvPerSocket;
        browserValues.Values.Socket[0][0] = 90;
        browserValues.Values.Socket[0][1] = cases[i].CacheReduction;
        CHAR16 config[192];
        *Append(SetupConfigHeader(config), "&OFFSET=0&WIDTH=1&VALUE=00") = 0;
        const CHAR16 *progress;
        assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_SUCCESS);
        assert(variablePresent && variableWrites == 1);
        assert(savedSettings.Count == 1 && savedSettings.PackageIds[0] == 0);
        SETUP_SETTINGS nvram = savedSettings;
        mRouting = NULL;
        mSetupSystem = NULL;
        mSetupCount = 0;

        Reset(1);
        savedSettings = nvram;
        useVariables = variablePresent = 1;
        mUvConfig.Count = 1;
        mUvConfig.Entries[0] = (UV_ENTRY){0, {-100, -100}, 0};
        Boot(1);
        assert(mSetupSource == SetupNvram && !mSetupSocketMismatch && variableReads == 1);
        assert(cpus[0].Uv[0] == UvEncode(-90) && cpus[0].Uv[1] == UvEncode(cases[i].ExpectedCache));
        assert(strcmp(output[7], cases[i].ExpectedDiagnostic) == 0);
        mUvConfig.Count = 0;
    }
}

static void TestFirstBootOverridesCommonImageOffsetsOnTwoSockets(void)
{
    Reset(2);
    EFI_RUNTIME_SERVICES runtime = {.GetVariable = GetTestVariable, .SetVariable = SetTestVariable};
    EFI_SYSTEM_TABLE system = {.RuntimeServices = &runtime};
    HII_ROUTING routing = {.ConfigToBlock = TestConfigToBlock};
    mSetupSystem = &system;
    mRouting = &routing;
    mSetupBootRead = 0;
    mSetupCount = 2;
    mSetupIds[0] = 0;
    mSetupIds[1] = 1;
    browserValues = mSetupDefaults;
    browserValues.Values.Undervolt = UvPerSocket;
    browserValues.Values.Socket[0][0] = 25;
    browserValues.Values.Socket[1][1] = 35;
    browserValues.Values.Reserved = 15;
    CHAR16 config[192];
    *Append(SetupConfigHeader(config), "&OFFSET=0&WIDTH=1&VALUE=00") = 0;
    const CHAR16 *progress;
    assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_SUCCESS);
    assert(variablePresent && variableWrites == 1);
    SETUP_SETTINGS nvram = savedSettings;
    mRouting = NULL;
    mSetupSystem = NULL;
    mSetupCount = 0;

    Reset(2);
    savedSettings = nvram;
    useVariables = variablePresent = 1;
    mUvConfig.Count = 1;
    mUvConfig.Entries[0] = (UV_ENTRY){UV_ALL_PACKAGES, {-40, -60}, (uint32_t)-20};
    Boot(1);
    assert(mSetupSource == SetupNvram && !mSetupSocketMismatch && variableReads == 1);
    // The MP service enumerates package 1 first, while the mock MSRs are indexed by package ID.
    assert(cpus[0].Uv[0] == UvEncode(-25) && cpus[0].Uv[1] == UvEncode(-60));
    assert(cpus[1].Uv[0] == UvEncode(-40) && cpus[1].Uv[1] == UvEncode(-35));
    assert(cpus[0].Mailbox3 == UvEncode(-15) && cpus[1].Mailbox3 == UvEncode(-15));
    mUvConfig.Count = 0;
}

static size_t browserPatchOffset;
static uint8_t browserPatchValue;

static EFI_STATUS EFIAPI TestPatchConfigToBlock(HII_ROUTING *routing, const CHAR16 *config, uint8_t *block,
    size_t *size, const CHAR16 **progress)
{
    assert(routing == mRouting && browserPatchOffset < *size);
    block[browserPatchOffset] = browserPatchValue;
    while (*config != 0) ++config;
    *progress = config;
    return EFI_SUCCESS;
}

static void TestPartialSetupSaveNormalizesNvramRecord(void)
{
    static const uint8_t modes[] = {UvImage, UvOff, UvAll};
    for (size_t i = 0; i <= sizeof(modes) / sizeof(modes[0]); ++i) {
        Reset(1);
        variablePresent = 1;
        savedSettings.Count = 1;
        savedSettings.PackageIds[0] = 2;
        savedSettings.Values.Undervolt = UvPerSocket;
        savedSettings.Values.Socket[0][0] = 50;
        savedSettings.Values.Socket[0][1] = 60;

        if (i == 0) {
            savedSettings.Version = 1;
            variableStoredSize = SETUP_V1_SIZE;
            browserPatchOffset = offsetof(SETUP_SETTINGS, Values.Socket[0][0]);
            browserPatchValue = 90;
        } else {
            browserPatchOffset = offsetof(SETUP_SETTINGS, Values.Undervolt);
            browserPatchValue = modes[i - 1];
        }

        EFI_RUNTIME_SERVICES runtime = {.GetVariable = GetTestVariable, .SetVariable = SetTestVariable};
        EFI_SYSTEM_TABLE system = {.RuntimeServices = &runtime};
        HII_ROUTING routing = {.ConfigToBlock = TestPatchConfigToBlock};
        mSetupSystem = &system;
        mRouting = &routing;
        mSetupBootRead = 0;
        mSetupCount = 1;
        mSetupIds[0] = 2;
        CHAR16 config[192];
        CHAR16 *end = SetupHex(Append(SetupConfigHeader(config), "&OFFSET="), browserPatchOffset, 2);
        *SetupHex(Append(end, "&WIDTH=01&VALUE="), browserPatchValue, 2) = 0;
        const CHAR16 *progress;
        assert(SetupRoute(&mSetupAccess, config, &progress) == EFI_SUCCESS && variableWrites == 1);
        assert(mSetupBoot.Values.Socket[0][0] == 50);

        SETUP_SETTINGS record;
        assert(SetupRead(&runtime, &record) == SetupNvram && record.Version == mSetupDefaults.Version);
        if (i == 0) {
            assert(record.Count == 1 && record.PackageIds[0] == 2);
            assert(record.Values.Socket[0][0] == 90 && record.Values.Socket[0][1] == 60);
        } else {
            assert(record.Count == 0 && record.Values.Undervolt == modes[i - 1]);
            for (size_t slot = 0; slot < SETUP_SOCKET_LIMIT; ++slot) assert(record.PackageIds[slot] == 0);
        }
        mRouting = NULL;
        mSetupSystem = NULL;
        mSetupCount = 0;
    }
}

static void TestUndervoltQuestionsFlagResetRequired(void)
{
    const size_t firstOpcode = 24;
    const size_t end = 20 + ((size_t)mSetupPackages[20] | (size_t)mSetupPackages[21] << 8 |
        (size_t)mSetupPackages[22] << 16);
    const size_t modeOffset = offsetof(SETUP_SETTINGS, Values.Undervolt);
    const size_t reductionsOffset = offsetof(SETUP_SETTINGS, Values.Reserved);
    const size_t reductionsEnd = offsetof(SETUP_SETTINGS, Reserved);
    size_t resetQuestions = 0;
    assert(end <= sizeof(mSetupPackages));
    for (size_t pos = firstOpcode; pos < end;) {
        const uint8_t *op = &mSetupPackages[pos];
        assert(end - pos >= 2);
        const size_t length = op[1] & 0x7F;
        assert(length >= 2 && length <= end - pos);
        if (op[0] == 0x05 || op[0] == 0x07) {
            assert(length >= 13);
            const size_t offset = (size_t)op[10] | (size_t)op[11] << 8;
            const int expected = offset == modeOffset || (offset >= reductionsOffset && offset < reductionsEnd);
            const int hasReset = (op[12] & 0x10) != 0;
            assert(hasReset == expected);
            resetQuestions += hasReset;
        }
        pos += length;
    }
    assert(resetQuestions == 1 + reductionsEnd - reductionsOffset);
}

static void BuildNativeS3Tables(void)
{
    memset(nvs, 0, sizeof(*nvs));
    nativeS3 = 1;
    nvsAddress = (uintptr_t)nvs;
    /* The native PM policy already matches the platform, so it adds no rows:
       this fixture checks the ratio and voltage rows only. */
    for (size_t i = 0; i < sizeof(cpus) / sizeof(cpus[0]); ++i) {
        cpus[i].PowerCtl = ENERGY_EFFICIENT_TURBO;
        cpus[i].A01 = 2 /* I/O sensitive hint, EPB 0 */;
        cpus[i].Epb = 0;
    }
    nvs->Data.CpuCount = (uint32_t)total;
    nvs->Data.PreSmm = nvs->Pre;
    nvs->Data.PostSmm = nvs->Post;
    for (size_t i = 0; i < total; ++i) {
        EFI_PROCESSOR_INFORMATION *processor = &processors[total - 1 - i];
        TEST_CPU *cpu = &cpus[processor->Package];
        cpu->Limits[2] |= USE_RATIO_OVERRIDE;
        nvs->Post[i] = (S3_REGISTER_TABLE){6, 1, sizeof(nvs->Entries[i]), (uint32_t)processor->ProcessorId, nvs->Entries[i]};
        nvs->Entries[i][0] = (S3_MSR_ENTRY){.Index = MSR_FLEX_RATIO, .Width = 64, .Value = 3};
        for (size_t j = 0; j < 3; ++j) {
            nvs->Entries[i][j + 1] = (S3_MSR_ENTRY){.Index = MSR_TURBO_RATIO_LIMIT + (uint32_t)j, .Width = 64,
                .Value = j == 2 ? cpu->Limits[j] & ~USE_RATIO_OVERRIDE : cpu->Limits[j]};
        }
        nvs->Entries[i][4] = (S3_MSR_ENTRY){.Index = 0xE2, .Width = 64, .Value = 2};
        nvs->Entries[i][5] = (S3_MSR_ENTRY){.Index = MSR_TURBO_RATIO_LIMIT + 2, .Width = 64, .Value = cpu->Limits[2]};
    }
}

static void SetupNativeS3(void)
{
    Reset(2);
    total = 4;
    for (size_t i = 2; i < total; ++i) {
        processors[i] = processors[i - 2];
        processors[i].ProcessorId += 16;
        processors[i].Thread = 1;
    }
    BuildNativeS3Tables();
    /* The triplet may have been skipped on a sibling by the native ratio check. */
    DeleteS3Records(&nvs->Post[0], 1, 3);
}

static void SetupF8dS3(void)
{
    Reset(F8dSockets);
    total = F8dProcessorCount;
    for (size_t i = 0; i < total; ++i) {
        uint32_t package = (uint32_t)(i % F8dSockets);
        uint32_t local = (uint32_t)(i / F8dSockets);
        processors[i] = (EFI_PROCESSOR_INFORMATION){.ProcessorId = (package << 6) + local,
            .StatusFlag = PROCESSOR_ENABLED_BIT, .Package = package, .Core = local / F8dThreadsPerCore,
            .Thread = local % F8dThreadsPerCore};
    }
    BuildNativeS3Tables();
}

static void TestSharedS3Selectors(int splitRun)
{
    SetupNativeS3();
    cpus[1].Limits[2] ^= UINT64_C(1) << 60;
    for (size_t i = 0; i < total; ++i) {
        nvs->Post[i].Length = nvs->Post[i].BeforeReset = 1;
        nvs->Entries[i][0] = (S3_MSR_ENTRY){.Index = 0xE2, .Width = 64, .Value = i + 1};
    }
    nvs->Post[3] = (S3_REGISTER_TABLE){.ApicId = nvs->Post[3].ApicId};
    for (size_t i = 0; i < total; ++i) {
        nvs->Entries[0][1 + i] = (S3_MSR_ENTRY){.Index = MSR_TURBO_RATIO_LIMIT + 2,
            .Width = 64, .Value = cpus[i % F8dSockets].Limits[2]};
    }
    nvs->Post[0].Length = 6;
    nvs->Entries[0][5] = (S3_MSR_ENTRY){.Index = MSR_FLEX_RATIO, .Width = 64, .Value = 7};
    if (splitRun) nvs->Entries[0][2].Index = MSR_FLEX_RATIO;

    uint8_t original[sizeof(*nvs)];
    memcpy(original, nvs, sizeof(original));
    Boot(1);
    if (splitRun) {
        assert(mS3Status == S3RowFormat && memcmp(nvs, original, sizeof(original)) == 0);
        return;
    }

    assert(mS3Status == S3Configured);
    for (size_t i = 0; i < F8dSockets; ++i) {
        assert(nvs->Post[i].BeforeReset == 1 && nvs->Post[i].Length == (i == 0 ? 7 : 6));
        assert(nvs->Entries[i][0].Index == 0xE2 && nvs->Entries[i][0].Value == i + 1);
        assert(nvs->Entries[i][1].Index == MSR_TURBO_RATIO_LIMIT + 2);
        assert(nvs->Entries[i][1].Value == (cpus[i].Limits[2] & ~USE_RATIO_OVERRIDE));
        assert(nvs->Entries[i][2].Index == MSR_TURBO_RATIO_LIMIT && nvs->Entries[i][2].Value == cpus[i].Limits[0]);
        assert(nvs->Entries[i][3].Index == MSR_TURBO_RATIO_LIMIT + 2 && nvs->Entries[i][3].Value == cpus[i].Limits[2]);
        assert(nvs->Entries[i][i == 0 ? 6 : 5].Index == MSR_FLEX_RATIO &&
            (nvs->Entries[i][i == 0 ? 6 : 5].Value & OC_LOCK) != 0);
    }
    assert(nvs->Entries[0][4].Index == MSR_FLEX_RATIO && nvs->Entries[0][4].Value == 7);
    assert(nvs->Entries[0][5].Index == MSR_UNCORE_RATIO_LIMIT && nvs->Entries[1][4].Index == MSR_UNCORE_RATIO_LIMIT);
    assert(nvs->Post[2].Length == 1 && nvs->Post[3].Length == 0 && nvs->Post[3].Entries == NULL);
}

typedef struct {
    S3_REGISTER_TABLE Post[F8dProcessorCount];
    S3_MSR_ENTRY Entries[F8dProcessorCount][12];
    int LateNativeSelector;
} TEST_SMM_SNAPSHOT;

static void CaptureS3AtReadyToLock(void *context)
{
    TEST_SMM_SNAPSHOT *snapshot = context;
    for (size_t i = 0; i < total; ++i) {
        S3_REGISTER_TABLE *source = &nvs->Post[i];
        snapshot->Post[i] = *source;
        snapshot->Post[i].Entries = snapshot->Entries[i];
        memcpy(snapshot->Entries[i], source->Entries, source->Length * sizeof(*source->Entries));
    }

    if (!snapshot->LateNativeSelector) return;
    /* PpmInitialize sets bit 63 on each logical CPU and records the result in live NVS. */
    for (size_t i = 0; i < total; ++i) {
        running = total - 1 - i;
        const uint32_t selector = MSR_TURBO_RATIO_LIMIT + 2;
        uint64_t value = ReadMsr(selector) | USE_RATIO_OVERRIDE;
        WriteMsr(selector, value);
        S3_REGISTER_TABLE *source = &nvs->Post[i];
        if (source->Length < source->AllocatedSize / sizeof(*source->Entries)) {
            source->Entries[source->Length++] = (S3_MSR_ENTRY){
                .Index = selector, .Width = 64, .Value = value
            };
        }
    }
    running = bsp;
}

static void TestDualSocketS3Replay(int nativeSelectorPresent, int nativeTripletPresent, int fillWithoutRatioRows)
{
    static const uint64_t expected[F8dSockets][3] = {
        {UINT64_C(0x2222222222222222), UINT64_C(0x2222222222222222), UINT64_C(0xC0000000FFFF2222)},
        {UINT64_C(0x2323232323232323), UINT64_C(0x2323232323232323), UINT64_C(0xC0000000FFFF2323)}
    };
    static const uint32_t sequence[] = {
        MSR_TURBO_RATIO_LIMIT + 2, MSR_TURBO_RATIO_LIMIT, MSR_TURBO_RATIO_LIMIT + 1, MSR_TURBO_RATIO_LIMIT + 2
    };
    uint64_t stock[F8dSockets][3];
    TEST_SMM_SNAPSHOT snapshot = {.LateNativeSelector = !nativeSelectorPresent};
    SetupF8dS3();
    if (!nativeSelectorPresent) {
        /* Exercise an alternate event order with the selector appended after the copy. */
        for (size_t i = 0; i < total; ++i) --nvs->Post[i].Length;
        for (size_t i = 0; i < F8dSockets; ++i) cpus[i].Limits[2] &= ~USE_RATIO_OVERRIDE;
    }
    if (!nativeTripletPresent) {
        /* The native PPM ratio checks can leave only the selector in each table. */
        for (size_t i = 0; i < total; ++i) DeleteS3Records(&nvs->Post[i], 1, 3);
    }
    if (fillWithoutRatioRows) {
        for (size_t i = 0; i < total; ++i) {
            nvs->Post[i].AllocatedSize = nvs->Post[i].Length * sizeof(S3_MSR_ENTRY);
        }
    }
    for (size_t i = 0; i < F8dSockets; ++i) {
        memcpy(stock[i], cpus[i].Limits, sizeof(stock[i]));
        stock[i][2] &= ~USE_RATIO_OVERRIDE;
    }
    BootWithLock(1, CaptureS3AtReadyToLock, &snapshot);
    assert(mS3Status == S3Configured && strcmp(output[5], "Activate TurboBoost: CPU0 x34 / CPU1 x35") == 0 && strcmp(output[6], "S3: configured") == 0);
    if (fillWithoutRatioRows) {
        assert(allocatedPages == F8dSockets && freedPages == 0);
        for (size_t i = 0; i < total; ++i) {
            const S3_REGISTER_TABLE *table = &snapshot.Post[i];
            assert(table->BeforeReset == 1 && (table->Length == 2 || table->Length == 8));
            assert(table->Entries[0].Index == MSR_FLEX_RATIO && table->Entries[0].Value == 3);
            assert(table->Entries[1].Index == 0xE2 && table->Entries[1].Value == 2);
        }
    }

    for (size_t i = 0; i < F8dSockets; ++i) {
        assert(memcmp(cpus[i].Limits, expected[i], sizeof(expected[i])) == 0);
        memcpy(cpus[i].Limits, stock[i], sizeof(stock[i]));
        cpus[i].Writes = 0;
    }
    /* Replay the package-scoped MSRs in the native post-reset phase, where the stock ratios are active. */
    for (size_t i = 0; i < total; ++i) {
        const S3_REGISTER_TABLE *table = &snapshot.Post[i];
        if (!nativeSelectorPresent && table->Length == 2) {
            if (fillWithoutRatioRows) {
                assert(nvs->Post[i].Length == table->Length);
            } else {
                assert(nvs->Post[i].Length == table->Length + 1);
                assert(nvs->Post[i].Entries[table->Length].Index == MSR_TURBO_RATIO_LIMIT + 2);
            }
        }
        running = total - 1 - i;
        assert(table->ApicId == processors[running].ProcessorId);
        TEST_CPU *cpu = &cpus[processors[running].Package];
        for (size_t row = 0; row < table->Length; ++row) {
            const S3_MSR_ENTRY *entry = &table->Entries[row];
            if (entry->Index < MSR_TURBO_RATIO_LIMIT || entry->Index > MSR_TURBO_RATIO_LIMIT + 2) continue;
            assert(cpu->Writes < sizeof(sequence) / sizeof(sequence[0]) && entry->Index == sequence[cpu->Writes]);
            assert(entry->Bit == 0 && entry->Width == 64);
            if (cpu->Writes == 0) assert((entry->Value & USE_RATIO_OVERRIDE) == 0);
            WriteMsr(entry->Index, entry->Value);
        }
    }
    running = bsp;
    for (size_t i = 0; i < F8dSockets; ++i) {
        assert(cpus[i].Writes == sizeof(sequence) / sizeof(sequence[0]));
        assert(memcmp(cpus[i].Limits, expected[i], sizeof(expected[i])) == 0);
    }
}

static void TestBootVoltageAndS3Ratios(void)
{
    SetupF8dS3();
    mUvConfig.Count = 2;
    mUvConfig.Entries[0] = (UV_ENTRY){0, {-40, -30}, 0};
    mUvConfig.Entries[1] = (UV_ENTRY){1, {-35, -25}, 0};
    TEST_SMM_SNAPSHOT snapshot = {0};
    BootWithLock(1, CaptureS3AtReadyToLock, &snapshot);
    assert(mS3Status == S3Configured);

    assert(cpus[0].Uv[0] == UvEncode(-40) && cpus[0].Uv[1] == UvEncode(-30));
    assert(cpus[1].Uv[0] == UvEncode(-35) && cpus[1].Uv[1] == UvEncode(-25));
    size_t mailboxRows = 0;
    for (size_t i = 0; i < total; ++i)
        for (size_t row = 0; row < snapshot.Post[i].Length; ++row) {
            if (snapshot.Post[i].Entries[row].Index != MSR_OC_MAILBOX) continue;
            ++mailboxRows;
            uint64_t value = snapshot.Post[i].Entries[row].Value;
            uint64_t domain = (value >> 40) & 0xF;
            assert((value & MAILBOX_BUSY) && (((value >> 32) & 0xFF) == 0x11) && (domain == 0 || domain == 2 || domain == 3));
        }
    /* Core and Cache mailbox rows are replayed by SMM for every package. */
    assert(mailboxRows == 2 * F8dSockets);
    mUvConfig.Count = 0;
}

static void TestCommonImageOffsets(void)
{
    SetupF8dS3();
    mUvConfig.Count = 1;
    mUvConfig.Entries[0] = (UV_ENTRY){UV_ALL_PACKAGES, {-40, -60}, 0};
    Boot(1);
    for (size_t i = 0; i < F8dSockets; ++i) {
        assert(cpus[i].Uv[0] == UvEncode(-40));
        assert(cpus[i].Uv[1] == UvEncode(-60));
    }
    mUvConfig.Count = 0;
}

static void TestFullS3Table(void)
{
    SetupNativeS3();
    DeleteS3Records(&nvs->Post[2], 1, 3);
    nvs->Post[0].AllocatedSize = nvs->Post[0].Length * sizeof(S3_MSR_ENTRY);
    nvs->Post[2].AllocatedSize = nvs->Post[2].Length * sizeof(S3_MSR_ENTRY);
    S3_MSR_ENTRY original[3];
    memcpy(original, nvs->Post[2].Entries, sizeof(original));
    useVariables = 1; // ArmS3Diag needs runtime services to publish the stage page.
    Boot(1);
    assert(mS3Status == S3Configured && allocatedPages == 1 && freedPages == 0 && diagArmed == 1);
    const S3_REGISTER_TABLE *owner = &nvs->Post[2];
    assert(owner->Length == 7 && owner->BeforeReset == 1 && owner->AllocatedSize == PageSize);
    assert(owner->Entries == (void *)nvs->Pages[0]);
    assert(memcmp(original, nvs->Entries[2], sizeof(original)) == 0);
    assert(memcmp(original, owner->Entries, 2 * sizeof(S3_MSR_ENTRY)) == 0);
    assert(owner->Entries[2].Index == MSR_TURBO_RATIO_LIMIT + 2);
    assert(owner->Entries[3].Index == MSR_TURBO_RATIO_LIMIT);
    assert(owner->Entries[4].Index == MSR_TURBO_RATIO_LIMIT + 2);
    assert(owner->Entries[4].Value == cpus[processors[1].Package].Limits[2]);
    assert(owner->Entries[6].Index == MSR_FLEX_RATIO && (owner->Entries[6].Value & OC_LOCK) != 0);
}

static void TestEmptyS3Tables(int failAllocation, int failSetup)
{
    SetupF8dS3();
    for (size_t i = 0; i < total; ++i) {
        nvs->Post[i] = (S3_REGISTER_TABLE){.ApicId = nvs->Post[i].ApicId};
    }
    memset(nvs->Pages, 0xA5, sizeof(nvs->Pages));
    if (failAllocation) failPageAt = 1;
    if (failSetup) cpus[1].RejectedSelector = UINT64_C(0xC0000000FFFF2323);
    uint8_t original[sizeof(*nvs)];
    memcpy(original, nvs, sizeof(original));
    useVariables = 1; // ArmS3Diag needs runtime services to publish the stage page.
    Boot(1);
    if (failAllocation || failSetup) {
        assert(mS3Status == (failAllocation ? S3Allocation : S3SocketSetup));
        assert(allocatedPages == (failAllocation ? 1 : 2) && freedPages == allocatedPages && diagArmed == 0);
        assert(diagCleared == 0);
        assert(memcmp(original, nvs, sizeof(original)) == 0);
        return;
    }
    assert(mS3Status == S3Configured && allocatedPages == 2 && freedPages == 0 && diagArmed == 1);
    assert(diagCleared == 0);
    unsigned owners[F8dSockets] = {0};
    for (size_t i = 0; i < total; ++i) {
        S3_REGISTER_TABLE *table = &nvs->Post[i];
        if (!table->Length) {
            assert(table->AllocatedSize == 0 && table->Entries == NULL);
            continue;
        }
        size_t package = processors[total - 1 - i].Package;
        assert(++owners[package] == 1 && table->Length == 6 && table->BeforeReset == 0);
        assert(table->AllocatedSize == EfiPageSize && table->Entries == (void *)nvs->Pages[package]);
        assert(table->Entries[0].Index == MSR_TURBO_RATIO_LIMIT + 2);
        assert((table->Entries[0].Value & USE_RATIO_OVERRIDE) == 0);
        for (size_t row = 0; row < 3; ++row) {
            assert(table->Entries[row + 1].Index == MSR_TURBO_RATIO_LIMIT + row);
            assert(table->Entries[row + 1].Value == cpus[package].Limits[row]);
        }
        assert(table->Entries[5].Index == MSR_FLEX_RATIO && (table->Entries[5].Value & OC_LOCK) != 0);
        const uint8_t *bytes = (const void *)table->Entries;
        for (size_t offset = 6 * sizeof(S3_MSR_ENTRY); offset < EfiPageSize; ++offset) assert(bytes[offset] == 0);
    }
    assert(owners[0] == 1 && owners[1] == 1);
}

static void TestPowerLimitEncoding(void)
{
    uint64_t encoded = EncodePowerLimit(UINT64_C(0x1234567890ABCDEF), 200, 250, 56, 8, 3);
    assert((encoded & POWER_PL1_MASK) == 200 * 8);
    assert(((encoded >> 32) & 0x7FFF) == 250 * 8);
    assert(((encoded >> POWER_TAU_SHIFT) & 0x7F) == 56);
    assert((encoded & POWER_PL1_ENABLE) && (encoded & POWER_PL2_ENABLE));
    /* A zero Tau keeps the register's time window. */
    uint64_t kept = EncodePowerLimit(UINT64_C(0x0000000000C86400), 250, 300, 0, 8, 3);
    assert(((kept >> POWER_TAU_SHIFT) & 0x7F) ==
        ((UINT64_C(0x0000000000C86400) >> POWER_TAU_SHIFT) & 0x7F));
    assert((kept & POWER_PL1_MASK) == 250 * 8 && ((kept >> 32) & 0x7FFF) == 300 * 8);
    /* The control mask clears the enable bit it does not own. */
    uint64_t pl1Only = EncodePowerLimit(UINT64_MAX, 200, 250, 0, 8, 1);
    assert((pl1Only & POWER_PL1_ENABLE) && !(pl1Only & POWER_PL2_ENABLE));
    uint64_t pl2Only = EncodePowerLimit(0, 200, 250, 0, 8, 2);
    assert(!(pl2Only & POWER_PL1_ENABLE) && (pl2Only & POWER_PL2_ENABLE));
}

static void TestRaplS3Record(void)
{
    SetupF8dS3();
    mImagePowerLimits.LongWatts = 120;
    mImagePowerLimits.ShortWatts = 190;
    cpus[0].RaplUnits = cpus[1].RaplUnits = 3;
    cpus[0].Rapl = UINT64_C(0x0000000000C86400);
    cpus[1].Rapl = UINT64_C(0x0000000000FA0A00);
    Boot(1);
    assert(mS3Status == S3Configured);
    for (size_t i = 0; i < 2; ++i) {
        assert((cpus[i].Rapl & POWER_PL1_MASK) == 120U * 8U);
        assert(((cpus[i].Rapl & POWER_PL2_MASK) >> 32) == 190U * 8U);
        assert((cpus[i].Rapl & POWER_PL1_ENABLE) && (cpus[i].Rapl & POWER_PL2_ENABLE));
    }
    size_t records = 0;
    for (size_t i = 0; i < total; ++i) {
        S3_REGISTER_TABLE *table = &nvs->Post[i];
        if (!table->Length) continue;
        size_t package = processors[total - 1 - i].Package;
        for (size_t row = 0; row < table->Length; ++row) {
            if (table->Entries[row].Index != MSR_PACKAGE_POWER_LIMIT) continue;
            ++records;
            assert(table->Entries[row].Width == 64);
            assert(table->Entries[row].Value == cpus[package].Rapl);
        }
    }
    assert(records == F8dSockets);
    mImagePowerLimits.LongWatts = mImagePowerLimits.ShortWatts = 0;

    /* A locked MSR is never replayed: the SMM write would fault. */
    Reset(2);
    SetupF8dS3();
    cpus[0].Rapl = UINT64_C(0x8000000000C86400);
    cpus[1].Rapl = UINT64_C(0x0000000000FA0A00);
    Boot(1);
    assert(mS3Status == S3Configured);
    records = 0;
    for (size_t i = 0; i < total; ++i) {
        S3_REGISTER_TABLE *table = &nvs->Post[i];
        if (!table->Length) continue;
        for (size_t row = 0; row < table->Length; ++row)
            if (table->Entries[row].Index == MSR_PACKAGE_POWER_LIMIT) ++records;
    }
    assert(records == 1);

    /* A platform-owned 0x610 row is never duplicated and does not fail S3 setup. */
    Reset(2);
    SetupF8dS3();
    cpus[0].Rapl = UINT64_C(0x0000000000C86400);
    cpus[1].Rapl = UINT64_C(0x0000000000FA0A00);
    for (size_t i = 0; i < total; ++i)
        if (nvs->Post[i].Length)
            nvs->Post[i].Entries[nvs->Post[i].Length++] =
                (S3_MSR_ENTRY){.Index = MSR_PACKAGE_POWER_LIMIT, .Width = 64, .Value = UINT64_C(0x1234)};
    Boot(1);
    assert(mS3Status == S3Configured);
    size_t ours = 0, platform = 0;
    for (size_t i = 0; i < total; ++i) {
        S3_REGISTER_TABLE *table = &nvs->Post[i];
        if (!table->Length) continue;
        for (size_t row = 0; row < table->Length; ++row) {
            if (table->Entries[row].Index != MSR_PACKAGE_POWER_LIMIT) continue;
            if ((table->Entries[row].Value & 0x7FFF) == (cpus[0].Rapl & 0x7FFF) &&
                ((table->Entries[row].Value >> 32) & 0x7FFF) == ((cpus[0].Rapl >> 32) & 0x7FFF)) ++ours;
            else if (table->Entries[row].Value == UINT64_C(0x1234)) ++platform;
        }
    }
    /* The platform's own rows now carry our limit; untouched tables keep 0x1234. */
    assert(ours >= F8dSockets && platform == 0);
}

static void TestS3PowerSpace(void)
{
    // With six native rows the ratio sequence fits, but five power rows need eleven slots.
    for (int fail = 0; fail <= 1; ++fail) {
        SetupF8dS3();
        mUvConfig.Count = 2;
        for (size_t i = 0; i < 2; ++i) {
            cpus[i].Rapl = UINT64_C(0xFA000000C8) + i;
            mUvConfig.Entries[i] = (UV_ENTRY){(uint32_t)i, {-40, -30}, (uint32_t)-20};
        }
        for (size_t i = 0; i < total; ++i)
            nvs->Post[i].AllocatedSize = (fail ? 10 : 10 + i % 2) * sizeof(S3_MSR_ENTRY);
        TEST_NVS original = *nvs;
        if (fail) failPageAt = 1;
        Boot(1);
        if (fail) {
            assert(mS3Status == S3Allocation && allocatedPages == 1 && freedPages == 1);
            assert(memcmp(nvs, &original, sizeof(original)) == 0);
            continue;
        }
        assert(mS3Status == S3Configured && allocatedPages == 2);
        unsigned owners[2] = {0};
        for (size_t i = 0; i < total; ++i) {
            const S3_REGISTER_TABLE *table = &nvs->Post[i];
            if (table->Length == 2) continue;
            size_t package = processors[total - 1 - i].Package;
            assert(++owners[package] == 1 && table->Length == 12);
            assert(table->Length * sizeof(S3_MSR_ENTRY) <= table->AllocatedSize);
            assert(table->Entries[6].Index == MSR_UNCORE_RATIO_LIMIT);
            assert(table->Entries[7].Index == MSR_PACKAGE_POWER_LIMIT);
            assert(table->Entries[7].Value == cpus[package].Rapl);
            for (size_t j = 8; j < 11; ++j) assert(table->Entries[j].Index == MSR_OC_MAILBOX);
            assert(table->Entries[8].Value == UINT64_C(0x80000311FD800000));
            assert(table->Entries[11].Index == MSR_FLEX_RATIO && (table->Entries[11].Value & OC_LOCK) != 0);
        }
        assert(owners[0] == 1 && owners[1] == 1);
    }
    mUvConfig.Count = 0;
}

static void TestExistingRapl(void)
{
    for (size_t variant = 0; variant < 5; ++variant) {
        SetupF8dS3();
        size_t package = processors[total - 1].Package;
        cpus[package].Rapl = UINT64_C(0xFA000000C8);
        S3_MSR_ENTRY row = {.Index = MSR_PACKAGE_POWER_LIMIT, .Width = 64, .Value = cpus[package].Rapl};
        if (variant == 1) row.Value |= MSR_LOCK;
        if (variant == 2) row.Width = 32;
        nvs->Entries[0][4] = row;
        if (variant == 3) nvs->Entries[2][4] = row;
        if (variant == 4) {
            nvs->Pre[0] = (S3_REGISTER_TABLE){1, 0, sizeof(row), 0, (void *)nvs->Pages[0]};
            nvs->Pre[0].Entries[0] = row;
        }
        TEST_NVS original = *nvs;
        (void)original;
        Boot(1);
        /* A platform-owned 0x610 row (any width/lock/slot) is never duplicated. */
        assert(mS3Status == S3Configured);
        unsigned writes = 0;
        for (size_t i = 0; i < total; ++i)
            for (size_t j = 0; j < nvs->Post[i].Length; ++j)
                writes += nvs->Post[i].Entries[j].Index == MSR_PACKAGE_POWER_LIMIT;
        assert(writes == (variant == 1 || variant == 3 ? 2u : 1u));
    }
}

static void TestSetupSa(void)
{
    for (size_t mode = UvOff; mode <= UvPerSocket; ++mode) {
        SetupNativeS3();
        useVariables = variablePresent = 1;
        savedSettings.Values.Undervolt = (uint8_t)mode;
        savedSettings.Values.Reserved = 20;
        if (mode == UvPerSocket) savedSettings.Count = 1; // Deliberate mismatch.
        Boot(1);
        assert(mS3Status == S3Configured);
        for (size_t slot = 0; slot < 2; ++slot)
            assert(cpus[slot].Mailbox3 == (mode == UvAll ? UvEncode(-20) : 0));
        unsigned rows = 0;
        for (size_t i = 0; i < total; ++i)
            for (size_t j = 0; j < nvs->Post[i].Length; ++j)
                rows += nvs->Post[i].Entries[j].Index == MSR_OC_MAILBOX;
        assert(rows == (mode == UvAll ? 2 : 0));
    }
    SetupNativeS3();
    useVariables = variablePresent = 1;
    savedSettings.Values.Undervolt = UvAll;
    savedSettings.Values.Reserved = 20;
    abortUvWrite = 1;
    TEST_NVS original = *nvs;
    Boot(1);
    assert(!abortUvWrite && mS3Status == S3SocketSetup);
    assert(cpus[0].Mailbox3 == 0 && cpus[1].Mailbox3 == 0);
    assert(memcmp(nvs, &original, sizeof(original)) == 0);
}

static void TestPreserveSa(void)
{
    for (int fail = 0; fail <= 1; ++fail) {
        SetupNativeS3();
        useVariables = variablePresent = 1;
        savedSettings.Values.Undervolt = UvAll;
        savedSettings.Values.All[0] = 30;
        cpus[0].CoreResetsSa = cpus[1].CoreResetsSa = 1;
        cpus[0].Mailbox3 = UvEncode(-20);
        cpus[1].Mailbox3 = UvEncode(-25);
        abortUvWrite = fail;
        Boot(1);
        assert(mS3Status == (fail ? S3SocketSetup : S3Configured));
        assert(cpus[0].Mailbox3 == UvEncode(-20) && cpus[1].Mailbox3 == UvEncode(-25));
        assert(cpus[0].Uv[0] == (fail ? 0 : UvEncode(-30)));
    }
}

static void TestDualSocketS3Rollback(void)
{
    SetupF8dS3();
    useVariables = variablePresent = 1;
    savedSettings.C1e = 1; /* enable: the power policy must be re-applied after the S3 rollback */
    uint64_t stock[F8dSockets][3];
    for (size_t i = 0; i < F8dSockets; ++i) memcpy(stock[i], cpus[i].Limits, sizeof(stock[i]));
    uint8_t original[sizeof(*nvs)];
    memcpy(original, nvs, sizeof(*nvs));

    /* Reject only the last write, after the second socket's ratio bins have changed. */
    cpus[1].RejectedSelector = UINT64_C(0xC0000000FFFF2323);
    Boot(1);

    ExpectActivation("Activate TurboBoost: CPU0 rolled back / CPU1 verify fail");
    assert(cpus[1].RejectedSelectorWrites == 1);
    assert(mS3Status == S3SocketSetup && strcmp(output[6], "S3: socket setup") == 0);
    assert(memcmp(original, nvs, sizeof(*nvs)) == 0);
    for (size_t i = 0; i < F8dSockets; ++i) {
        assert(memcmp(cpus[i].Limits, stock[i], sizeof(stock[i])) == 0);
        // The rollback undid the S3 pass power writes; ReadyToBoot re-applied them.
        assert((cpus[i].PowerCtl & C1E_ENABLE) != 0);
    }
}

static void TestMaximumThreadsWithSparseApicIds(void)
{
    // Interleave packages and use sparse APIC IDs. The native S3 tables are
    // in reverse order, so no mapping can rely on an MP array index.
    mUvConfig.Count = 0;
    for (size_t sockets = 1; sockets <= MAX_SOCKETS; sockets *= 2) {
        Reset(sockets * MAX_CORES * 2);
        for (size_t i = 0; i < total; ++i) {
            EFI_PROCESSOR_INFORMATION *processor = &processors[i];
            processor->Package = (uint32_t)(i % sockets);
            processor->ProcessorId = 0x100 + (uint32_t)i * 7;
            processor->Core = (uint32_t)(i / sockets % MAX_CORES * 3);
            processor->Thread = (uint32_t)(i / sockets / MAX_CORES);
        }
        cpus[0].Ratio = 38;
        cpus[1].Ratio = 39;
        for (size_t i = 0; i < sockets; ++i) cpus[i].Rapl = UINT64_C(0xFA000000C8) + i;
        BuildNativeS3Tables();
        Boot(1);
        assert(mS3Status == S3Configured && strstr(output[5], "CPU0 x38"));
        if (sockets > 1) assert(strstr(output[5], "CPU1 x39"));
        unsigned writes[MAX_SOCKETS] = {0};
        for (size_t i = 0; i < total; ++i) {
            const S3_REGISTER_TABLE *table = &nvs->Post[i];
            size_t package = processors[total - 1 - i].Package;
            for (size_t j = 0; j < table->Length; ++j) {
                if (table->Entries[j].Index != MSR_PACKAGE_POWER_LIMIT) continue;
                assert(table->Entries[j].Value == cpus[package].Rapl);
                ++writes[package];
            }
        }
        for (size_t i = 0; i < sockets; ++i) assert(cpus[i].Writes != 0 && writes[i] == 1);
    }
}

static uint8_t hiiList[768];
static size_t hiiCursor;
static size_t hiiStringsOffset, hiiStringsLength, hiiFormsOffset, hiiFormsLength;

static void HiiPut(uint8_t value)
{
    assert(hiiCursor < sizeof(hiiList));
    hiiList[hiiCursor++] = value;
}

static void HiiPut16(uint16_t value)
{
    HiiPut((uint8_t)value);
    HiiPut((uint8_t)(value >> 8));
}

static void HiiPut32(uint32_t value)
{
    HiiPut16((uint16_t)value);
    HiiPut16((uint16_t)(value >> 16));
}

static void HiiAlign(void)
{
    while ((hiiCursor & 3) != 0) HiiPut(0);
}

static void HiiPutText(const char *text)
{
    while (*text != 0) HiiPut16((uint16_t)*text++);
    HiiPut16(0);
}

static const uint8_t hiiGuidBytes[16] = {1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16};
static const EFI_GUID hiiGuid = {0x04030201, 0x0605, 0x0807, {9,10,11,12,13,14,15,16}};

static void HiiPutOneOf(uint16_t prompt, uint16_t question, uint16_t offset,
    const uint16_t *labels, const uint8_t *values, size_t count)
{
    HiiPut(0x05);
    HiiPut(0x80 | 17);
    HiiPut16(prompt);
    HiiPut16(0);
    HiiPut16(question);
    HiiPut16(1);
    HiiPut16(offset);
    HiiPut(0);
    HiiPut(0);
    HiiPut(0);
    HiiPut(0xFF);
    HiiPut(0);
    for (size_t i = 0; i < count; ++i) {
        HiiPut(0x09); HiiPut(7); HiiPut16(labels[i]); HiiPut(0); HiiPut(0); HiiPut(values[i]);
    }
    HiiPut(0x29); HiiPut(2);
}

static void HiiPutNumeric(uint16_t prompt, uint16_t question, uint16_t offset, uint8_t flags)
{
    HiiPut(0x07); HiiPut(16);
    HiiPut16(prompt); HiiPut16(0); HiiPut16(question); HiiPut16(1); HiiPut16(offset);
    HiiPut(flags); HiiPut(0); HiiPut(0xFF); HiiPut(0);
}

static void BuildHiiList(void)
{
    hiiCursor = 20; // package list header
    size_t strings = hiiCursor;
    HiiPut(0); HiiPut(0); HiiPut(0); HiiPut(HII_PACKAGE_STRINGS);
    HiiPut32(52);
    HiiPut32(52);
    for (size_t i = 0; i < 32; ++i) HiiPut(0);
    HiiPut16(0);
    HiiPut('e'); HiiPut('n'); HiiPut('-'); HiiPut('U'); HiiPut('S'); HiiPut(0);
    HiiPut(0x14); HiiPutText("ACPI T-States");
    HiiPut(0x14); HiiPutText("Disable");
    HiiPut(0x14); HiiPutText("Enable");
    HiiPut(0x14); HiiPutText("Power Technology");
    HiiPut(0x14); HiiPutText("Custom");
    HiiPut(0x14); HiiPutText("Energy Efficient");
    HiiPut(0x14); HiiPutText("PERF_P_LIMIT");
    HiiPut(0x14); HiiPutText("FIVR Efficiency Management");
    HiiPut(0x14); HiiPutText("FIVR Faults");
    HiiPut(0x14); HiiPutText("CAS Latency");
    HiiPut(0x00);
    size_t stringsEnd = hiiCursor;
    HiiAlign();

    size_t forms = hiiCursor;
    HiiPut(0); HiiPut(0); HiiPut(0); HiiPut(HII_PACKAGE_FORMS);
    HiiPut(0x24); HiiPut(33);
    for (size_t i = 0; i < sizeof(hiiGuidBytes); ++i) HiiPut(hiiGuidBytes[i]);
    HiiPut16(1);
    HiiPut16(0x2000);
    for (const char *name = "IntelSetup"; ; ++name) {
        HiiPut((uint8_t)*name);
        if (*name == 0) break;
    }
    HiiPutOneOf(1, 0x100, 0xAB, (const uint16_t[]){2, 3}, (const uint8_t[]){0, 1}, 2);
    HiiPutOneOf(4, 0x101, 0x137B, (const uint16_t[]){2, 6, 5}, (const uint8_t[]){0, 1, 2}, 3);
    HiiPutOneOf(7, 0x102, 0x1360, (const uint16_t[]){2}, (const uint8_t[]){0}, 1);
    HiiPutOneOf(8, 0x103, 0x1691, (const uint16_t[]){2, 3}, (const uint8_t[]){0, 1}, 2);
    HiiPutOneOf(9, 0x104, 0x1690, (const uint16_t[]){3, 2}, (const uint8_t[]){1, 0}, 2);
    HiiPutNumeric(10, 0x105, 0x1238, 0);
    size_t formsEnd = hiiCursor;
    HiiAlign();

    for (size_t i = 0; i < sizeof(hiiGuidBytes); ++i) hiiList[i] = hiiGuidBytes[i];
    uint32_t total = (uint32_t)hiiCursor;
    hiiList[16] = (uint8_t)total;
    hiiList[17] = (uint8_t)(total >> 8);
    hiiList[18] = (uint8_t)(total >> 16);
    hiiList[19] = (uint8_t)(total >> 24);
    uint32_t stringsSize = (uint32_t)(stringsEnd - strings);
    hiiList[strings] = (uint8_t)stringsSize;
    hiiList[strings + 1] = (uint8_t)(stringsSize >> 8);
    hiiList[strings + 2] = (uint8_t)(stringsSize >> 16);
    uint32_t formsSize = (uint32_t)(formsEnd - forms);
    hiiList[forms] = (uint8_t)formsSize;
    hiiList[forms + 1] = (uint8_t)(formsSize >> 8);
    hiiList[forms + 2] = (uint8_t)(formsSize >> 16);
    hiiStringsOffset = strings;
    hiiStringsLength = stringsEnd - strings;
    hiiFormsOffset = forms;
    hiiFormsLength = formsEnd - forms;
}

static void TestHiiForms(void)
{
    BuildHiiList();
    static const char *const tStatesPrompts[] = {"ACPI T-States"};
    static const char *const powerPrompts[] = {"Power Technology"};
    static const char *const missingPrompts[] = {"Missing Question"};
    static const char *const casPrompts[] = {"CAS Latency"};
    static const char *const tStatesLabels[] = {"disable", "enable"};
    static const char *const powerLabels[] = {"disable", "energy efficient", "custom"};
    const HII_POLICY_TARGET targets[4] = {
        {tStatesPrompts, 1, "IntelSetup", tStatesLabels, 2},
        {powerPrompts, 1, "IntelSetup", powerLabels, 3},
        {missingPrompts, 1, "IntelSetup", powerLabels, 3},
        {casPrompts, 1, "IntelSetup", NULL, 0},
    };
    HII_POLICY policies[4] = {0};
    HII_STRINGS debugStrings;
    assert(HiiStringsInit(&debugStrings, hiiList + hiiStringsOffset, hiiStringsLength));
    assert(HiiStringMatches(HiiStringLookup(&debugStrings, 1), "ACPI T-States"));
    assert(HiiStringMatches(HiiStringLookup(&debugStrings, 4), "Power Technology"));
    assert(HiiStringMatches(HiiStringLookup(&debugStrings, 6), "Energy Efficient"));
    assert(HiiReadPolicy(hiiList + hiiFormsOffset, hiiFormsLength, &debugStrings, targets, 4, policies));
    assert(HiiFindPolicy(hiiList, hiiCursor, targets, 4, policies));
    assert(policies[0].Found && policies[0].Offset == 0xAB && policies[0].Width == 1);
    assert(policies[0].OptionValues[0] == 0 && policies[0].OptionValues[1] == 1);
    assert(policies[1].Found && policies[1].Offset == 0x137B);
    assert(policies[1].OptionValues[0] == 0 && policies[1].OptionValues[1] == 1 &&
        policies[1].OptionValues[2] == 2);
    assert(!policies[2].Found);
    assert(policies[3].Found && policies[3].Offset == 0x1238 && policies[3].Width == 1);
    for (size_t i = 0; i < 8; ++i) assert(policies[0].Guid.Data4[i] == hiiGuid.Data4[i]);
    assert(policies[0].Guid.Data1 == hiiGuid.Data1 && policies[0].Guid.Data2 == hiiGuid.Data2 &&
           policies[0].Guid.Data3 == hiiGuid.Data3);

    // A truncated package list is rejected without reading past the buffer.
    assert(!HiiFindPolicy(hiiList, 24, targets, 3, policies));
    // The varstore name must match; another store never matches.
    const HII_POLICY_TARGET wrong = {tStatesPrompts, 1, "OtherSetup", tStatesLabels, 2};
    HII_POLICY wrongPolicy = {0};
    assert(HiiFindPolicy(hiiList, hiiCursor, &wrong, 1, &wrongPolicy) && !wrongPolicy.Found);
}

static HII_DATABASE testHii;
static EFI_HANDLE hiiHandle;

static EFI_STATUS EFIAPI ListTestPackageLists(HII_DATABASE *hii, uint8_t type, const EFI_GUID *guid,
    size_t *count, EFI_HANDLE **handles)
{
    assert(hii == &testHii && type == 0 && guid == NULL);
    hiiHandles[0] = &hiiHandle;
    *count = 1;
    *handles = hiiHandles;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI ExportTestPackageLists(HII_DATABASE *hii, EFI_HANDLE handle, size_t *size, void *buffer)
{
    assert(hii == &testHii && handle == &hiiHandle);
    if (*size < hiiCursor) {
        *size = hiiCursor;
        return EFI_BUFFER_TOO_SMALL;
    }
    memcpy(buffer, hiiList, hiiCursor);
    *size = hiiCursor;
    return EFI_SUCCESS;
}

static void TestHiiPolicy(void)
{
    BuildHiiList();
    memset(intelSetupSaved, 0, sizeof(intelSetupSaved));
    intelSetupSaved[0xAB] = 1;     // Enable
    intelSetupSaved[0x137B] = 2;   // Custom
    intelSetupSaved[0x1360] = 1;   // PERF_P_LIMIT enabled
    intelSetupSaved[0x1238] = 15;  // CAS Latency for the diagnostic line
    intelSetupSaved[0x1690] = 1;   // FIVR Faults enabled
    intelSetupSaved[0x1691] = 1;   // FIVR efficiency management enabled
    intelSetupPresent = 1;
    intelSetupWrites = 0;
    hiiExportSize = hiiCursor;
    testHii = (HII_DATABASE){.ListPackageLists = ListTestPackageLists,
        .ExportPackageLists = ExportTestPackageLists};
    EFI_BOOT_SERVICES boot = {.AllocatePool = AllocatePool, .FreePool = FreePool};
    EFI_RUNTIME_SERVICES runtime = {.GetVariable = GetTestVariable, .SetVariable = SetTestVariable};
    SETUP_SETTINGS settings = mSetupDefaults;

    // Concrete Setup values are applied with the platform's own option values.
    settings.TStates = 1;          // Disabled -> IntelSetup option 0
    settings.PowerTechnology = 2;  // Energy Efficient -> IntelSetup option 1
    assert(SetupPolicyFromHii(&testHii, &boot, &runtime, &settings) == 0);
    assert(intelSetupSaved[0xAB] == 0 && intelSetupSaved[0x137B] == 1 && intelSetupSaved[0x1360] == 0);
    assert(intelSetupSaved[0x1691] == 0 && intelSetupWrites == 4);
    assert(strstr(mMemoryTimings, "RAM: ") == mMemoryTimings && strstr(mMemoryTimings, "CL=15") != NULL);
    // Values already match: read back but write nothing.
    assert(SetupPolicyFromHii(&testHii, &boot, &runtime, &settings) == 0 && intelSetupWrites == 4);

    // Driver defaults are concrete: a fresh profile writes Disabled/Custom.
    SETUP_SETTINGS fresh = mSetupDefaults;
    intelSetupSaved[0xAB] = 0;
    intelSetupSaved[0x137B] = 0;
    assert(fresh.TStates == 1 && fresh.PowerTechnology == 3);
    assert(SetupPolicyFromHii(&testHii, &boot, &runtime, &fresh) == 0);
    assert(intelSetupSaved[0xAB] == 0 && intelSetupSaved[0x137B] == 2);

    // A zero field takes the image policy, and the page is mirrored with the
    // concrete value so it never keeps showing "Unchanged".
    intelSetupSaved[0xAB] = 1;
    intelSetupSaved[0x137B] = 0;
    settings.TStates = 0;
    settings.PowerTechnology = 0;
    settings.PerfPLimit = 0;
    settings.FivrEfficiency = 0;
    mTurboPolicy.TStates = 1;
    mTurboPolicy.PowerTechnology = 3;
    assert(SetupPolicyFromHii(&testHii, &boot, &runtime, &settings) == 1);
    assert(settings.TStates == 1 && settings.PowerTechnology == 3);
    assert(intelSetupSaved[0xAB] == 0 && intelSetupSaved[0x137B] == 2);

    // An explicit Setup value wins over the image policy.
    settings.TStates = 2; // Enabled
    assert(SetupPolicyFromHii(&testHii, &boot, &runtime, &settings) == 0 && intelSetupSaved[0xAB] == 1);
    // The FIVR efficiency setting is guarded by the OVP/OCP protection.
    intelSetupSaved[0x1690] = 0; // FIVR Faults disabled
    intelSetupSaved[0x1691] = 1;
    settings.FivrEfficiency = 1;
    assert(SetupPolicyFromHii(&testHii, &boot, &runtime, &settings) == 0 && intelSetupSaved[0x1691] == 1);
    mTurboPolicy.TStates = 0;
    mTurboPolicy.PowerTechnology = 0;
    hiiExportSize = 0;
    intelSetupPresent = 0;
}

static void TestSignedOffsets(void)
{
    assert(UvValid(120, 0) && UvValid(-120, 0) && !UvValid(121, 0) && !UvValid(-121, 0));
    assert(UvValid(150, 1) && UvValid(-150, 1) && !UvValid(151, 1) && !UvValid(-151, 1));
    assert(UvValid(60, 2) && UvValid(-60, 2) && !UvValid(61, 2) && !UvValid(-61, 2));
    assert(!UvValid(0, 3));
    assert(UvEncode(1) == UINT32_C(0x00200000));
    assert(UvEncode(20) == UINT32_C(0x02800000));
    assert(UvEncode(-20) == UINT32_C(0xFD800000));
    assert(UvEncode(-1) == UINT32_C(0xFFE00000));
    assert(UvEncode(150) == UINT32_C(0x13400000));
    assert(UvEncode(-150) == UINT32_C(0xECC00000));

    Reset(2);
    mUvConfig.Count = 2;
    mUvConfig.Entries[0] = (UV_ENTRY){0, {25, -40}, (uint32_t)15};
    mUvConfig.Entries[1] = (UV_ENTRY){1, {120, 150}, (uint32_t)-60};
    Boot(1);
    assert(cpus[0].Uv[0] == UvEncode(25) && cpus[0].Uv[1] == UvEncode(-40));
    assert(cpus[1].Uv[0] == UvEncode(120) && cpus[1].Uv[1] == UvEncode(150));
    assert(cpus[0].Mailbox3 == UvEncode(15) && cpus[1].Mailbox3 == UvEncode(-60));
    assert(strcmp(output[7], "Undervolt: CPU0 +25/-40/+15 | CPU1 +120/+150/-60") == 0);
    mUvConfig.Count = 0;

    Reset(2);
    mUvConfig.Count = 1;
    mUvConfig.Entries[0] = (UV_ENTRY){UV_ALL_PACKAGES, {20, 0}, 0};
    Boot(1);
    for (size_t i = 0; i < 2; ++i)
        assert(cpus[i].Uv[0] == UvEncode(20) && cpus[i].Uv[1] == 0 && cpus[i].Mailbox3 == 0);
    assert(strcmp(output[7], "Undervolt: +20/0") == 0);
    mUvConfig.Count = 0;

    static const UV_ENTRY invalid[] = {
        {0, {121, 0}, 0}, {0, {0, 151}, 0}, {0, {0, 0}, (uint32_t)61},
        {0, {-121, 0}, 0}, {0, {0, -151}, 0}, {0, {0, 0}, (uint32_t)-61},
    };
    for (size_t i = 0; i < sizeof(invalid) / sizeof(invalid[0]); ++i) {
        Reset(1);
        mUvConfig.Count = 1;
        mUvConfig.Entries[0] = invalid[i];
        Boot(0);
        assert(cpus[0].Writes == 0 && cpus[0].Uv[0] == 0 && cpus[0].Uv[1] == 0);
    }
    mUvConfig.Count = 0;
}

static void TestDiagnosticQr(void)
{
    uint8_t qr[qrcodegen_BUFFER_LEN_MAX], temp[qrcodegen_BUFFER_LEN_MAX];
    const char *text = "HUANANZHI X99-F8D Plus SPS 3.1.3.121 CPU 306F2 x38 S3 configured";
    assert(EncodeQrText(text, qr, temp));
    int size = qrcodegen_getSize(qr);
    assert(size == 33);
    uint32_t hash = 2166136261u;
    for (int y = 0; y < size; ++y)
        for (int x = 0; x < size; ++x) {
            hash ^= qrcodegen_getModule(qr, x, y) ? 1u : 0u;
            hash *= 16777619u;
        }
    // This exact matrix was decoded back to the text with zxing-cpp.
    assert(hash == UINT32_C(0x052fbf9e));
}

static void TestDiagnosticPublication(void)
{
    Reset(2);
    useVariables = variablePresent = 1;
    Boot(1);
    assert(diagWrites > 0);
    assert(savedDiagnostic.Magic == BOOT_DIAGNOSTIC_MAGIC && savedDiagnostic.Version == 1);
    assert(savedDiagnosticSize == 8 + savedDiagnostic.Length);
    assert(strstr(savedDiagnostic.Text, "Check CPU:") != NULL);
    assert(strstr(savedDiagnostic.Text, "Activate TurboBoost:") != NULL);
    assert(strstr(savedDiagnostic.Text, "S3:") != NULL);
}

int main(void)
{
    assert(UvEncode(-20) == UINT32_C(0xFD800000));
    Reset(2);
    mUvConfig.Count = 2;
    mUvConfig.Entries[0] = (UV_ENTRY){0, {-60,-60}, 0};
    mUvConfig.Entries[1] = (UV_ENTRY){1, {-60,-60}, 0};
    Boot(1);
    assert(strcmp(output[7], "Undervolt: -60/-60") == 0);
    Reset(2);
    mUvConfig.Count = 2;
    mUvConfig.Entries[0] = (UV_ENTRY){1, {-25,-40}, 0};
    mUvConfig.Entries[1] = (UV_ENTRY){0, {-20,-35}, 0};
    Boot(0);
    for (size_t i = 0; i < 2; ++i) {
        assert(cpus[i].Uv[0] == UvEncode(-20 - (int)i*5));
        assert(cpus[i].Uv[1] == UvEncode(-35 - (int)i*5));
    }
    Reset(2); cpus[1].RejectUv = 1;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 rolled back / CPU1 UV verify failed");
    assert(cpus[0].Uv[0] == 0 && cpus[0].Uv[1] == 0);
    assert(strcmp(output[7], "Undervolt: failed; CPU1 UV verify failed") == 0);
    Reset(2);
    abortUvWrite = 1;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 rolled back / CPU1 AP failed");
    assert(cpus[1].UvWrites[0] == 2 && !cpus[1].Uv[0] && !cpus[0].Uv[0] && !cpus[0].Uv[1]);
    Reset(2);
    cpus[0].RejectCacheCode = 0x02;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 UV write failed (Cache, OC 0x02) / CPU1 skipped");
    assert(cpus[0].Uv[0] == 0 && cpus[0].Uv[1] == 0);
    assert(cpus[0].UvWrites[0] == 2 && cpus[0].UvWrites[1] == 1 && cpus[0].Writes == 0);
    assert(cpus[1].UvWrites[0] == 0 && cpus[1].UvWrites[1] == 0);
    Reset(2);
    cpus[0].VaryUvReadback = 1;
    cpus[0].Uv[0] = 0x1234;
    Boot(1);
    assert(cpus[0].Uv[0] == (0x1234 | UvEncode(-20)) && cpus[0].Writes != 0);
    Reset(1); Boot(0); assert(cpus[0].Uv[0] == 0 && cpus[0].Writes == 0);
    mUvConfig.Count = 4;
    for (size_t i = 0; i < 4; ++i) mUvConfig.Entries[i] = (UV_ENTRY){(uint32_t)i, {-10-(int)i*5,-20-(int)i*5}, 0};
    Reset(4); Boot(1);
    for (size_t i = 0; i < 4; ++i) {
        assert(cpus[i].Uv[0] == UvEncode(-10-(int)i*5));
        assert(cpus[i].Uv[1] == UvEncode(-20-(int)i*5));
    }
    assert(strcmp(output[7], "Undervolt: CPU0 -10/-20 | CPU1 -15/-25 | CPU2 -20/-30 | CPU3 -25/-35") == 0);
    mUvConfig.Entries[3].Id = 2;
    Reset(4); Boot(0); for (size_t i = 0; i < 4; ++i) assert(cpus[i].Writes == 0 && cpus[i].Uv[0] == 0);
    for (size_t sockets = 1; sockets <= 3; sockets += 2) {
        mUvConfig.Count = (uint32_t)sockets;
        for (size_t i = 0; i < sockets; ++i)
            mUvConfig.Entries[i] = (UV_ENTRY){(uint32_t)i, {-15-(int)i*5,-30-(int)i*5}, 0};
        Reset(sockets);
        Boot(0);
        for (size_t i = 0; i < sockets; ++i) {
            assert(cpus[i].Uv[0] == UvEncode(-15-(int)i*5));
            assert(cpus[i].Uv[1] == UvEncode(-30-(int)i*5));
        }
    }
    mUvConfig.Entries[0].Reserved = SETUP_SA_LIMIT + 1;
    Reset(3); Boot(0);
    for (size_t i = 0; i < 3; ++i) assert(cpus[i].Writes == 0 && cpus[i].Uv[0] == 0);
    mUvConfig.Count = 0;
    /* Bug FIVR settings: the flag plus a setpoint drive the ser8989 mailbox order. */
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 1;
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    useVariables = variablePresent = 1;
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) {
        assert(cpus[socket].SvidWrites == 1 && cpus[socket].SvidPayload == 0x8000074D);
        assert(cpus[socket].FivrParams == 1 && cpus[socket].FivrPayload[0] == FIVR_FAULTS_ENABLE);
        assert((cpus[socket].Uv[0] >> 24) == 0xFF && (cpus[socket].Uv[1] >> 24) == 0xFE);
        assert(cpus[socket].Fivr3Writes == 1);
        assert(cpus[socket].Uncore == 0x1C1C); // clamped to the fused ceiling (0x1C), not a fixed 29
        assert((cpus[socket].FlexRatio & OC_LOCK) != 0);
    }
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 1;
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    useVariables = variablePresent = 1;
    cpus[0].UnknownFault = cpus[1].UnknownFault = 1;
    Boot(0);
    /* An inconclusive 0x14 read is not a reason to drop the overclock. */
    for (size_t socket = 0; socket < 2; ++socket) {
        assert(cpus[socket].SvidWrites == 1);
        assert((cpus[socket].FlexRatio & OC_LOCK) != 0);
    }
    /* The experimental 0x14 readback does not block: the 0x15 write requested the
       FIVR protection, and the readback is not authoritative on this platform. */
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 1;
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    useVariables = variablePresent = 1;
    cpus[0].FaultsDisabled = cpus[1].FaultsDisabled = 1;
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) assert(cpus[socket].SvidWrites == 1);
    /* A one-off SVID rejection is retried instead of failing the boot. */
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 1;
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    useVariables = variablePresent = 1;
    cpus[1].RejectSvidOnce = 1;
    Boot(0);
    assert(cpus[1].SvidWrites == 2);
    for (size_t socket = 0; socket < 2; ++socket) assert((cpus[socket].FlexRatio & OC_LOCK) != 0);
    /* A retried FIVR restore must not keep reporting rollback error after success. */
    Reset(1);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 1;
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    useVariables = variablePresent = 1;
    cpus[0].RejectSvid = 1;
    cpus[0].RejectFivrRestoreOnce = 1;
    Boot(1);
    assert((cpus[0].FlexRatio & OC_LOCK) == 0);
    assert(strstr(output[5], "rollback err") == NULL);
    /* A reachability dispatch failure rolls back applied settings before any lock. */
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 1;
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    useVariables = variablePresent = 1;
    failedReachAp = 0; /* processor 0 is the AP of the second socket in banner order */
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) {
        assert((cpus[socket].FlexRatio & OC_LOCK) == 0);
        assert(cpus[socket].Limits[0] == UINT64_C(0x1212121212121212));
        assert(cpus[socket].Rapl == 0);
    }
    /* A lock-pass dispatch failure cannot clear an already locked socket;
       unlocked sockets are restored and the partial failure is reported. */
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 1;
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    useVariables = variablePresent = 1;
    failedLockAp = 0;
    Boot(1);
    assert((cpus[0].FlexRatio & OC_LOCK) != 0);
    assert((cpus[1].FlexRatio & OC_LOCK) == 0);
    assert(cpus[0].Rapl == 0 && cpus[0].PowerCtl == 0);
    assert(strstr(output[5], "AP failed") != NULL);
    /* A later socket failure rolls the first one back: no OC Lock may be left behind. */
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 1;
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    useVariables = variablePresent = 1;
    cpus[1].RejectSvid = 1;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 x34 / CPU1 x35");
    assert(row == 9 && strcmp(output[7], "Bug FIVR: CPU0 set 1825 mV (0x74D) / CPU1 0x13 -> 0x02") == 0);
    // The rejected SVID setpoint is reported, but it must not lock the ratios one-way.
    assert(output[8][0] == 'R');
    for (size_t socket = 0; socket < 2; ++socket) assert((cpus[socket].FlexRatio & OC_LOCK) == 0);
    mUvConfig.Reserved[0] = mUvConfig.Reserved[1] = 0;
    mUvConfig.Reserved[0] = mUvConfig.Reserved[1] = 0;
    /* The image policy can enable Bug FIVR when Setup leaves it disabled. */
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 0;
    savedSettings.Vccin[0] = savedSettings.Vccin[1] = 0;
    useVariables = variablePresent = 1;
    mUvConfig.Reserved[0] = 1;
    mUvConfig.Reserved[1] = 0x74D;
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) assert(cpus[socket].SvidWrites == 1);
    mUvConfig.Reserved[0] = mUvConfig.Reserved[1] = 0;
    /* An older Setup can have Bug FIVR enabled without a manually saved VCCIN. */
    Reset(2);
    savedSettings.BugFivr = 1;
    useVariables = variablePresent = 1;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 x34 / CPU1 x35");
    for (size_t socket = 0; socket < 2; ++socket) assert(cpus[socket].SvidWrites == 0);

    Reset(2);
    savedSettings.BugFivr = 1;
    useVariables = variablePresent = 1;
    mUvConfig.Reserved[0] = 1;
    mUvConfig.Reserved[1] = 0x74D;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 x34 / CPU1 x35");
    for (size_t socket = 0; socket < 2; ++socket)
        assert(cpus[socket].SvidWrites == 1 && cpus[socket].SvidPayload == 0x8000074D);
    mUvConfig.Reserved[0] = mUvConfig.Reserved[1] = 0;

    /* Bug FIVR is a two-state Setup setting; its VCCIN setpoint comes from Setup. */
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 0; /* disabled: no SVID write */
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    useVariables = variablePresent = 1;
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) assert(cpus[socket].SvidWrites == 0);
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.BugFivr = 1; /* enabled: applies the Setup setpoint */
    savedSettings.Vccin[0] = 0x4D;
    savedSettings.Vccin[1] = 0x07;
    useVariables = variablePresent = 1;
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) {
        assert(cpus[socket].SvidWrites == 1 && cpus[socket].SvidPayload == 0x8000074D);
    }
    savedSettings = mSetupDefaults;
    useVariables = variablePresent = 0;
    mSetupBoot = mSetupDefaults;
    /* IccMax is written into 0x601 and skipped when the MSR is locked. */
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.IccMax[0] = 0x00;
    savedSettings.IccMax[1] = 0x08; /* 2048 / 4 = 512 A */
    useVariables = variablePresent = 1;
    cpus[0].Icc = cpus[1].Icc = UINT64_C(0x0000000000000580);
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) assert(cpus[socket].Icc == UINT64_C(0x800));
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.IccMax[0] = 0x00;
    savedSettings.IccMax[1] = 0x08;
    useVariables = variablePresent = 1;
    cpus[0].Icc = cpus[1].Icc = UINT64_C(0x80000580); /* locked */
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) assert(cpus[socket].Icc == UINT64_C(0x80000580));
    /* A failed RAPL/current write must roll back sockets whose only changed state is power policy. */
    const uint64_t initialRapl = UINT64_C(0x0000000000C86400);
    Reset(2);
    cpus[0].Uncore = cpus[1].Uncore = UINT64_C(0x1E1E);
    cpus[0].Rapl = cpus[1].Rapl = initialRapl;
    cpus[1].RejectRapl = 1;
    Boot(1);
    assert(cpus[0].Rapl == initialRapl && cpus[1].Rapl == initialRapl);
    assert(cpus[0].Uncore == UINT64_C(0x1E1E));

    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.IccMax[0] = 0x00;
    savedSettings.IccMax[1] = 0x08;
    useVariables = variablePresent = 1;
    cpus[0].Uncore = cpus[1].Uncore = UINT64_C(0x1E1E);
    const uint64_t targetRapl = POWER_PL1_ENABLE | POWER_PL2_ENABLE |
        UINT64_C(250) | (UINT64_C(300) << 32);
    cpus[0].Rapl = cpus[1].Rapl = targetRapl;
    cpus[0].Icc = cpus[1].Icc = UINT64_C(0x0000000000000580);
    cpus[1].RejectIcc = 1;
    Boot(1);
    assert(cpus[0].Icc == UINT64_C(0x580) && cpus[1].Icc == UINT64_C(0x580));
    savedSettings = mSetupDefaults;
    useVariables = variablePresent = 0;
    /* C1E is a two-state Setup choice applied to MSR_POWER_CTL bit 1. */
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.C1e = 2; /* disable */
    useVariables = variablePresent = 1;
    cpus[0].PowerCtl = cpus[1].PowerCtl = UINT64_C(0x00000000000000A2);
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) assert((cpus[socket].PowerCtl & C1E_ENABLE) == 0);
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.C1e = 0; /* legacy value: treated as disabled */
    useVariables = variablePresent = 1;
    cpus[0].PowerCtl = cpus[1].PowerCtl = UINT64_C(0x00000000000000A2);
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) assert((cpus[socket].PowerCtl & C1E_ENABLE) == 0);
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.C1e = 1; /* enable */
    useVariables = variablePresent = 1;
    cpus[0].PowerCtl = cpus[1].PowerCtl = UINT64_C(0x00000000000000A0);
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) assert((cpus[socket].PowerCtl & C1E_ENABLE) != 0);
    Reset(2);
    savedSettings = mSetupDefaults;
    savedSettings.PowerCtlPolicy = 1; /* clear the performance-limit bits */
    savedSettings.Epb = 1; /* bias 0 = performance */
    savedSettings.Workload = 2; /* hint 1 */
    useVariables = variablePresent = 1;
    cpus[0].PowerCtl = cpus[1].PowerCtl = UINT64_C(0x2904005B);
    cpus[0].A01 = cpus[1].A01 = 0;
    Boot(0);
    for (size_t socket = 0; socket < 2; ++socket) {
        assert((cpus[socket].PowerCtl & (POWER_PERFORMANCE_SWITCH | PKG_CSTATE_LATENCY_NEG)) == 0);
        assert((cpus[socket].PowerCtl & ENERGY_EFFICIENT_TURBO) != 0);
        assert((cpus[socket].A01 & 7) == 1 && ((cpus[socket].A01 >> 3) & 0xF) == 0);
        assert(cpus[socket].Epb == 0);
    }
    savedSettings = mSetupDefaults;
    useVariables = variablePresent = 0;
    savedSettings = mSetupDefaults;
    useVariables = variablePresent = 0;
    for (size_t sockets = 1; sockets <= 4; ++sockets) {
        Reset(sockets);
        Boot(1);
        for (size_t index = 0; index < sockets; ++index) {
            TEST_CPU *cpu = &cpus[index];
            assert(cpu->Writes == 2 && (cpu->FlexRatio & OC_LOCK) != 0);
            assert(cpu->Limits[0] == (UINT64_C(0x1212121212121200) | cpu->Ratio));
            assert(cpu->Limits[1] == UINT64_C(0x1313131313131313));
            assert(cpu->Limits[2] == UINT64_C(0xC0000000FFFF1414));
        }
    }
    assert(strcmp(output[0], TURBO_UNLOCK_BANNER) == 0);
    assert(strcmp(output[1], "Check CPU: 000306F2 / 000306F2 / 000306F2 / 000306F2") == 0);
    assert(strcmp(output[2], "Check microcode: 00000000 / 00000000 / 00000000 / 00000000") == 0);
    assert(strcmp(output[3], "Check OC Lock: clear / clear / clear / clear") == 0);
    assert(strcmp(output[4], "Check MAX_RATIO: x34 / x35 / x36 / x37") == 0);
    assert(strncmp(output[7], "Ring: CPU0 x28 / PL1 250 W / PL2 300 W", 38) == 0);
    ExpectActivation("Activate TurboBoost: CPU0 x34 / CPU1 x35 / CPU2 x36 / CPU3 x37");
    /* Xeon v4 (Broadwell-EP) is detected explicitly and never programmed. */
    Reset(1);
    cpus[0].Signature = 0x406F1;
    Boot(1);
    assert(strcmp(output[1], "Check CPU: 000406F1") == 0);
    ExpectActivation("Activate TurboBoost: CPU0 v4 - unlock not applied");
    assert(cpus[0].Writes == 0);
    Reset(1);
    total = 36;
    for (size_t index = 0; index < total; ++index) {
        processors[index].StatusFlag = PROCESSOR_ENABLED_BIT;
        processors[index].Core = 5 + (uint32_t)(index / 2) * 2;
    }
    Boot(0);
    assert(cpus[0].Writes == 4 && cpus[0].Limits[0] == UINT64_C(0x2222222222222222));
    assert(cpus[0].Limits[1] == cpus[0].Limits[0] && cpus[0].Limits[2] == UINT64_C(0xC0000000FFFF2222));

    Reset(1);
    total = 2;
    processors[1] = (EFI_PROCESSOR_INFORMATION){.StatusFlag = PROCESSOR_ENABLED_BIT, .Core = 12};
    patchedProcessor = 1;
    Boot(1);
    assert(strcmp(output[2], "Check microcode: 00000043") == 0);
    ExpectActivation("Activate TurboBoost: CPU0 microcode");
    assert(cpus[0].Writes == 0);

    Reset(1);
    cpus[0].PlatformInfo = 0x1600;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 ratio R/O");
    assert(cpus[0].Writes == 0);

    Reset(4);
    cpus[1].Microcode = 0x43;
    cpus[2].FlexRatio = OC_LOCK;
    cpus[3].Mailbox = MAILBOX_BUSY;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 skipped / CPU1 microcode / CPU2 OC locked / CPU3 mailbox busy");
    for (size_t index = 0; index < 4; ++index) assert(cpus[index].Writes == 0);

    Reset(2);
    failedAp = 0;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 skipped / CPU1 AP failed");
    assert(cpus[0].Writes == 0 && cpus[1].Writes == 0);

    Reset(2);
    cpus[0].RejectWrite = 1;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 verify fail / CPU1 skipped");
    assert(cpus[1].Writes == 0);

    Reset(2);
    cpus[1].RejectWrite = 1;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 rolled back / CPU1 verify fail");
    assert(cpus[0].Limits[0] == UINT64_C(0x1212121212121212));
    assert(cpus[0].Limits[2] == UINT64_C(0x40000000FFFF1414));

    Reset(5);
    Boot(1);
    ExpectActivation("Activate TurboBoost: more than four CPU sockets");
    for (size_t index = 0; index < 5; ++index) assert(cpus[index].Writes == 0);

    /* The AMI ABI requires low memory, regardless of the test executable's image base. */
    for (uintptr_t address = 0x10000000; nvs == NULL && address < 0x20000000; address += 0x100000) {
#ifdef _WIN32
        nvs = VirtualAlloc((void *)address, sizeof(*nvs), MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
#else
        void *memory = mmap((void *)address, sizeof(*nvs), PROT_READ | PROT_WRITE,
                            MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
        if (memory != MAP_FAILED) nvs = memory;
#endif
    }
    assert(nvs != NULL);
    SetupF8dS3();
    mUvConfig.Count = 2;
    mUvConfig.Entries[0] = (UV_ENTRY){0, {-60,-60}, 0};
    mUvConfig.Entries[1] = (UV_ENTRY){1, {-60,-60}, 0};
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 x34 / CPU1 x35");
    assert(strcmp(output[6], "S3: configured") == 0);
    assert(strcmp(output[7], "Undervolt: -60/-60") == 0);
    for (size_t i = 0; i < 2; ++i) assert(cpus[i].Uv[0] == UvEncode(-60) && cpus[i].Uv[1] == UvEncode(-60));
    mUvConfig.Count = 0;

    /* The summary names the socket that failed the pre-check, not an earlier ready one. */
    Reset(2);
    mUvConfig.Count = 2;
    mUvConfig.Entries[0] = (UV_ENTRY){0, {-20,-20}, 0};
    mUvConfig.Entries[1] = (UV_ENTRY){1, {-20,-20}, 0};
    cpus[1].Mailbox = MAILBOX_BUSY;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 skipped / CPU1 mailbox busy");
    assert(strcmp(output[7], "Undervolt: failed; CPU1 mailbox busy") == 0);
    mUvConfig.Count = 0;

    /* A failed rollback on CPU0 leaves the original failure on CPU1 visible. */
    SetupF8dS3();
    mUvConfig.Count = 2;
    mUvConfig.Entries[0] = (UV_ENTRY){0, {-30,-30}, 0};
    mUvConfig.Entries[1] = (UV_ENTRY){1, {-30,-30}, 0};
    cpus[0].RejectUvZero = 1;
    cpus[1].RejectUv = 1;
    Boot(1);
    ExpectActivation("Activate TurboBoost: CPU0 rollback err after x34 / CPU1 UV verify failed");
    assert(strcmp(output[6], "S3: socket setup") == 0);
    assert(strcmp(output[7], "Undervolt: failed; CPU1 UV verify failed") == 0);
    mUvConfig.Count = 0;
    SetupNativeS3();
    Boot(1);
    assert(mS3Status == S3Configured && strcmp(output[5], "Activate TurboBoost: CPU0 x34 / CPU1 x35") == 0 && strcmp(output[6], "S3: configured") == 0);
    for (size_t i = 0; i < total; ++i) {
        TEST_CPU *cpu = &cpus[processors[total - 1 - i].Package];
        assert(cpu->Writes == 3 && nvs->Post[i].BeforeReset == 1);
        assert(nvs->Entries[i][0].Index == MSR_FLEX_RATIO && nvs->Entries[i][0].Value == 3);
        if (i < 2) {
            assert(nvs->Post[i].Length == 2 && nvs->Entries[i][1].Index == 0xE2 && nvs->Entries[i][1].Value == 2);
            continue;
        }
        assert(nvs->Post[i].Length == 8 && nvs->Post[i].BeforeReset == 1);
        assert(nvs->Entries[i][5].Index == 0xE2 && nvs->Entries[i][5].Value == 2);
        assert(nvs->Entries[i][6].Index == MSR_UNCORE_RATIO_LIMIT);
        assert(nvs->Entries[i][7].Index == MSR_FLEX_RATIO && (nvs->Entries[i][7].Value & OC_LOCK) != 0);
        assert(nvs->Entries[i][1].Index == MSR_TURBO_RATIO_LIMIT + 2 &&
            nvs->Entries[i][1].Value == (cpu->Limits[2] & ~USE_RATIO_OVERRIDE));
        for (size_t j = 0; j < 3; ++j) {
            assert(nvs->Entries[i][j + 2].Index == MSR_TURBO_RATIO_LIMIT + j);
            assert(nvs->Entries[i][j + 2].Value == cpu->Limits[j]);
        }
    }

    TestDualSocketS3Replay(1, 1, 0);
    TestDualSocketS3Replay(0, 1, 0);
    TestDualSocketS3Replay(1, 0, 0);
    TestDualSocketS3Replay(0, 0, 0);
    TestDualSocketS3Replay(0, 0, 1);
    TestDualSocketS3Rollback();
    TestEmptyS3Tables(0, 0);
    TestEmptyS3Tables(1, 0);
    TestEmptyS3Tables(0, 1);
    TestSharedS3Selectors(0);
    TestSharedS3Selectors(1);
    TestBootVoltageAndS3Ratios();
    TestCommonImageOffsets();
    TestFullS3Table();
    TestSignedOffsets();
    TestDiagnosticQr();
    TestDiagnosticPublication();
    TestPowerLimitEncoding();
    TestRaplS3Record();
    TestS3PowerSpace();
    TestExistingRapl();
    TestSetupSa();
    TestPreserveSa();

    /* Bug FIVR locks during the S3 pass; ReadyToBoot must not re-probe and report check failed. */
    SetupNativeS3();
    mUvConfig.Reserved[0] = 1;
    mUvConfig.Reserved[1] = 0x74D;
    Boot(1);
    assert(mS3Status == S3Configured && strcmp(output[6], "S3: configured") == 0);
    assert(mTestPostCode == 0xAA);
    mUvConfig.Reserved[0] = mUvConfig.Reserved[1] = 0;

    /* The same image supports each token and skips a candidate of the wrong type. */
    SetupNativeS3();
    pcdDataToken = 0x1B;
    Boot(1);
    assert(mS3Status == S3Configured);
    SetupNativeS3();
    pcdDataToken = 0x11;
    pcdWrongWidthToken = 0x1C;
    Boot(1);
    assert(mS3Status == S3Configured);
    pcdWrongWidthToken = 0;
    pcdDataToken = 0;

    SetupNativeS3();
    pcdSecondAddress = nvsAddress;
    Boot(1);
    assert(mS3Status == S3Configured);

    SetupNativeS3();
    pcdSecondAddress = (uintptr_t)&nvs->OtherData;
    Boot(1);
    assert(mS3Status == S3Configured);

    SetupNativeS3();
    nvs->OtherData = nvs->Data;
    TEST_NVS originalTables = *nvs;
    Boot(1);
    assert(mS3Status == S3Ambiguous && allocatedPages == 0);
    assert(mTestPostCode == 0);
    assert(memcmp(&originalTables, nvs, sizeof(*nvs)) == 0);
    assert(strcmp(output[5], "Activate TurboBoost: CPU0 x34 / CPU1 x35") == 0);
    assert(strcmp(output[6], "S3: multiple CPU tables") == 0);
    pcdSecondAddress = 0;

    SetupNativeS3();
    for (size_t i = 0; i < total; ++i) {
        if (i != 0) DeleteS3Records(&nvs->Post[i], 1, 3);
        nvs->Post[i].AllocatedSize = 5 * sizeof(S3_MSR_ENTRY);
    }
    Boot(1);
    assert(mS3Status == S3Configured);
    for (size_t i = 0; i < total; ++i) {
        const S3_MSR_ENTRY *entries = nvs->Post[i].Entries;
        assert(nvs->Post[i].Length == (i < 2 ? 2 : 7));
        assert(entries[1].Index == 0xE2 && entries[1].Value == 2);
        if (i < 2) continue;
        const TEST_CPU *cpu = &cpus[processors[total - 1 - i].Package];
        assert(entries[2].Index == MSR_TURBO_RATIO_LIMIT + 2 && entries[2].Value == (cpu->Limits[2] & ~USE_RATIO_OVERRIDE));
        assert(entries[3].Index == MSR_TURBO_RATIO_LIMIT && entries[3].Value == cpu->Limits[0]);
        assert(entries[4].Index == MSR_TURBO_RATIO_LIMIT + 2 && entries[4].Value == cpu->Limits[2]);
        assert(nvs->Post[i].AllocatedSize == PageSize);
        assert(entries[5].Index == MSR_UNCORE_RATIO_LIMIT && entries[5].Value == cpu->Uncore);
        assert(entries[6].Index == MSR_FLEX_RATIO && (entries[6].Value & OC_LOCK) != 0);
    }

    SetupNativeS3();
    DeleteS3Records(&nvs->Post[0], 2, 1);
    DeleteS3Records(&nvs->Post[2], 5, 1);
    DeleteS3Records(&nvs->Post[2], 1, 3);
    Boot(1);
    assert(mS3Status == S3Configured);
    assert(nvs->Post[0].Length == 2 && nvs->Post[2].Length == 7);
    assert(nvs->Entries[2][0].Index == MSR_FLEX_RATIO && nvs->Entries[2][0].Value == 3);
    assert(nvs->Entries[2][1].Index == 0xE2 && nvs->Entries[2][1].Value == 2);
    assert(nvs->Entries[2][2].Index == MSR_TURBO_RATIO_LIMIT + 2);
    assert(nvs->Entries[2][3].Index == MSR_TURBO_RATIO_LIMIT);
    assert(nvs->Entries[2][4].Index == MSR_TURBO_RATIO_LIMIT + 2);
    assert(nvs->Entries[2][4].Value == cpus[processors[total - 1 - 2].Package].Limits[2]);
    assert(nvs->Entries[2][6].Index == MSR_FLEX_RATIO && (nvs->Entries[2][6].Value & OC_LOCK) != 0);

    static const S3_STATUS failures[] = {S3DataRange, S3TableRange, S3Apic, S3SocketSetup, S3SocketSetup,
        S3RowFormat, S3TableRange, S3TableRange, S3Allocation, S3Capacity};
    for (size_t failure = 0; failure < sizeof(failures) / sizeof(failures[0]); ++failure) {
        SetupNativeS3();
        if (failure == 0) nvsAddress = 0x1000;
        if (failure == 1) nvs->Post[1].AllocatedSize = 5 * sizeof(S3_MSR_ENTRY);
        if (failure == 2) nvs->Post[1].ApicId = nvs->Post[0].ApicId;
        if (failure == 3) cpus[1].Microcode = 0x43;
        if (failure == 4) cpus[1].RejectWrite = 1;
        if (failure == 5) nvs->Entries[0][2].Width = 1;
        if (failure == 6) nvs->Pre[0] = (S3_REGISTER_TABLE){.Length = 1, .AllocatedSize = sizeof(S3_MSR_ENTRY),
            .Entries = &nvs->Post[3].Entries[1]};
        if (failure == 7) nvs->Pre[0] = (S3_REGISTER_TABLE){.Length = 1, .AllocatedSize = sizeof(S3_MSR_ENTRY),
            .Entries = (S3_MSR_ENTRY *)&nvs->Post[3]};
        if (failure == 8) {
            /* The full tables require a page and allocation fails. */
            DeleteS3Records(&nvs->Post[2], 1, 3);
            nvs->Post[0].AllocatedSize = nvs->Post[0].Length * sizeof(S3_MSR_ENTRY);
            nvs->Post[2].AllocatedSize = nvs->Post[2].Length * sizeof(S3_MSR_ENTRY);
            failPageAt = 0;
        }
        if (failure == 9) {
            DeleteS3Records(&nvs->Post[0], 2, 1);
            DeleteS3Records(&nvs->Post[2], 5, 1);
            DeleteS3Records(&nvs->Post[2], 1, 3);
            /* Neither sibling has room in its table or in a replacement page. */
            for (size_t i = 0; i < F8dSockets; ++i) {
                S3_REGISTER_TABLE *table = &nvs->Post[i * 2];
                table->Entries = (void *)nvs->Pages[i];
                table->AllocatedSize = sizeof(nvs->Pages[i]);
                table->Length = table->AllocatedSize / sizeof(S3_MSR_ENTRY);
            }
        }
        uint8_t original[sizeof(*nvs)];
        memcpy(original, nvs, sizeof(*nvs));
        Boot(1);
        assert(mS3Status == failures[failure] && strstr(output[6], S3StatusText()) != NULL);
        assert(memcmp(original, nvs, sizeof(*nvs)) == 0);
        if (failure != 3 && failure != 4) assert(cpus[0].Writes == 3 && cpus[1].Writes == 3);
    }
    // A diagnostic variable failure must not turn a successful socket setup into
    // a failure or free pages already referenced by the S3 register tables.
    SetupNativeS3();
    DeleteS3Records(&nvs->Post[2], 1, 3);
    nvs->Post[0].AllocatedSize = nvs->Post[0].Length * sizeof(S3_MSR_ENTRY);
    nvs->Post[2].AllocatedSize = nvs->Post[2].Length * sizeof(S3_MSR_ENTRY);
    useVariables = 1;
    rejectDiagWrite = 1;
    Boot(1);
    assert(mS3Status == S3Configured && strstr(output[6], "configured") != NULL);
    assert(allocatedPages > 0 && freedPages == 0 && diagArmed == 0);
    assert(nvs->Post[2].Entries == (void *)nvs->Pages[0]);
    SetupNativeS3();
    skipEndOfDxe = 1;
    Boot(1);
    assert(strcmp(output[5], "Activate TurboBoost: CPU0 x34 / CPU1 x35") == 0 && strcmp(output[6], "S3: EndOfDxe not seen") == 0);

    SetupNativeS3();
    rejectEndOfDxe = 1;
    Boot(1);
    assert(strcmp(output[5], "Activate TurboBoost: CPU0 x34 / CPU1 x35") == 0 && strcmp(output[6], "S3: event error") == 0);
    TestFailureSummary();
    TestBadgeColors();
    TestSetup();
    TestFirstBootUsesSavedPerSocketOffsets();
    TestFirstBootOverridesCommonImageOffsetsOnTwoSockets();
    TestPartialSetupSaveNormalizesNvramRecord();
    TestUndervoltQuestionsFlagResetRequired();
    TestSetupVccinDisplay();
    TestFivrFailureSurvivesUvApply();
    TestHiiForms();
    TestHiiPolicy();
    TestMaximumThreadsWithSparseApicIds();
#ifdef _WIN32
    assert(VirtualFree(nvs, 0, MEM_RELEASE));
#else
    assert(munmap(nvs, sizeof(*nvs)) == 0);
#endif
    return 0;
}
