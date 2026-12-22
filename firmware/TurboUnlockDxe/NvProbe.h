#ifndef TURBO_UNLOCK_NV_PROBE_H
#define TURBO_UNLOCK_NV_PROBE_H

#include "Uefi.h"

static const EFI_GUID mPciIoGuid = {0x4CF5B200, 0x68B8, 0x4CA5, {0x9E, 0xEC, 0xB2, 0x3E, 0x3F, 0x50, 0x02, 0x9A}};

/* BAR0 offsets from nv-uefi-unlocker/loader/src/sample.rs. */
#define NV_PMC_BOOT_0 UINT64_C(0x000000)
#define NV_MMU_PLM    UINT64_C(0x1FA7C8)
#define NV_WPR2_LO    UINT64_C(0x1FA824)
#define NV_WPR2_HI    UINT64_C(0x1FA828)

typedef struct {
    uint32_t Value;
    int Available;
} NV_REGISTER;

typedef struct {
    uint16_t Device;
    const char *Family;
    int NotSelected;
    uint64_t Bar0;
    NV_REGISTER Pmc, Wpr2Lo, Wpr2Hi, MmuPlm;
} NV_PROBE;

typedef enum { NvUnknown = 0, NvTuring = 1 << 0, NvAmpere = 1 << 1, NvAda = 1 << 2 } NV_FAMILY;

static NV_FAMILY NvFamily(uint16_t device)
{
    /* Generation ranges from the reference loader's asset_family. */
    if ((device >= 0x1E02 && device <= 0x1FFF) || (device >= 0x2182 && device <= 0x21D1)) return NvTuring;
    if ((device >= 0x2200 && device <= 0x223F) || (device >= 0x2400 && device <= 0x25FF)) return NvAmpere;
    if (device >= 0x2600 && device <= 0x28FF) return NvAda;
    return NvUnknown;
}

static const char *NvFamilyName(NV_FAMILY family)
{
    switch (family) {
        case NvTuring: return "Turing";
        case NvAmpere: return "Ampere";
        case NvAda: return "Ada";
        default: return "Unknown";
    }
}

static uint64_t NvReadBar0(EFI_PCI_IO_PROTOCOL *pci)
{
    uint32_t low = 0, high = 0;
    if (pci->Pci.Read(pci, EfiPciIoWidthUint32, 0x10, 1, &low) != EFI_SUCCESS || (low & 1)) return 0;
    uint32_t type = low & 6;
    if (type == 4) {
        if (pci->Pci.Read(pci, EfiPciIoWidthUint32, 0x14, 1, &high) != EFI_SUCCESS) return 0;
    } else if (type != 0) return 0;
    return ((uint64_t)high << 32) | (low & UINT32_C(0xFFFFFFF0));
}

static NV_REGISTER NvReadRegister(EFI_PCI_IO_PROTOCOL *pci, uint64_t offset)
{
    NV_REGISTER reg = {0};
    reg.Available = pci->Mem.Read(pci, EfiPciIoWidthUint32, 0, offset, 1, &reg.Value) == EFI_SUCCESS;
    return reg;
}

/* Probe the first NVIDIA display function without changing PCI or GPU state. */
static NV_PROBE NvProbe(EFI_BOOT_SERVICES *boot, uint8_t gpuMask)
{
    NV_PROBE result = {0};
    if (boot->LocateHandleBuffer == NULL || boot->HandleProtocol == NULL || boot->FreePool == NULL) return result;
    size_t count = 0;
    EFI_HANDLE *handles = NULL;
    if (boot->LocateHandleBuffer(2 /* ByProtocol */, &mPciIoGuid, NULL, &count, &handles) != EFI_SUCCESS ||
        handles == NULL) return result;

    for (size_t i = 0; i < count; ++i) {
        void *interface = NULL;
        if (boot->HandleProtocol(handles[i], &mPciIoGuid, &interface) != EFI_SUCCESS || interface == NULL) continue;
        EFI_PCI_IO_PROTOCOL *pci = interface;
        if (pci->Pci.Read == NULL || pci->GetLocation == NULL) continue;
        uint32_t id = 0, classCode = 0;
        if (pci->Pci.Read(pci, EfiPciIoWidthUint32, 0, 1, &id) != EFI_SUCCESS || (uint16_t)id != 0x10DE) continue;
        if (pci->Pci.Read(pci, EfiPciIoWidthUint32, 8, 1, &classCode) != EFI_SUCCESS || (classCode >> 24) != 3) continue;
        size_t segment = 0, bus = 0, device = 0, function = SIZE_MAX;
        if (pci->GetLocation(pci, &segment, &bus, &device, &function) != EFI_SUCCESS || function != 0) continue;

        result.Device = (uint16_t)(id >> 16);
        NV_FAMILY family = NvFamily(result.Device);
        result.Family = NvFamilyName(family);
        result.NotSelected = gpuMask != 0 && (gpuMask & family) == 0;
        if (result.NotSelected) break;
        result.Bar0 = NvReadBar0(pci);
        uint16_t command = 0;
        if (family != NvUnknown && result.Bar0 != 0 && pci->Mem.Read != NULL &&
            pci->Pci.Read(pci, EfiPciIoWidthUint16, 4, 1, &command) == EFI_SUCCESS &&
            command != UINT16_MAX && (command & 2)) {
            result.Pmc = NvReadRegister(pci, NV_PMC_BOOT_0);
            result.Wpr2Lo = NvReadRegister(pci, NV_WPR2_LO);
            result.Wpr2Hi = NvReadRegister(pci, NV_WPR2_HI);
            result.MmuPlm = NvReadRegister(pci, NV_MMU_PLM);
        }
        break;
    }
    boot->FreePool(handles);
    return result;
}

#endif
