// Diagnostic DXE driver: records the sequence of POST codes written to port
// 0x80 into an NVRAM variable, so the boot or S3 resume sequence can be read
// from Windows. Debugging aid only; it is not part of the application.
#include "../TurboUnlockDxe/Uefi.h"

#define TIMER_PERIODIC 1
#define TIMER_CANCEL 0
#define SAMPLE_INTERVAL UINT64_C(1000) // 100 us in 100 ns units
#define POST_LOG_ENTRIES 64
#define POST_LOG_SIGNATURE UINT32_C(0x314C4350) // "PCL1"
#define POST_LOG_ATTRIBUTES 7U // non-volatile | boot service | runtime access

typedef struct {
    uint32_t TscLow;
    uint8_t Code;
    uint8_t Reserved[3];
} POST_LOG_ENTRY;

typedef struct {
    uint32_t Signature, Count, Dropped;
    uint8_t Initial, Reserved[3];
    POST_LOG_ENTRY Entry[POST_LOG_ENTRIES];
} POST_LOG;

static const CHAR16 mName[] = L"PostCodeLog";
static const EFI_GUID mGuid =
    {0x6f2c9a51, 0x3d47, 0x4e8b, {0x9a, 0x10, 0x5c, 0x7e, 0x2d, 0x4b, 0x8f, 0x63}};
static const EFI_GUID ReadyToBootGuid =
    {0x7ce88fb3, 0x4bd7, 0x4679, {0x87, 0xa8, 0xa8, 0xd8, 0xde, 0xe5, 0x0d, 0x2b}};

static POST_LOG mLog = {.Signature = POST_LOG_SIGNATURE};
static EFI_EVENT mTimer;
static EFI_SYSTEM_TABLE *mSystem;
static uint8_t mLast;

#ifndef POST_LOG_TEST
static uint8_t ReadPostCode(void)
{
    uint8_t value;
    __asm__ volatile("inb %1, %0" : "=a"(value) : "Nd"((uint16_t)0x80));
    return value;
}

static uint32_t ReadTscLow(void)
{
    uint32_t low, high;
    __asm__ volatile("rdtsc" : "=a"(low), "=d"(high));
    return low;
}
#endif

static void EFIAPI Sample(EFI_EVENT event, void *context)
{
    (void)event;
    (void)context;
    uint8_t code = ReadPostCode();
    if (code == mLast) return;
    mLast = code;
    if (mLog.Count == POST_LOG_ENTRIES) {
        ++mLog.Dropped;
        return;
    }
    mLog.Entry[mLog.Count].TscLow = ReadTscLow();
    mLog.Entry[mLog.Count].Code = code;
    ++mLog.Count;
}

static void SaveLog(void)
{
    EFI_STATUS status = mSystem->RuntimeServices->SetVariable(
        mName, &mGuid, POST_LOG_ATTRIBUTES, sizeof(mLog), &mLog);
    if (!EFI_ERROR(status)) return;
    // Keep a minimal record so a failed final write is still visible from Windows.
    mLog.Count = 0;
    mLog.Dropped = (uint32_t)status;
    mSystem->RuntimeServices->SetVariable(mName, &mGuid, POST_LOG_ATTRIBUTES, 16 + sizeof(POST_LOG_ENTRY), &mLog);
}

static void EFIAPI OnReadyToBoot(EFI_EVENT event, void *context)
{
    EFI_BOOT_SERVICES *boot = context;
    boot->CloseEvent(event);
    Sample(NULL, NULL); // Record the code that is current when the timer stops.
    if (mTimer) boot->SetTimer(mTimer, TIMER_CANCEL, 0);
    if (mSystem->RuntimeServices) SaveLog();
}

// Address-taken callbacks keep the image relocatable, as the AMI FFS layout requires.
static EFI_EVENT_NOTIFY volatile mReadyCallback = OnReadyToBoot;
static EFI_EVENT_NOTIFY volatile mTimerCallback = Sample;

EFI_STATUS EFIAPI PostCodeLogEntry(EFI_HANDLE image, EFI_SYSTEM_TABLE *system)
{
    (void)image;
    if (!system || !system->BootServices || !system->RuntimeServices) return EFI_INVALID_PARAMETER;
    EFI_BOOT_SERVICES *boot = system->BootServices;
    if (!boot->CreateEventEx || !boot->SetTimer || !boot->CloseEvent) return EFI_UNSUPPORTED;
    mSystem = system;
    mLast = mLog.Initial = ReadPostCode();
    // A marker written immediately proves the driver ran even if the final write fails.
    if (system->RuntimeServices) SaveLog();
    EFI_EVENT ready;
    EFI_STATUS status = boot->CreateEventEx(
        EVT_NOTIFY_SIGNAL, TPL_CALLBACK, mReadyCallback, boot, &ReadyToBootGuid, &ready);
    if (EFI_ERROR(status)) return status;
    status = boot->CreateEventEx(EVT_TIMER, TPL_CALLBACK, mTimerCallback, NULL, NULL, &mTimer);
    if (EFI_ERROR(status)) return status;
    return boot->SetTimer(mTimer, TIMER_PERIODIC, SAMPLE_INTERVAL);
}
