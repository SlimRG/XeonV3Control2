#include "Uefi.h"
#include "SetupProtocol.h"

typedef struct FORM_BROWSER FORM_BROWSER;
struct FORM_BROWSER {
    EFI_STATUS (EFIAPI *SendForm)(FORM_BROWSER *, void **, size_t, const EFI_GUID *,
        uint16_t, const void *, size_t *);
};

static const EFI_GUID mSetupProtocolGuid = SETUP_GUID;
static const EFI_GUID mFormBrowserGuid = {0xB9D4C360, 0xBCFB, 0x4F9B, {0x92, 0x98, 0x53, 0xC1, 0x36, 0x98, 0x22, 0x58}};

static EFI_STATUS Report(EFI_SYSTEM_TABLE *system, const CHAR16 *message, EFI_STATUS status)
{
    if (system->ConOut != NULL && system->ConOut->OutputString != NULL)
        system->ConOut->OutputString(system->ConOut, message);
    return status;
}

EFI_STATUS EFIAPI TurboUnlockSetupEntry(EFI_HANDLE image, EFI_SYSTEM_TABLE *system)
{
    (void)image;
    if (system == NULL || system->BootServices == NULL || system->BootServices->LocateProtocol == NULL)
        return EFI_INVALID_PARAMETER;
    EFI_BOOT_SERVICES *boot = system->BootServices;
    void *interface = NULL;
    EFI_STATUS status = boot->LocateProtocol(&mSetupProtocolGuid, NULL, &interface);
    if (EFI_ERROR(status) || interface == NULL || *(void **)interface == NULL)
        return Report(system, L"TurboBoost Unlock settings are unavailable.\r\n", EFI_NOT_FOUND);
    void *form = *(void **)interface;

    interface = NULL;
    status = boot->LocateProtocol(&mFormBrowserGuid, NULL, &interface);
    FORM_BROWSER *browser = interface;
    if (EFI_ERROR(status) || browser == NULL || browser->SendForm == NULL)
        return Report(system, L"The firmware does not provide a UEFI Forms Browser.\r\n", EFI_UNSUPPORTED);
    size_t request = 0;
    status = browser->SendForm(browser, &form, 1, &mSetupProtocolGuid, SETUP_FORM_ID, NULL, &request);
    if (EFI_ERROR(status)) return Report(system, L"Could not open TurboBoost Unlock settings.\r\n", status);
    return status;
}
