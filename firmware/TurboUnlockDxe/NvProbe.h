#ifndef TURBO_UNLOCK_NV_PROBE_H
#define TURBO_UNLOCK_NV_PROBE_H

#include "Uefi.h"

static const EFI_GUID mPciIoGuid = {0x4CF5B200, 0x68B8, 0x4CA5, {0x9E, 0xEC, 0xB2, 0x3E, 0x3F, 0x50, 0x02, 0x9A}};

/* BAR0 offsets from nv-uefi-unlocker/loader/src/{sample,tx,tx_fwsec}.rs. */
#define NV_PMC_BOOT_0 UINT64_C(0x000000)
#define NV_FWSEC_RESULT UINT64_C(0x001438) /* PBUS scratch 0E, FRTS_ERR_CODE[31:16] */
#define NV_FB_SIZE_MIB UINT64_C(0x1183A4)
#define NV_LOCAL_MEMORY_RANGE UINT64_C(0x100CE0)
#define NV_GFW_BOOT   UINT64_C(0x118234)
#define NV_BSI_SCRATCH15 UINT64_C(0x1180FC)
#define NV_GSP_CPUCTL UINT64_C(0x110100)
#define NV_GFW_BOOT_COMPLETED UINT32_C(0xFF)
#define NV_GSP_STARTED UINT32_C(0x3)
#define NV_GSP_HALTED UINT32_C(0x10)
#define NV_MMU_PLM    UINT64_C(0x1FA7C8)
#define NV_WPR2_LO    UINT64_C(0x1FA824)
#define NV_WPR2_HI    UINT64_C(0x1FA828)
#define NV_FEAT_OVR0  UINT64_C(0x823800)
#define NV_FEAT_PLM   UINT64_C(0x823804)
#define NV_FEAT_OVR8  UINT64_C(0x823808)
#define NV_FEAT_READOUT1 UINT64_C(0x823818)
#define NV_FEAT_SS0   UINT64_C(0x82381C)
#define NV_FEAT_SS1   UINT64_C(0x823820)
#define NV_TU_FEAT_PLM UINT64_C(0x409650)
#define NV_TU_FEAT_SS0 UINT64_C(0x409664)
#define NV_TU_FEAT_SS1 UINT64_C(0x40966C)
#define NV_TU_FEAT_READOUT1 UINT64_C(0x409668)
#define NV_FEAT_PLM_READ_MASK UINT32_C(0x0F)
#define NV_FEAT_PLM_WRITE_MASK UINT32_C(0xF0)

typedef struct {
    uint32_t Value;
    int Available;
} NV_REGISTER;

typedef enum { NvUnknown = 0, NvTuring = 1 << 0, NvAmpere = 1 << 1, NvAda = 1 << 2 } NV_FAMILY;
typedef enum { NvPlmReadFailed, NvPlmOpen, NvPlmInaccessible, NvPlmLocked } NV_PLM_STATE;
typedef enum { NvWprReadFailed, NvWprInaccessible, NvWprEmpty, NvWprInvalid, NvWprUnverified, NvWprValid } NV_WPR_STATE;

typedef struct {
    uint16_t Device;
    const char *Family;
    int NotSelected;
    uint64_t Bar0;
    NV_REGISTER Pmc, Wpr2Lo, Wpr2Hi, MmuPlm;
    NV_REGISTER FwsecResult, GfwBoot, GspCpuctl, BsiScratch15, FeatPlm;
    NV_REGISTER FeatSs0, FeatSs1, FeatReadout1, FeatOvr0, FeatOvr8;
    NV_WPR_STATE WprState;
    uint64_t WprStart, WprEnd;
    NV_FAMILY Generation;
} NV_PROBE;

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

static const char *NvRegisterFailure(NV_REGISTER reg)
{
    if (!reg.Available) return "read failed";
    if (reg.Value == UINT32_MAX || (reg.Value >> 16) == 0xBADF) return "inaccessible";
    return NULL;
}

static int NvRegisterReadable(NV_REGISTER reg)
{
    return NvRegisterFailure(reg) == NULL;
}

static uint64_t NvFramebufferSize(EFI_PCI_IO_PROTOCOL *pci, NV_FAMILY family)
{
    NV_REGISTER fb = NvReadRegister(pci, NV_FB_SIZE_MIB);
    if (NvRegisterReadable(fb)) return fb.Value >= 256 ? (uint64_t)fb.Value << 20 : 0;
    if (family != NvTuring) return 0;

    /* Turing FB_SIZE_MIB may be gated. Decode usable FB as in reswin/rebar.rs. */
    NV_REGISTER lmr = NvReadRegister(pci, NV_LOCAL_MEMORY_RANGE);
    if (!NvRegisterReadable(lmr)) return 0;
    uint64_t bytes = (uint64_t)((lmr.Value >> 4) & 0x3F) << ((lmr.Value & 0xF) + 20);
    if (lmr.Value & (UINT32_C(1) << 30)) bytes = bytes / 16 * 15;
    uint64_t mib = bytes >> 20;
    return mib >= 256 && mib <= 65536 ? mib << 20 : 0;
}

static void NvCheckWpr(NV_PROBE *probe, uint64_t fbSize)
{
    if (!probe->Wpr2Lo.Available || !probe->Wpr2Hi.Available) {
        probe->WprState = NvWprReadFailed;
        return;
    }
    if (!NvRegisterReadable(probe->Wpr2Lo) || !NvRegisterReadable(probe->Wpr2Hi)) {
        probe->WprState = NvWprInaccessible;
        return;
    }
    /* claim_guards treats raw HI == 0 as cold, even when LO retains its
       reset value. There is no provisioned WPR2 window in that state. */
    if (probe->Wpr2Hi.Value == 0) {
        probe->WprState = NvWprEmpty;
        return;
    }
    probe->WprStart = (uint64_t)(probe->Wpr2Lo.Value >> 4) << 12;
    probe->WprEnd = (uint64_t)(probe->Wpr2Hi.Value >> 4) << 12;
    if (probe->WprStart == 0 || probe->WprEnd <= probe->WprStart ||
             (fbSize != 0 && probe->WprEnd >= fbSize)) probe->WprState = NvWprInvalid;
    else probe->WprState = fbSize != 0 ? NvWprValid : NvWprUnverified;
}

static const char *NvWprStatus(NV_WPR_STATE state)
{
    switch (state) {
        case NvWprReadFailed: return "read failed";
        case NvWprInaccessible: return "inaccessible";
        case NvWprEmpty: return "empty";
        case NvWprInvalid: return "invalid";
        case NvWprUnverified: return "size unknown";
        case NvWprValid: return "valid";
        default: return "unknown";
    }
}

static const char *NvFwsecStatus(const NV_PROBE *probe)
{
    /* A provisioned WPR2 alone does not prove FWSEC completion. The upstream
       post-fire gate requires HALT + zero FRTS_ERR_CODE; the Turing entry
       guard also accepts a POST-provisioned window with GFW done and GSP idle. */
    if (probe->WprState == NvWprReadFailed || probe->WprState == NvWprInaccessible)
        return NvWprStatus(probe->WprState);
    if (probe->WprState == NvWprInvalid) return "invalid";
    const char *failure = NvRegisterFailure(probe->FwsecResult);
    if (failure != NULL) return failure;
    if ((probe->FwsecResult.Value >> 16) != 0) return "error";
    failure = NvRegisterFailure(probe->GspCpuctl);
    if (failure != NULL) return failure;
    /* tx_fwsec verifies HALT (bit 4) after firing, independently of the
       START bits used by claim_guards to detect a live session. */
    if (probe->WprState == NvWprValid && (probe->GspCpuctl.Value & NV_GSP_HALTED)) return "secured";
    if (probe->GspCpuctl.Value & NV_GSP_STARTED) return "busy";
    if (probe->WprState == NvWprEmpty) return "unsecured";
    if (probe->WprState != NvWprValid) return "unknown";
    if (probe->Generation == NvTuring && NvRegisterReadable(probe->GfwBoot) &&
        probe->GfwBoot.Value == NV_GFW_BOOT_COMPLETED) return "secured";
    return "provisioned";
}

static NV_PLM_STATE NvClassifyFeatPlm(const NV_PROBE *probe)
{
    NV_REGISTER reg = probe->FeatPlm;
    if (!reg.Available) return NvPlmReadFailed;
    if ((reg.Value >> 16) == 0xBADF) return NvPlmInaccessible;
    /* Both stock 0xFFFFFF8F and open 0xFFFFFFFF grant all read levels.
       The write-permission nibble must also grant all levels. */
    const uint32_t mask = NV_FEAT_PLM_READ_MASK | NV_FEAT_PLM_WRITE_MASK;
    if ((reg.Value & mask) != mask) return NvPlmLocked;
    if (reg.Value != UINT32_MAX) return NvPlmOpen;

    /* A dead BAR window can return all ones. As in upstream claim_guards,
       a same-block response other than all ones (including BADF) proves
       the transaction reached the block. Preserve transport failures. */
    const NV_REGISTER neighbors[] = {probe->FeatSs0, probe->FeatSs1,
        probe->FeatReadout1, probe->FeatOvr0, probe->FeatOvr8};
    int available = 0;
    for (size_t i = 0; i < sizeof(neighbors) / sizeof(neighbors[0]); ++i) {
        if (!neighbors[i].Available) continue;
        available = 1;
        if (neighbors[i].Value != UINT32_MAX) return NvPlmOpen;
    }
    return available ? NvPlmInaccessible : NvPlmReadFailed;
}

static const char *NvFeatPlmStatus(const NV_PROBE *probe)
{
    switch (NvClassifyFeatPlm(probe)) {
        case NvPlmOpen: return "open";
        case NvPlmLocked: return "locked";
        case NvPlmInaccessible: return "inaccessible";
        default: return "read-failed";
    }
}

static const char *NvClaimStatus(const NV_PROBE *probe)
{
    /* tx.rs claim_guards: open FEAT PLM short-circuits the entry guard.
       A nonzero raw WPR2_HI means busy on GA10x/Ada; Turing can enter
       through the already-provisioned firmware window if GFW is done
       and neither GSP START bit is set. */
    NV_PLM_STATE plm = NvClassifyFeatPlm(probe);
    if (plm == NvPlmReadFailed) return "unknown";
    if (plm == NvPlmOpen) return "already unlocked";
    if (plm == NvPlmInaccessible && probe->FeatPlm.Value == UINT32_MAX) return "unknown";
    if (!NvRegisterReadable(probe->Wpr2Hi)) return "unknown";
    if (probe->Wpr2Hi.Value == 0) return "cold";
    if (probe->Generation != NvTuring) return "busy";
    /* BSI handoff[31:29] is logged by upstream, but its value is not gated. */
    if (!NvRegisterReadable(probe->Wpr2Lo) || !NvRegisterReadable(probe->GfwBoot) ||
        !NvRegisterReadable(probe->GspCpuctl) || !NvRegisterReadable(probe->BsiScratch15)) return "unknown";
    if ((probe->GspCpuctl.Value & NV_GSP_STARTED) || probe->GfwBoot.Value != NV_GFW_BOOT_COMPLETED) return "busy";
    return "firmware window";
}

static const char *NvMmuPlmStatus(NV_REGISTER reg)
{
    const char *failure = NvRegisterFailure(reg);
    if (failure != NULL) return failure;
    return (reg.Value & 1) ? "locked" : "unlocked";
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
        result.Generation = family;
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
            if (NvRegisterReadable(result.Pmc)) {
                result.FwsecResult = NvReadRegister(pci, NV_FWSEC_RESULT);
                result.GfwBoot = NvReadRegister(pci, NV_GFW_BOOT);
                result.GspCpuctl = NvReadRegister(pci, NV_GSP_CPUCTL);
                if (family == NvTuring && NvRegisterReadable(result.Wpr2Hi) && result.Wpr2Hi.Value != 0)
                    result.BsiScratch15 = NvReadRegister(pci, NV_BSI_SCRATCH15);
                NvCheckWpr(&result, NvFramebufferSize(pci, family));
                result.FeatSs0 = NvReadRegister(pci, family == NvTuring ? NV_TU_FEAT_SS0 : NV_FEAT_SS0);
                result.FeatSs1 = NvReadRegister(pci, family == NvTuring ? NV_TU_FEAT_SS1 : NV_FEAT_SS1);
                result.FeatReadout1 = NvReadRegister(pci, family == NvTuring ? NV_TU_FEAT_READOUT1 : NV_FEAT_READOUT1);
                result.FeatPlm = NvReadRegister(pci, family == NvTuring ? NV_TU_FEAT_PLM : NV_FEAT_PLM);
                if (family != NvTuring) {
                    result.FeatOvr0 = NvReadRegister(pci, NV_FEAT_OVR0);
                    result.FeatOvr8 = NvReadRegister(pci, NV_FEAT_OVR8);
                }
            }
        }
        break;
    }
    boot->FreePool(handles);
    return result;
}

#endif
