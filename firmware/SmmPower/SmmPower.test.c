#include <assert.h>
#include <stdint.h>
#include <string.h>

static uint64_t ReadMsr(uint32_t index);
static void WriteMsr(uint32_t index, uint64_t value);

#define SMM_POWER_TEST
#include "SmmPower.c"

static uint64_t msrStorage[0x700];
static size_t programmed;
static int registered;
static size_t registeredInput;

uint64_t ReadMsr(uint32_t index) { return msrStorage[index & 0x6FF]; }
void WriteMsr(uint32_t index, uint64_t value) { msrStorage[index & 0x6FF] = value; }

static EFI_STATUS EFIAPI Startup(const SMM_SYSTEM_TABLE *smm, SMM_AP_PROCEDURE procedure, size_t cpu,
    void *context, size_t timeout, size_t *status)
{
    (void)smm; (void)cpu; (void)context; (void)timeout;
    if (status) *status = 0;
    procedure(NULL);
    ++programmed;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI Register(const void *self, void *function, size_t *input, EFI_HANDLE *handle)
{
    (void)self; (void)function; (void)handle;
    registered = 1;
    registeredInput = *input;
    return EFI_SUCCESS;
}

static SMM_SW_DISPATCH2 mDispatch = {.Register = Register, .MaximumValue = 0xFF};

static EFI_STATUS EFIAPI Locate(const EFI_GUID *guid, void *registration, void **interface)
{
    assert(registration == NULL);
    if (memcmp(guid, &mSwDispatchGuid, sizeof(*guid)) != 0) return EFI_NOT_FOUND;
    *interface = &mDispatch;
    return EFI_SUCCESS;
}

int main(void)
{
    SMM_SYSTEM_TABLE smm = {0};
    smm.SmmStartupThisAp = Startup;
    smm.NumberOfCpus = 2;
    smm.SmmLocateProtocol = Locate;
    msrStorage[0x606] = 3; // 1/8 W power unit
    msrStorage[0x610] = ((uint64_t)(300 * 8) << 32) | (250 * 8);

    assert(SmmPowerEntry(NULL, &smm) == EFI_SUCCESS);
    assert(registered && registeredInput == TriggerSwSmi);
    assert(OnSoftwareSmi(NULL, NULL, NULL, NULL) == EFI_SUCCESS);
    assert(programmed == 2); // one program per CPU
    // The configured limits are kept; only the enable bits are forced.
    assert((msrStorage[0x610] & 0x7FFF) == 250 * 8);
    assert(((msrStorage[0x610] >> 32) & 0x7FFF) == 300 * 8);
    assert((msrStorage[0x610] & (UINT64_C(1) << 15)) != 0);
    assert((msrStorage[0x610] & (UINT64_C(1) << 47)) != 0);

    msrStorage[0x610] = UINT64_C(1) << 63; // locked: nothing changes
    assert(OnSoftwareSmi(NULL, NULL, NULL, NULL) == EFI_SUCCESS);
    assert(msrStorage[0x610] == UINT64_C(1) << 63);
    return 0;
}
