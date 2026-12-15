// Host test for the POST code logger: fakes the port, the TSC and the
// firmware tables, then checks the recorded sequence and the NVRAM write.
#include <assert.h>
#include <stdarg.h>
#include <stdint.h>
#include <string.h>

static uint8_t mPort = 0xFF;
static uint32_t mTicks = 0;
static uint8_t ReadPostCode(void) { return mPort; }
static uint32_t ReadTscLow(void) { return ++mTicks; }
#define POST_LOG_TEST
#include "PostCodeLog.c"

static EFI_EVENT mClosed;
static EFI_EVENT mStopped;
static uint32_t mStoppedType;
static const CHAR16 *mSavedName;
static const EFI_GUID *mSavedGuid;
static uint32_t mSavedAttributes;
static size_t mSavedSize;
static void *mSavedData;

static EFI_STATUS EFIAPI Close(EFI_EVENT event) { mClosed = event; return EFI_SUCCESS; }
static EFI_STATUS EFIAPI SetTimer(EFI_EVENT event, uint32_t type, uint64_t trigger)
{
    (void)trigger;
    mStopped = event;
    mStoppedType = type;
    return EFI_SUCCESS;
}
static EFI_STATUS EFIAPI SetVariable(const CHAR16 *name, const EFI_GUID *guid, uint32_t attributes,
    size_t size, const void *data)
{
    mSavedName = name;
    mSavedGuid = guid;
    mSavedAttributes = attributes;
    mSavedSize = size;
    mSavedData = (void *)data;
    return EFI_SUCCESS;
}

int main(void)
{
    EFI_BOOT_SERVICES boot = {.CloseEvent = Close, .SetTimer = SetTimer};
    EFI_RUNTIME_SERVICES runtime = {.SetVariable = SetVariable};
    EFI_SYSTEM_TABLE system = {.BootServices = &boot, .RuntimeServices = &runtime};
    mSystem = &system;
    mLast = 0;
    mPort = 0;
    Sample(NULL, NULL);
    assert(mLog.Count == 0); // Unchanged code is not recorded.
    mPort = 0x10;
    Sample(NULL, NULL);
    mPort = 0x10;
    Sample(NULL, NULL);
    mPort = 0x73;
    Sample(NULL, NULL);
    assert(mLog.Count == 2 && mLog.Entry[0].Code == 0x10 && mLog.Entry[1].Code == 0x73);
    assert(mLog.Entry[0].TscLow == 1 && mLog.Entry[1].TscLow == 2);

    for (int i = 0; i < POST_LOG_ENTRIES; ++i) {
        mPort = (uint8_t)(0x80 + i);
        Sample(NULL, NULL);
    }
    assert(mLog.Count == POST_LOG_ENTRIES && mLog.Dropped == 2); // Two of the 64 did not fit.
    mPort = 0x55;
    Sample(NULL, NULL);
    assert(mLog.Dropped == 3 && mLog.Count == POST_LOG_ENTRIES);

    mTimer = (EFI_EVENT)&mTimer;
    OnReadyToBoot((EFI_EVENT)&boot, &boot);
    assert(mClosed == (EFI_EVENT)&boot && mStopped == mTimer && mStoppedType == TIMER_CANCEL);
    assert(mSavedName == mName && mSavedGuid == &mGuid && mSavedAttributes == POST_LOG_ATTRIBUTES);
    assert(mSavedSize == sizeof(POST_LOG) && ((POST_LOG *)mSavedData)->Signature == POST_LOG_SIGNATURE);
    assert(((POST_LOG *)mSavedData)->Entry[0].Code == 0x10 && ((POST_LOG *)mSavedData)->Dropped == 3);
    return 0;
}
