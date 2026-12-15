/*
 * SMM stage for the package power limit. The late S3 PEI dispatch triggers a
 * software SMI; this handler runs in SMM and programs MSR 0x610 on every CPU
 * through the SMST MP service, which is the only path that reaches the APs.
 * ABI: EDK2 PiSmmCis.h (EFI_SMM_SYSTEM_TABLE2 field order).
 */
#include "../TurboUnlockDxe/Uefi.h"

typedef struct SMM_SYSTEM_TABLE SMM_SYSTEM_TABLE;
typedef void (EFIAPI *SMM_AP_PROCEDURE)(void *);

#define SMM_STARTUP_THIS_AP_OFFSET 0x68
#define SMM_NUMBER_OF_CPUS_OFFSET 0x78
#define SMM_LOCATE_PROTOCOL_OFFSET 0xC8
#define SMM_SMI_HANDLER_REGISTER_OFFSET 0xD8

struct SMM_SYSTEM_TABLE {
    uint8_t BeforeStartup[SMM_STARTUP_THIS_AP_OFFSET];
    EFI_STATUS (EFIAPI *SmmStartupThisAp)(const SMM_SYSTEM_TABLE *, SMM_AP_PROCEDURE,
        size_t, void *, size_t, size_t *);
    uint8_t BeforeCount[SMM_NUMBER_OF_CPUS_OFFSET - SMM_STARTUP_THIS_AP_OFFSET - sizeof(void *)];
    size_t NumberOfCpus;
    uint8_t BeforeLocate[SMM_LOCATE_PROTOCOL_OFFSET - SMM_NUMBER_OF_CPUS_OFFSET - sizeof(size_t)];
    EFI_STATUS (EFIAPI *SmmLocateProtocol)(const EFI_GUID *, void *, void **);
    uint8_t BeforeRegister[SMM_SMI_HANDLER_REGISTER_OFFSET - SMM_LOCATE_PROTOCOL_OFFSET - sizeof(void *)];
    EFI_STATUS (EFIAPI *SmiHandlerRegister)(const SMM_SYSTEM_TABLE *, EFI_HANDLE *,
        const EFI_GUID *, void *, void *);
};

typedef struct {
    EFI_STATUS (EFIAPI *Register)(const void *, void *, size_t *, EFI_HANDLE *);
    size_t MaximumValue;
} SMM_SW_DISPATCH2;

static const EFI_GUID mSwDispatchGuid =
    {0x18A3C6DC, 0x5EEA, 0x48C8, {0xA1, 0xE1, 0xB9, 0x9B, 0x1D, 0x22, 0x3F, 0x3F}};
enum { TriggerSwSmi = 0x91 };

static const SMM_SYSTEM_TABLE *mSmm;

/* The host test provides ReadMsr/WriteMsr; the firmware uses inline asm. */
#ifndef SMM_POWER_TEST
static uint64_t ReadMsr(uint32_t index)
{
    uint32_t low, high;
    __asm__ volatile("rdmsr" : "=a"(low), "=d"(high) : "c"(index));
    return (uint64_t)high << 32 | low;
}

static void WriteMsr(uint32_t index, uint64_t value)
{
    uint32_t low = (uint32_t)value, high = (uint32_t)(value >> 32);
    __asm__ volatile("wrmsr" : : "a"(low), "d"(high), "c"(index));
}
#endif

static void EFIAPI ProgramPackage(void *argument)
{
    (void)argument;
    uint64_t limit = ReadMsr(0x610);
    if (limit & (UINT64_C(1) << 63)) return; /* Power Limit Lock */
    uint64_t flex = ReadMsr(0x194);
    if (flex & (UINT64_C(1) << 20)) WriteMsr(0x194, flex & ~(UINT64_C(1) << 20));
    uint32_t scale = 1U << (ReadMsr(0x606) & 0xF);
    uint64_t target = limit | (UINT64_C(1) << 15) | (UINT64_C(1) << 47);
    target = (target & ~UINT64_C(0x7FFF)) | ((uint32_t)200 * scale);
    target = (target & ~(UINT64_C(0x7FFF) << 32)) | ((uint64_t)((uint32_t)250 * scale) << 32);
    WriteMsr(0x610, target);
}

static EFI_STATUS EFIAPI OnSoftwareSmi(EFI_HANDLE handle, void *context, void *buffer, size_t *size)
{
    (void)handle; (void)context; (void)buffer; (void)size;
    for (size_t cpu = 0; cpu < mSmm->NumberOfCpus; ++cpu) {
        size_t status = 0;
        if (mSmm->SmmStartupThisAp(mSmm, ProgramPackage, cpu, NULL, 100000, &status) != EFI_SUCCESS)
            return EFI_DEVICE_ERROR;
    }
    return EFI_SUCCESS;
}

EFI_STATUS EFIAPI SmmPowerEntry(EFI_HANDLE image, SMM_SYSTEM_TABLE *smm)
{
    (void)image;
    if (smm == NULL) return EFI_INVALID_PARAMETER;
    mSmm = smm;
    SMM_SW_DISPATCH2 *dispatch = NULL;
    if (smm->SmmLocateProtocol(&mSwDispatchGuid, NULL, (void **)&dispatch) != EFI_SUCCESS ||
        dispatch == NULL || dispatch->Register == NULL) return EFI_UNSUPPORTED;
    size_t input = TriggerSwSmi;
    EFI_HANDLE handle = NULL;
    return dispatch->Register(dispatch, OnSoftwareSmi, &input, &handle);
}
