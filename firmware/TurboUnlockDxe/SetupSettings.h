#ifndef TURBO_UNLOCK_SETUP_SETTINGS_H
#define TURBO_UNLOCK_SETUP_SETTINGS_H

#include "SetupValues.h"
#define TURBO_UNLOCK_VERSION "0.52"
#define TURBO_UNLOCK_BANNER "TurboBoost Unlock v" TURBO_UNLOCK_VERSION " by SlimRG"

// Separate, versioned image defaults. Keep the existing NVRAM layout and precedence.
typedef struct {
    char Signature[16];
    uint8_t Display, Pause;
} BOOT_APPEARANCE;
static const volatile BOOT_APPEARANCE mImageAppearance = {"SLIMRG_DISPLAY1", DisplayFull, 10};
_Static_assert(sizeof(BOOT_APPEARANCE) == 18, "Boot appearance layout");
static SETUP_SETTINGS mSetupBoot;
static SETUP_SOURCE mSetupSource;
static int mSetupSocketMismatch;
static int mSetupBootRead;

static void SetupImageAppearance(SETUP_VALUES *values, uint8_t display, uint8_t pause)
{
    if (display <= DisplayCompact && ValidPause(pause)) {
        values->Display = display;
        values->Pause = pause;
    }
}

static SETUP_SOURCE SetupRead(EFI_RUNTIME_SERVICES *runtime, SETUP_SETTINGS *settings)
{
    *settings = mSetupDefaults;
    SetupImageAppearance(&settings->Values, mImageAppearance.Display, mImageAppearance.Pause);
    if (runtime == NULL || runtime->GetVariable == NULL) return SetupImage;
    SETUP_SETTINGS current = {0};
    size_t size = sizeof(current);
    uint32_t attributes = 0;
    EFI_STATUS status = runtime->GetVariable(mSetupName, &mSetupGuid, &attributes, &size, &current);
    if (status == EFI_NOT_FOUND) return SetupImage;
    if (status == EFI_SUCCESS && SetupSettingsValid(&current, size, attributes)) {
        *settings = current;
        return SetupNvram;
    }
    settings->Values.Enabled = 0;
    settings->Values.Undervolt = UvOff;
    return SetupInvalid;
}

static void SetupReadBoot(EFI_SYSTEM_TABLE *system)
{
    if (mSetupBootRead) return;
    mSetupSource = SetupRead(system->RuntimeServices, &mSetupBoot);
    mSetupSocketMismatch = 0;
    mSetupBootRead = 1;
}

#endif
