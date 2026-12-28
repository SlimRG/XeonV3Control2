#ifndef TURBO_PEI_SERVICES_H
#define TURBO_PEI_SERVICES_H

#include "../TurboUnlockDxe/FirmwareTypes.h"

// PI services table prefix and the two PPIs used by this IA32 PEIM.
typedef struct PEI_SERVICES PEI_SERVICES;
typedef struct PEI_MP PEI_MP;
typedef struct PEI_VARIABLES PEI_VARIABLES;
typedef const PEI_SERVICES **PEI;

struct PEI_SERVICES {
    EFI_TABLE_HEADER Header;
    void *InstallPpi, *ReinstallPpi;
    EFI_STATUS (EFIAPI *LocatePpi)(PEI, const EFI_GUID *, size_t, void **, void **);
    void *NotifyPpi;
    EFI_STATUS (EFIAPI *GetBootMode)(PEI, uint32_t *);
    void *SetBootMode;
    EFI_STATUS (EFIAPI *GetHobList)(PEI, void **);
};

struct PEI_MP {
    EFI_STATUS (EFIAPI *GetNumberOfProcessors)(PEI, PEI_MP *, size_t *, size_t *);
    EFI_STATUS (EFIAPI *GetProcessorInfo)(PEI, PEI_MP *, size_t, EFI_PROCESSOR_INFORMATION *);
    void *StartupAllAPs;
    EFI_STATUS (EFIAPI *StartupThisAP)(PEI, PEI_MP *, EFI_AP_PROCEDURE, size_t, size_t, void *);
    void *SwitchBSP, *EnableDisableAP;
    EFI_STATUS (EFIAPI *WhoAmI)(PEI, PEI_MP *, size_t *);
};

struct PEI_VARIABLES {
    EFI_STATUS (EFIAPI *GetVariable)(const PEI_VARIABLES *, const CHAR16 *, const EFI_GUID *,
                                    uint32_t *, size_t *, void *);
};

#define BOOT_ON_S3_RESUME 0x11U
static const EFI_GUID mVariablesGuid = {0x2AB86EF5, 0xECB5, 0x4134, {0xB5,0x56,0x38,0x54,0xCA,0x1F,0xE1,0xB4}};
static const EFI_GUID mMpGuid = {0xEE16160A, 0xE8BE, 0x47A6, {0x82,0x0A,0xC6,0x90,0x0D,0xB0,0x25,0x0A}};

#ifndef TURBO_UNLOCK_TEST
_Static_assert(sizeof(void *) == 4 && sizeof(EFI_STATUS) == 4, "IA32 only");
_Static_assert(offsetof(PEI_SERVICES, LocatePpi) == 32 && offsetof(PEI_SERVICES, GetBootMode) == 40 &&
               offsetof(PEI_SERVICES, GetHobList) == 48, "PI PEI Services ABI");
_Static_assert(offsetof(PEI_MP, StartupThisAP) == 12 && offsetof(PEI_MP, WhoAmI) == 24 &&
               offsetof(EFI_PROCESSOR_INFORMATION, Package) == 12, "PI MP Services PPI ABI");
#endif

#endif
