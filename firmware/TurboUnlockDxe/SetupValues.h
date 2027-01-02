#ifndef TURBO_UNLOCK_SETUP_VALUES_H
#define TURBO_UNLOCK_SETUP_VALUES_H

#include "SetupProtocol.h"
#define SETUP_SOCKET_LIMIT 4
#define SETUP_ATTRIBUTES (EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS)
/* Maximum magnitude for profile offsets and positive Setup reductions. */
#define SETUP_CORE_LIMIT 120
#define SETUP_CACHE_LIMIT 150
#define SETUP_SA_LIMIT 60
#define SETUP_POWER_LIMIT 4095
#define SETUP_TAU_LIMIT 127
#define SETUP_ICC_LIMIT 8191
#define SETUP_V1_SIZE 36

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
    /* RAPL package limits in watts, little-endian; zero leaves the register unchanged. */
    uint8_t LongLimit[2];
    uint8_t ShortLimit[2];
    uint8_t Tau;
    uint8_t BugFivr; /* 0 follows the image profile, 1 requests the Setup VCCIN override */
    uint8_t PowerMask; /* bit0 enforces PL1, bit1 enforces PL2; 0 keeps both enabled */
    uint8_t Vccin[2]; /* SVID setpoint in 1/1024 V, little-endian; 0 = not configured */
    uint8_t IccMax[2]; /* package current limit in 1/4 A, little-endian; 0 = unchanged */
    uint8_t C1e; /* 0 = unchanged, 1 = enable, 2 = disable */
    uint8_t PowerCtlPolicy; /* 0 = unchanged, 1 = clear PERF_P_LIMIT/EET/P-P switch/PkgCState latency */
    uint8_t Epb; /* 0 = unchanged, 1..16 sets EPB 0..15 */
    uint8_t Workload; /* 0 = unchanged, 1..8 sets 0xA01[2:0] to 0..7 */
    uint8_t TStates; /* 0 = unchanged, 1 = disable, 2 = enable */
    uint8_t PowerTechnology; /* 0 = unchanged, 1 = Disable, 2 = Energy Efficient, 3 = Custom */
    uint8_t PerfPLimit; /* 0 = unchanged, 1 = disable, 2 = enable */
    uint8_t FivrEfficiency; /* 0 = unchanged, 1 = disable; applied only when FIVR Faults is enabled */
} SETUP_SETTINGS;

_Static_assert(sizeof(SETUP_VALUES) == 15 && offsetof(SETUP_SETTINGS, PackageIds) == 20 &&
    offsetof(SETUP_SETTINGS, LongLimit) == SETUP_V1_SIZE && sizeof(SETUP_SETTINGS) == 56,
    "Setup variable layout");

static const EFI_GUID mSetupGuid = SETUP_GUID;
static const CHAR16 mSetupName[] = {'T','u','r','b','o','S','e','t','t','i','n','g','s',0};

/* The driver defaults match the Setup form's standard options: the policies
 * are always written with concrete values, never left "unchanged". */
#define SETUP_TSTATES_DEFAULT 1        /* Disabled: no ACPI T-state throttling */
#define SETUP_POWER_TECHNOLOGY_DEFAULT 3 /* Custom */
#define SETUP_PERF_P_LIMIT_DEFAULT 1    /* Disabled: no internal performance P-limit */
#define SETUP_FIVR_EFFICIENCY_DEFAULT 1 /* Disabled: steady FIVR output for undervolt */

/* Policies prepared by the application and carried by the driver image itself.
 * Setup values, when set, take precedence over these. */
typedef struct {
    char Signature[16];
    uint8_t TStates;        /* 0 = unchanged, 1 = disable, 2 = enable */
    uint8_t PowerTechnology; /* 0 = unchanged, 1 = Disable, 2 = Energy Efficient, 3 = Custom */
} TURBO_POLICY;
#ifdef TURBO_UNLOCK_TEST
static volatile TURBO_POLICY mTurboPolicy = {"SLIMRG_POLICY01", 0, 0};
#else
static const volatile TURBO_POLICY mTurboPolicy = {"SLIMRG_POLICY01", 0, 0};
#endif
_Static_assert(sizeof(TURBO_POLICY) == 18, "Turbo policy layout");
static const SETUP_SETTINGS mSetupDefaults = {.Version = 2, .Values = {.Enabled = 1, .Pause = 10}, .PowerCtlPolicy = 1, .Epb = 1,
    .Workload = 3 /* 8-bit workload field: 3 = hardware hint 2, I/O sensitive */,
    .C1e = 2 /* disable, as the performance mod does */,
    .TStates = SETUP_TSTATES_DEFAULT, .PowerTechnology = SETUP_POWER_TECHNOLOGY_DEFAULT,
    .PerfPLimit = SETUP_PERF_P_LIMIT_DEFAULT, .FivrEfficiency = SETUP_FIVR_EFFICIENCY_DEFAULT};

static uint16_t SetupWord(const uint8_t word[2])
{
    return (uint16_t)(word[0] | (uint16_t)word[1] << 8);
}

typedef struct {
    char Signature[16];
    uint16_t LongWatts, ShortWatts;
} IMAGE_POWER_LIMITS;
#ifdef TURBO_UNLOCK_TEST
static volatile IMAGE_POWER_LIMITS mImagePowerLimits = {"SLIMRG_PWR_DEF1", 0, 0};
#else
static const volatile IMAGE_POWER_LIMITS mImagePowerLimits = {"SLIMRG_PWR_DEF1", 0, 0};
#endif
_Static_assert(sizeof(IMAGE_POWER_LIMITS) == 20, "Image power limits layout");

static void ResolvePowerLimits(const SETUP_SETTINGS *settings, uint32_t defaultPl1, uint32_t defaultPl2,
    uint32_t *pl1, uint32_t *pl2)
{
    *pl1 = SetupWord(settings->LongLimit);
    *pl2 = SetupWord(settings->ShortLimit);
    if (*pl1 != 0 && *pl2 != 0) return;
    uint32_t imagePl1 = mImagePowerLimits.LongWatts;
    uint32_t imagePl2 = mImagePowerLimits.ShortWatts;
    int valid = imagePl1 != 0 && imagePl1 <= imagePl2 && imagePl2 <= SETUP_POWER_LIMIT;
    *pl1 = valid ? imagePl1 : defaultPl1;
    *pl2 = valid ? imagePl2 : defaultPl2;
}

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

static int SetupPowerValid(const SETUP_SETTINGS *settings)
{
    uint16_t longLimit = SetupWord(settings->LongLimit);
    uint16_t shortLimit = SetupWord(settings->ShortLimit);
    if (settings->Tau > SETUP_TAU_LIMIT || longLimit > SETUP_POWER_LIMIT || shortLimit > SETUP_POWER_LIMIT ||
        settings->BugFivr > 1 || settings->PowerMask > 3 || SetupWord(settings->IccMax) > SETUP_ICC_LIMIT ||
        settings->C1e > 2 || settings->PowerCtlPolicy > 1 || settings->Epb > 16 || settings->Workload > 8 ||
        settings->TStates > 2 || settings->PowerTechnology > 3 || settings->PerfPLimit > 2 ||
        settings->FivrEfficiency > 1)
        return 0;
    if ((longLimit == 0) != (shortLimit == 0)) return 0;
    return longLimit == 0 || longLimit <= shortLimit;
}

static int SetupSettingsValid(const SETUP_SETTINGS *settings, size_t size, uint32_t attributes)
{
    // Older drivers wrote shorter records (v1 36 bytes, then 44..52). Keep
    // reading them: the missing trailing fields are zero and take the defaults.
    if (size < SETUP_V1_SIZE || size > sizeof(*settings) || attributes != SETUP_ATTRIBUTES ||
        settings->Version != (size == SETUP_V1_SIZE ? 1 : 2) ||
        settings->Count > SETUP_SOCKET_LIMIT ||
        (settings->Values.Undervolt == UvPerSocket) != (settings->Count != 0) ||
        !SetupValuesValid(&settings->Values) || !SetupPowerValid(settings) ||
        (settings->Reserved[0] | settings->Reserved[1] | settings->Reserved[2])) return 0;
    for (size_t i = 0; i < settings->Count; ++i)
        for (size_t j = 0; j < i; ++j)
            if (settings->PackageIds[i] == settings->PackageIds[j]) return 0;
    return 1;
}

#endif
