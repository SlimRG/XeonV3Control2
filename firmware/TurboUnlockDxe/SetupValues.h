#ifndef TURBO_UNLOCK_SETUP_VALUES_H
#define TURBO_UNLOCK_SETUP_VALUES_H

#include "SetupProtocol.h"
#define SETUP_SOCKET_LIMIT 4
#define SETUP_ATTRIBUTES (EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS)
#define SETUP_CORE_LIMIT 120
#define SETUP_CACHE_LIMIT 150
#define SETUP_SA_LIMIT 60

enum { UvImage, UvOff, UvAll, UvPerSocket };
enum { DisplayFull, DisplayCompact };
typedef enum { SetupImage, SetupNvram, SetupInvalid } SETUP_SOURCE;

typedef struct {
    uint8_t Enabled, Undervolt, Display, Pause, Reserved;
    uint8_t All[2];
    uint8_t Socket[SETUP_SOCKET_LIMIT][2];
} SETUP_VALUES;

typedef struct {
    uint8_t Version, Count;
    SETUP_VALUES Values;
    uint8_t Reserved[3];
    uint32_t PackageIds[SETUP_SOCKET_LIMIT];
} SETUP_SETTINGS;

_Static_assert(sizeof(SETUP_VALUES) == 15 && offsetof(SETUP_SETTINGS, PackageIds) == 20 &&
    sizeof(SETUP_SETTINGS) == 36, "Setup variable layout");

static const EFI_GUID mSetupGuid = SETUP_GUID;
static const CHAR16 mSetupName[] = {'T','u','r','b','o','S','e','t','t','i','n','g','s',0};
static const SETUP_SETTINGS mSetupDefaults = {.Version = 1, .Values = {.Enabled = 1, .Pause = 10}};

static int ValidPause(uint8_t pause)
{
    return pause == 0 || pause == 2 || pause == 5 || pause == 10;
}

static int SetupValuesValid(const SETUP_VALUES *values)
{
    if (values->Enabled > 1 || values->Undervolt > UvPerSocket || values->Display > DisplayCompact ||
        values->Reserved > SETUP_SA_LIMIT || !ValidPause(values->Pause) ||
        values->All[0] > SETUP_CORE_LIMIT || values->All[1] > SETUP_CACHE_LIMIT) return 0;
    for (size_t i = 0; i < SETUP_SOCKET_LIMIT; ++i)
        if (values->Socket[i][0] > SETUP_CORE_LIMIT || values->Socket[i][1] > SETUP_CACHE_LIMIT) return 0;
    return 1;
}

static int SetupSettingsValid(const SETUP_SETTINGS *settings, size_t size, uint32_t attributes)
{
    if (size != sizeof(*settings) || attributes != SETUP_ATTRIBUTES ||
        settings->Version != mSetupDefaults.Version || settings->Count > SETUP_SOCKET_LIMIT ||
        (settings->Values.Undervolt == UvPerSocket) != (settings->Count != 0) ||
        !SetupValuesValid(&settings->Values) ||
        (settings->Reserved[0] | settings->Reserved[1] | settings->Reserved[2])) return 0;
    for (size_t i = 0; i < settings->Count; ++i)
        for (size_t j = 0; j < i; ++j)
            if (settings->PackageIds[i] == settings->PackageIds[j]) return 0;
    return 1;
}

#endif
