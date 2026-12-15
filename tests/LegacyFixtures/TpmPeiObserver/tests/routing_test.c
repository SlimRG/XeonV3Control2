#include <assert.h>
#include <stdio.h>
#include <string.h>
#include "../TpmPeiObserver.c"

static unsigned mode, calls, writes;
static UINT32 lgmrValue;

static unsigned DecodeRegister(UINT64 address)
{
    if ((address >> 32) != 0U) return (unsigned)(address >> 32);
    return (unsigned)address & 0xFFU;
}

static EFI_STATUS EFIAPI FakeRead(const EFI_PEI_SERVICES **services,
    const EFI_PEI_PCI_CFG2_PPI *pci, EFI_PEI_PCI_CFG_PPI_WIDTH width,
    UINT64 address, VOID *buffer)
{
    unsigned bus = (unsigned)(address >> 24) & 0xFFU;
    unsigned dev = (unsigned)(address >> 16) & 0xFFU;
    unsigned fun = (unsigned)(address >> 8) & 0xFFU;
    unsigned reg = DecodeRegister(address);
    (void)services;
    (void)pci;
    assert(width == EfiPeiPciCfgWidthUint32);
    ++calls;

    if (bus == 0U && dev == 5U && fun == 0U && reg == 0U) {
        if (mode == 1U) return EFI_NOT_READY;
        *(UINT32*)buffer = mode == 2U ? 0xFFFFFFFFU : 0x2F288086U;
        return EFI_SUCCESS;
    }
    if (bus == 0U && dev == 5U && fun == 0U && reg == 0x108U) {
        if (mode == 3U) return EFI_NOT_READY;
        *(UINT32*)buffer = mode == 4U ? 0x00017E00U : 0x00017F00U;
        return EFI_SUCCESS;
    }
    if (bus == 0x7FU && dev == 15U && fun == 5U && reg == 0U) {
        if (mode == 5U) return EFI_NOT_READY;
        *(UINT32*)buffer = mode == 6U ? 0x12348086U : 0x2FFD8086U;
        return EFI_SUCCESS;
    }
    if (bus == 0x7FU && dev == 15U && fun == 5U && reg == 0xD0U) {
        if (mode == 7U) return EFI_NOT_READY;
        *(UINT32*)buffer = mode == 8U ? 0xFFFFFFFFU : mode == 9U ? 0U : 9U;
        return EFI_SUCCESS;
    }
    if (bus == 0U && dev == 31U && fun == 0U && reg == 0U) {
        *(UINT32*)buffer = 0x8D448086U;
        return EFI_SUCCESS;
    }
    if (bus == 0U && dev == 31U && fun == 0U && reg == 0x98U) {
        *(UINT32*)buffer = lgmrValue;
        return EFI_SUCCESS;
    }

    assert(!"unexpected PCI read");
    return EFI_NOT_READY;
}

static EFI_STATUS EFIAPI FakeWrite(const EFI_PEI_SERVICES **services,
    const EFI_PEI_PCI_CFG2_PPI *pci, EFI_PEI_PCI_CFG_PPI_WIDTH width,
    UINT64 address, VOID *buffer)
{
    unsigned bus = (unsigned)(address >> 24) & 0xFFU;
    unsigned dev = (unsigned)(address >> 16) & 0xFFU;
    unsigned fun = (unsigned)(address >> 8) & 0xFFU;
    unsigned reg = DecodeRegister(address);
    (void)services;
    (void)pci;
    assert(width == EfiPeiPciCfgWidthUint32);
    assert(bus == 0U && dev == 31U && fun == 0U && reg == 0x98U);
    ++writes;
    lgmrValue = *(UINT32*)buffer;
    return EFI_SUCCESS;
}

static unsigned char hobData[24U + 8U];
#define TRACE_HOB_BYTES ((24U + sizeof(PEI_TPM_TRACE_RECORD) + 7U) & ~7U)
static unsigned char captureHob[TRACE_HOB_BYTES];
static EFI_STATUS EFIAPI FakeHobs(const EFI_PEI_SERVICES **services, VOID **hobs)
{
    (void)services;
    *hobs = hobData;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI FakeCreateHob(const EFI_PEI_SERVICES **services, UINT16 type, UINT16 length, VOID **hob)
{
    (void)services;
    assert(type == EFI_HOB_TYPE_GUID_EXTENSION);
    assert(length == sizeof(captureHob));
    memset(captureHob, 0, sizeof(captureHob));
    *hob = captureHob;
    return EFI_SUCCESS;
}

int main(void)
{
    EFI_PEI_PCI_CFG2_PPI pci = {FakeRead, FakeWrite, 0, 0};
    PEI_TPM_TRACE_RECORD record;
    EFI_PEI_SERVICES services;
    const EFI_PEI_SERVICES *servicePointer = &services;
    EFI_HOB_GUID_TYPE *hob = (EFI_HOB_GUID_TYPE*)hobData;

    for (mode = 0U; mode <= 9U; ++mode) {
        memset(&record, 0, sizeof(record));
        calls = 0U;
        CapturePreLatchLt(0, &pci, &record);
        assert((record.XtpmSnapshotFlags & PRELATCH_ATTEMPTED) != 0U);
        assert(calls <= 4U);

        if (mode == 0U || mode == 9U) {
            assert(calls == 4U);
            assert((record.XtpmSnapshotFlags & PRELATCH_CPUBUSNO_VALID) != 0U);
            assert(((record.XtpmSnapshotFlags >> PRELATCH_UNCORE_BUS_SHIFT) & 0xFFU) == 0x7FU);
            assert((record.XtpmSnapshotFlags & PRELATCH_LT_CONTROL_READ) != 0U);
            assert(((record.XtpmSnapshotFlags >> PRELATCH_LT_CONTROL_SHIFT) & 0xFFU) == (mode == 9U ? 0U : 9U));
        } else {
            assert((record.XtpmSnapshotFlags & PRELATCH_LT_CONTROL_READ) == 0U);
        }
    }

    memset(&record, 0, sizeof(record));
    calls = 0U;
    pci.Segment = 1U;
    CapturePreLatchLt(0, &pci, &record);
    assert(calls == 0U);
    assert((record.XtpmSnapshotFlags & PRELATCH_ATTEMPTED) != 0U);
    pci.Segment = 0U;
    pci.Read = 0;
    CapturePreLatchLt(0, &pci, &record);
    CapturePreLatchLt(0, 0, &record);
    assert(calls == 0U);

    memset(&services, 0, sizeof(services));
    assert(NextSequence(&servicePointer) == 0U);
    services.GetHobList = FakeHobs;
    memset(hobData, 0, sizeof(hobData));
    hob->Header.HobType = 0xFFFFU;
    assert(NextSequence(&servicePointer) == 1U);
    hob->Header.HobType = EFI_HOB_TYPE_GUID_EXTENSION;
    hob->Header.HobLength = 24U;
    hob->Name = gTraceHobGuid;
    ((EFI_HOB_GENERIC_HEADER*)(hobData + 24U))->HobType = 0xFFFFU;
    assert(NextSequence(&servicePointer) == 2U);
    hob->Header.HobLength = 7U;
    assert(NextSequence(&servicePointer) == 0U);

    /* Stage 60 earliest callback keeps the bounded four-read LT probe and then
       touches only Wellsburg D31:F0 ID/LGMR for the exact fallback. */
    memset(&services, 0, sizeof(services));
    memset(hobData, 0, sizeof(hobData));
    ((EFI_HOB_GENERIC_HEADER*)hobData)->HobType = 0xFFFFU;
    services.GetHobList = FakeHobs;
    services.CreateHob = FakeCreateHob;
    servicePointer = &services;
    pci.Read = FakeRead;
    pci.Segment = 0U;
    mode = 0U;
    calls = 0U;
    writes = 0U;
    lgmrValue = 0U;
    {
        EFI_PEI_SERVICES *mutableServices = &services;
        PEI_TPM_TRACE_RECORD *captured;
        Capture(&mutableServices, STAGE_PCI_CFG2_READY, &pci);
        assert(calls == 7U);
        assert(writes == 1U);
        captured = (PEI_TPM_TRACE_RECORD*)(captureHob + sizeof(EFI_HOB_GUID_TYPE));
        assert(captured->Stage == STAGE_PCI_CFG2_READY);
        assert(captured->PciCfg2LocateStatus == EFI_SUCCESS);
        assert(captured->PciSegment == 0U);
        assert(captured->LpcReadStatusMask == 0U);
        assert(captured->LocalityReadableMask == 0U);
        assert(captured->PolicySnapshotBytes == 0U);
        assert((captured->XtpmSnapshotFlags & PRELATCH_LT_CONTROL_READ) != 0U);
        assert(((captured->XtpmSnapshotFlags >> PRELATCH_LT_CONTROL_SHIFT) & 0xFFU) == 0x09U);
        assert((captured->RouteFixFlags & ROUTE_FIX_WRITE_ISSUED) != 0U);
        assert((captured->RouteFixFlags & ROUTE_FIX_READBACK_OK) != 0U);
        assert(captured->RouteFixLgmrBefore == 0U);
        assert(captured->RouteFixLgmrAfter == TPM_LGMR_VALUE);
    }

    /* An already occupied generic memory range is a hard conflict: never overwrite it. */
    memset(&record, 0, sizeof(record));
    writes = 0U;
    lgmrValue = 0xFED50001U;
    ApplyLgmrFallback(&servicePointer, &pci, &record, 0);
    assert((record.RouteFixFlags & ROUTE_FIX_CONFLICT) != 0U);
    assert(writes == 0U);
    assert(lgmrValue == 0xFED50001U);

    /* Reserved LGMR bits are also a hard conflict. Never normalize/overwrite them. */
    memset(&record, 0, sizeof(record));
    writes = 0U;
    lgmrValue = 0x00000002U;
    ApplyLgmrFallback(&servicePointer, &pci, &record, 0);
    assert((record.RouteFixFlags & ROUTE_FIX_CONFLICT) != 0U);
    assert(writes == 0U);
    assert(lgmrValue == 0x00000002U);

    puts("PASS: Stage60 bounded LT probe + exact Wellsburg LGMR fallback with conflict guard");
    return 0;
}
