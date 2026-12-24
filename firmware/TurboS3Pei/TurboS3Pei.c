// Optional, execute-in-place IA32 PEIM. Do not replace the board's S3 resume handler.
#include "PeiServices.h"
#include "../TurboUnlockDxe/SetupValues.h"
#include "../TurboUnlockDxe/VoltageMailbox.h"
#include "../TurboUnlockDxe/S3Diag.h"

// Page magic lookup used when variable services are unavailable. Only whole
// pages are read, so the scan never touches anything outside the window.
static int HasMagic(const uint8_t *page)
{
    for (size_t i = 0; i < sizeof(S3_DIAG_MAGIC) - 1; ++i)
        if (page[i] != (uint8_t)S3_DIAG_MAGIC[i]) return 0;
    return 1;
}

typedef struct {
    uint16_t Type, Length;
    uint32_t Reserved;
} HOB_HEADER;

typedef struct {
    HOB_HEADER Header;
    uint32_t Version, BootMode;
    uint64_t MemoryTop, MemoryBottom, FreeMemoryTop, FreeMemoryBottom, EndOfHobList;
} HANDOFF_HOB;

#define HOB_LIST_FALLBACK_BYTES (16U * 1024U * 1024U)

typedef struct { const uint8_t *Cursor, *End; int Completed; } HOB_WALK;

typedef struct {
    HOB_HEADER Header;
    EFI_GUID Name;
    uint64_t Base, Length;
    uint32_t MemoryType, Reserved;
} MEMORY_HOB;

typedef struct {
    HOB_HEADER Header;
    EFI_GUID Owner;
    uint32_t ResourceType, ResourceAttribute;
    uint64_t PhysicalStart, ResourceLength;
} RESOURCE_HOB;

typedef struct {
    RESOURCE_HOB Base;
    uint64_t MemoryAttributes;
} RESOURCE_HOB2;

// EFI_RESOURCE_SYSTEM_MEMORY (PI 1.9); MMIO/IO/FW/reserved/unaccepted are not RAM.
static int IsRamResourceType(uint32_t type) { return type == 0; }

// PI 1.9 EFI_RESOURCE_ATTRIBUTE_*: present | initialized, readable and writable.
#define RESOURCE_ATTRIBUTE_USABLE 0x00000003U
#define RESOURCE_ATTRIBUTE_UNSAFE 0x00040180U /* READ_PROTECTED | WRITE_PROTECTED | READ_ONLY_PROTECTED */

// EFI_MEMORY_WP | EFI_MEMORY_RP | EFI_MEMORY_RO from descriptor2 MemoryAttributes.
#define RESOURCE_MEMORY_RESTRICTED (0x00001000ULL | 0x00002000ULL | 0x00020000ULL)

#define S3_DIAG_WINDOW_PAGES (S3_DIAG_FALLBACK_SIZE / S3_DIAG_PAGE_SIZE)
#define S3_DIAG_WINDOW_WORDS ((S3_DIAG_WINDOW_PAGES + 63U) / 64U)

// EFI_MEMORY_TYPE RAM classes reserved for the DXE runtime-diagnostics page.
static int IsDiagMemoryType(uint32_t type) { return type == 6 || type == 10; }

static int HobWalkInit(PEI services, HOB_WALK *walk)
{
    void *list = NULL;
    if (walk == NULL || (*services)->GetHobList == NULL ||
        (*services)->GetHobList(services, &list) != EFI_SUCCESS || list == NULL)
        return 0;
    const HOB_HEADER *first = list;
    if (first->Type != 0x0001 || first->Length < sizeof(HANDOFF_HOB) ||
        (first->Length & 7U) != 0) return 0;
    const HANDOFF_HOB *handoff = list;
    uint64_t start64 = (uint64_t)(uintptr_t)list;
    uint64_t end64 = handoff->EndOfHobList;
    if (end64 > (uint64_t)UINTPTR_MAX || end64 > handoff->MemoryTop ||
        start64 < handoff->MemoryBottom || handoff->MemoryTop < handoff->MemoryBottom ||
        handoff->FreeMemoryTop > handoff->MemoryTop ||
        handoff->FreeMemoryBottom > handoff->FreeMemoryTop ||
        handoff->FreeMemoryBottom < start64 + sizeof(HANDOFF_HOB) ||
        end64 > handoff->FreeMemoryBottom ||
        handoff->FreeMemoryBottom - end64 < sizeof(HOB_HEADER) ||
        end64 < start64 + sizeof(HANDOFF_HOB) || end64 - start64 > HOB_LIST_FALLBACK_BYTES ||
        (end64 & 7U) != 0) return 0;
    walk->Cursor = list;
    walk->End = (const uint8_t *)(uintptr_t)end64;
    walk->Completed = 0;
    return 1;
}

static const HOB_HEADER *HobWalkNext(HOB_WALK *walk)
{
    uintptr_t cursor = (uintptr_t)walk->Cursor;
    uintptr_t end = (uintptr_t)walk->End;
    if (walk->Completed || cursor > end) return NULL;
    if (cursor == end) {
        /* EfiEndOfHobList points at the terminating EFI_HOB_TYPE_END_OF_HOB_LIST HOB. */
        const HOB_HEADER *tail = (const void *)cursor;
        if (tail->Type == 0xFFFF && tail->Length == sizeof(HOB_HEADER)) walk->Completed = 1;
        return NULL;
    }
    if (end - cursor < sizeof(HOB_HEADER)) return NULL;
    const HOB_HEADER *hob = (const void *)walk->Cursor;
    if (hob->Type == 0xFFFF) return NULL; /* premature end marker */
    if (hob->Length < sizeof(HOB_HEADER) || (hob->Length & 7U) != 0 ||
        hob->Length > end - cursor) return NULL;
    walk->Cursor += hob->Length;
    return hob;
}

static void MarkDiagPages(uint64_t *bits, size_t first, size_t end)
{
    while (first < end) {
        size_t word = first >> 6;
        size_t offset = first & 63U;
        size_t count = 64U - offset;
        if (count > end - first) count = end - first;
        uint64_t mask = count == 64U ? ~UINT64_C(0) :
            ((UINT64_C(1) << count) - 1U) << offset;
        bits[word] |= mask;
        first += count;
    }
}

// The scan window may cover MMIO on other boards, and reading that faults.
// Only explicitly reserved RuntimeServicesData/ACPI-NVS memory pages without
// any resource denial are examined; without a HOB list diagnostics are disabled.
static uint8_t *FindDiag(PEI services, uint8_t *base, size_t length)
{
    uintptr_t first = (uintptr_t)base;
    if (base == NULL || length == 0 || length > S3_DIAG_FALLBACK_SIZE ||
        (length & (S3_DIAG_PAGE_SIZE - 1)) != 0 ||
        (first & (S3_DIAG_PAGE_SIZE - 1)) != 0 ||
        first + length < first) return NULL;
    HOB_WALK walk;
    if (!HobWalkInit(services, &walk)) return NULL;
    uint64_t allowed[S3_DIAG_WINDOW_WORDS] = {0};
    uint64_t denied[S3_DIAG_WINDOW_WORDS] = {0};
    uint64_t windowStart = first;
    uint64_t windowEnd = first + length;
    size_t pageCount = length / S3_DIAG_PAGE_SIZE;
    const HOB_HEADER *hob;
    while ((hob = HobWalkNext(&walk)) != NULL) {
        if (hob->Type == 0x0002) {
            if (hob->Length < sizeof(MEMORY_HOB)) return NULL;
            const MEMORY_HOB *memory = (const void *)hob;
            uint64_t end = memory->Base + memory->Length;
            if (end < memory->Base || memory->Length == 0 ||
                (memory->Base & (S3_DIAG_PAGE_SIZE - 1)) != 0 ||
                (memory->Length & (S3_DIAG_PAGE_SIZE - 1)) != 0) return NULL;
            if (memory->Base >= windowEnd || end <= windowStart) continue;
            uint64_t overlapStart = memory->Base > windowStart ? memory->Base : windowStart;
            uint64_t overlapEnd = end < windowEnd ? end : windowEnd;
            size_t pageStart = (size_t)((overlapStart - windowStart) / S3_DIAG_PAGE_SIZE);
            size_t pageEnd = (size_t)((overlapEnd - windowStart + S3_DIAG_PAGE_SIZE - 1) /
                S3_DIAG_PAGE_SIZE);
            if (pageEnd > pageCount) pageEnd = pageCount;
            if (IsDiagMemoryType(memory->MemoryType)) {
                MarkDiagPages(allowed, pageStart, pageEnd);
            } else {
                MarkDiagPages(denied, pageStart, pageEnd);
            }
        } else if (hob->Type == 0x0003 || hob->Type == 0x000D) {
            int descriptor2 = hob->Type == 0x000D;
            if (hob->Length < (descriptor2 ? sizeof(RESOURCE_HOB2) : sizeof(RESOURCE_HOB)))
                return NULL;
            const RESOURCE_HOB2 *resource = (const void *)hob;
            uint64_t end = resource->Base.PhysicalStart + resource->Base.ResourceLength;
            if (end < resource->Base.PhysicalStart) return NULL;
            if (resource->Base.PhysicalStart >= windowEnd || end <= windowStart) continue;
            if (IsRamResourceType(resource->Base.ResourceType) &&
                (resource->Base.ResourceAttribute & RESOURCE_ATTRIBUTE_USABLE) ==
                    RESOURCE_ATTRIBUTE_USABLE &&
                (resource->Base.ResourceAttribute & RESOURCE_ATTRIBUTE_UNSAFE) == 0 &&
                (!descriptor2 || (resource->MemoryAttributes & RESOURCE_MEMORY_RESTRICTED) == 0))
                continue;
            uint64_t overlapStart = resource->Base.PhysicalStart > windowStart
                ? resource->Base.PhysicalStart : windowStart;
            uint64_t overlapEnd = end < windowEnd ? end : windowEnd;
            size_t pageStart = (size_t)((overlapStart - windowStart) / S3_DIAG_PAGE_SIZE);
            size_t pageEnd = (size_t)((overlapEnd - windowStart + S3_DIAG_PAGE_SIZE - 1) /
                S3_DIAG_PAGE_SIZE);
            if (pageEnd > pageCount) pageEnd = pageCount;
            MarkDiagPages(denied, pageStart, pageEnd);
        }
    }
    if (!walk.Completed) return NULL;
    for (size_t page = 0; page < pageCount; ++page) {
        uint64_t mask = UINT64_C(1) << (page & 63U);
        if ((allowed[page >> 6] & mask) != 0 && (denied[page >> 6] & mask) == 0) {
            uint8_t *candidate = (uint8_t *)(first + page * S3_DIAG_PAGE_SIZE);
            if (HasMagic(candidate)) return candidate;
        }
    }
    return NULL;
}

// Stage page published by the DXE driver (XV3S3Diag); NULL when absent.
// The XIP PEIM has no writable globals, so the pointer travels in the
// resume context (stack) instead of static storage.
static int PageInRamHobsCoverage(PEI services, uintptr_t address, int allowResourceRam)
{
    HOB_WALK walk;
    if (!HobWalkInit(services, &walk)) return 0;
    uint64_t page = address;
    if (page + S3_DIAG_PAGE_SIZE < page) return 0;
    uint64_t pageEnd = page + S3_DIAG_PAGE_SIZE;
    int covered = 0;
    const HOB_HEADER *hob;
    while ((hob = HobWalkNext(&walk)) != NULL) {
        if (hob->Type == 0x0002) {
            if (hob->Length < sizeof(MEMORY_HOB)) return 0;
            const MEMORY_HOB *memory = (const void *)hob;
            uint64_t end = memory->Base + memory->Length;
            if (end < memory->Base || memory->Length == 0 ||
                (memory->Base & (S3_DIAG_PAGE_SIZE - 1)) != 0 ||
                (memory->Length & (S3_DIAG_PAGE_SIZE - 1)) != 0) return 0;
            if (page >= end || memory->Base >= pageEnd) continue; /* no overlap */
            if (!IsDiagMemoryType(memory->MemoryType)) return 0;
            if (page >= memory->Base && end - page >= S3_DIAG_PAGE_SIZE) covered = 1;
        } else if (hob->Type == 0x0003 || hob->Type == 0x000D) {
            int descriptor2 = hob->Type == 0x000D;
            if (hob->Length < (descriptor2 ? sizeof(RESOURCE_HOB2) : sizeof(RESOURCE_HOB)))
                return 0;
            const RESOURCE_HOB2 *resource2 = (const void *)hob;
            const RESOURCE_HOB *resource = &resource2->Base;
            uint64_t end = resource->PhysicalStart + resource->ResourceLength;
            if (end < resource->PhysicalStart) return 0;
            if (page >= end || resource->PhysicalStart >= pageEnd) continue; /* no overlap */
            if (!IsRamResourceType(resource->ResourceType) ||
                (resource->ResourceAttribute & RESOURCE_ATTRIBUTE_USABLE) != RESOURCE_ATTRIBUTE_USABLE ||
                (resource->ResourceAttribute & RESOURCE_ATTRIBUTE_UNSAFE) != 0 ||
                (descriptor2 && (resource2->MemoryAttributes & RESOURCE_MEMORY_RESTRICTED) != 0))
                return 0;
            // The DXE allocation is not represented by a PI Memory Allocation HOB
            // during S3 resume. The published page may sit in usable System RAM
            // described by a resource HOB, but only after the caller verified the
            // fresh DXE variable and the page magic.
            if (allowResourceRam && resource->PhysicalStart <= page && end >= pageEnd) covered = 1;
        }
    }
    return walk.Completed && covered;
}

static int PageInRamHobs(PEI services, uintptr_t address)
{
    return PageInRamHobsCoverage(services, address, 0);
}

static uint8_t *OpenDiag(PEI services)
{
    void *ppi = NULL;
    uint8_t *page = NULL;
    if ((*services)->LocatePpi(services, &mVariablesGuid, 0, NULL, &ppi) == EFI_SUCCESS) {
        const PEI_VARIABLES *vars = ppi;
        uint32_t attributes = 0;
        uint64_t address = 0;
        size_t size = sizeof(address);
        if (vars && vars->GetVariable &&
            vars->GetVariable(vars, mS3DiagName, &mS3DiagGuid, &attributes, &size, &address) == EFI_SUCCESS &&
            attributes == S3_DIAG_ATTRIBUTES && size == sizeof(address) && address != 0 &&
            (address & (S3_DIAG_PAGE_SIZE - 1)) == 0
#ifndef TURBO_UNLOCK_TEST // The XIP PEIM is IA32; the NVS page must lie below 4 GB.
            && address <= UINT32_MAX - (S3_DIAG_PAGE_SIZE - 1)
#endif
            && PageInRamHobsCoverage(services, (uintptr_t)address, 1)
           ) page = (void *)(uintptr_t)address;
    }
#ifndef TURBO_UNLOCK_TEST
    // The DXE reserves this exact page first; fall back to the NVS window.
    if (page == NULL || !HasMagic(page)) page = PageInRamHobs(services, S3_DIAG_FIXED_ADDRESS)
        ? (uint8_t *)(uintptr_t)S3_DIAG_FIXED_ADDRESS : NULL;
    if (page != NULL && !HasMagic(page)) page = NULL;
    if (page == NULL)
        page = FindDiag(services, (uint8_t *)(uintptr_t)S3_DIAG_FALLBACK_BASE, S3_DIAG_FALLBACK_SIZE);
#endif
    if (page == NULL || !HasMagic(page)) return NULL;
    page[S3_DIAG_FAIL_OFFSET] = 0;
    page[S3_DIAG_DETAIL_OFFSET] = 0;
    return page;
}

static void DiagStage(uint8_t *page, uint8_t stage)
{
    if (page) page[S3_DIAG_STAGE_OFFSET] = stage;
}

static void DiagFail(uint8_t *page, uint8_t stage, uint8_t detail)
{
    if (!page) return;
    page[S3_DIAG_FAIL_OFFSET] = stage;
    page[S3_DIAG_DETAIL_OFFSET] = detail;
}

// Diagnostic record: readback, mailbox completion, OC_LOCK state.
// Slots are fixed offsets in the stage page, read back by HardwareProbe.
static void DiagTrace(uint8_t *page, size_t slot, uint32_t value, uint8_t completion)
{
    if (!page) return;
    for (size_t i = 0; i < 4; ++i) page[slot + i] = (uint8_t)(value >> (i * 8));
    page[slot + 4] = completion;
    page[slot + 5] = (ReadMsr(MSR_FLEX_RATIO) & OC_LOCK) != 0;
}

// Turbo ratio limit MSRs 0x1AD-0x1AF, little-endian 8 bytes each.
static void DiagRatios(uint8_t *page, size_t slot)
{
    if (!page) return;
    for (uint32_t msr = 0; msr < 3; ++msr) {
        uint64_t value = ReadMsr(UINT32_C(0x1AD) + msr);
        for (size_t i = 0; i < 8; ++i) page[slot + msr * 8 + i] = (uint8_t)(value >> (i * 8));
    }
}

typedef struct {
    char Magic[16];
    uint32_t Count;
    UV_ENTRY Entries[MAX_SOCKETS];
} RESUME_PROFILE;

_Static_assert(sizeof(RESUME_PROFILE) == 84, "Image profile must match UndervoltProfile.ToBytes");
#ifdef TURBO_UNLOCK_TEST
static volatile RESUME_PROFILE mProfile;
#else
static const volatile RESUME_PROFILE mProfile = {.Magic = "SLIMRG_S3_UV01"};
#endif

typedef struct {
    size_t Processor;
    uint32_t Package, Id;
    CORE Cores[MAX_CORES];
    size_t CoreCount;
    int32_t Requested[UV_DOMAIN_COUNT];
    uint32_t Previous[UV_DOMAIN_COUNT];
    int32_t SaRequested;
    uint32_t SaPrevious;
    uint8_t SaChanged;
    uint8_t *Diag;
    uint8_t Changed;
    int Success;
} RESUME_SOCKET;

typedef struct {
    PEI Services;
    PEI_MP *Mp;
    size_t Bsp, Count;
    uint8_t *Diag;
    RESUME_SOCKET Sockets[MAX_SOCKETS];
} RESUME_CONTEXT;

static int ReadSettings(PEI services, SETUP_SETTINGS *settings)
{
    void *ppi = NULL;
    const PEI_VARIABLES *vars = NULL;
    if ((*services)->LocatePpi(services, &mVariablesGuid, 0, NULL, &ppi) == EFI_SUCCESS) vars = ppi;
    if (!vars || !vars->GetVariable) {
        // Variable services are not available in this resume. The image carries
        // the offsets that were active before sleep, so restore from them.
        *settings = mSetupDefaults;
        settings->Values.Undervolt = UvImage;
        return 1;
    }
    uint32_t attributes = 0;
    size_t size = sizeof(*settings);
    EFI_STATUS status = vars->GetVariable(vars, mSetupName, &mSetupGuid, &attributes, &size, settings);
    if (status == EFI_NOT_FOUND) *settings = mSetupDefaults;
    else if (status != EFI_SUCCESS || !SetupSettingsValid(settings, size, attributes)) return -1;
    // 1 = enabled, 0 = deliberately disabled, -1 = invalid.
    return settings->Values.Enabled && settings->Values.Undervolt != UvOff ? 1 : 0;
}

static int FindPackages(RESUME_CONTEXT *ctx)
{
    PEI services = ctx->Services;
    void *ppi = NULL;
    if ((*services)->LocatePpi(services, &mMpGuid, 0, NULL, &ppi) != EFI_SUCCESS) return 0;
    PEI_MP *mp = ppi;
    if (!mp || !mp->GetNumberOfProcessors || !mp->GetProcessorInfo || !mp->StartupThisAP || !mp->WhoAmI)
        return 0;
    ctx->Mp = mp;
    size_t total = 0, enabled = 0;
    if (mp->GetNumberOfProcessors(services, mp, &total, &enabled) != EFI_SUCCESS ||
        !enabled || enabled > total || total > MAX_SOCKETS * MAX_CORES * 2 ||
        mp->WhoAmI(services, mp, &ctx->Bsp) != EFI_SUCCESS || ctx->Bsp >= total) return 0;
    ctx->Count = 0;
    size_t seen = 0;
    for (size_t i = 0; i < total; ++i) {
        EFI_PROCESSOR_INFORMATION cpu;
        if (mp->GetProcessorInfo(services, mp, i, &cpu) != EFI_SUCCESS) return 0;
        if (!(cpu.StatusFlag & PROCESSOR_ENABLED_BIT)) {
            if (i == ctx->Bsp) return 0;
            continue;
        }
        ++seen;
        size_t n = 0;
        while (n < ctx->Count && ctx->Sockets[n].Package != cpu.Package) ++n;
        if (n == ctx->Count) {
            if (n == MAX_SOCKETS) return 0;
            ctx->Sockets[n].Processor = i;
            ctx->Sockets[n].Package = cpu.Package;
            ctx->Sockets[n].CoreCount = 0;
            ctx->Sockets[n].Changed = 0;
            ctx->Sockets[n].Diag = ctx->Diag;
            ++ctx->Count;
        }
        if (i == ctx->Bsp) ctx->Sockets[n].Processor = i;
        if (!RememberCore(ctx->Sockets[n].Cores, &ctx->Sockets[n].CoreCount, cpu.Core, i, ctx->Bsp)) return 0;
    }
    return seen == enabled && (ctx->Count == 1 || ctx->Count == 2 || ctx->Count == 4);
}

static int Dispatch(RESUME_CONTEXT *ctx, RESUME_SOCKET *cpu, size_t processor, EFI_AP_PROCEDURE procedure)
{
    cpu->Success = 0;
    if (processor == ctx->Bsp) {
        procedure(cpu);
    } else {
        // PI MP Services is blocking. On timeout the PPI terminates the procedure
        // and makes the AP available again. A killed AP cannot signal completion.
        if (ctx->Mp->StartupThisAP(ctx->Services, ctx->Mp, procedure, processor, AP_TIMEOUT_US, cpu) != EFI_SUCCESS)
            return 0;
    }
    return cpu->Success;
}

// 0 CPU identity, 1 OC lock could not be cleared; 0xFF = programmable.
static uint8_t ProgramBlock(uint32_t *id)
{
    CPU_REGISTERS vendor = Cpuid(0), signature = Cpuid(1);
    if (!UvSupportedCpu(vendor, signature) || !UvPackageId(id)) return 0;
    uint64_t flex = ReadMsr(MSR_FLEX_RATIO);
    // Same read-modify-write the DXE driver performs on a normal boot.
    if (flex & OC_LOCK) {
        WriteMsr(MSR_FLEX_RATIO, flex & ~OC_LOCK);
        if (ReadMsr(MSR_FLEX_RATIO) & OC_LOCK) return 1;
    }
    // Apply verifies the requested writes without issuing a separate probe write.
    return 0xFF;
}

static int CanProgram(uint32_t *id) { return ProgramBlock(id) == 0xFF; }

static void EFIAPI Probe(void *argument)
{
    RESUME_SOCKET *cpu = argument;
    cpu->Success = CanProgram(&cpu->Id);
}

static int ProbePackage(RESUME_CONTEXT *ctx, RESUME_SOCKET *cpu)
{
    uint32_t id = 0;
    for (size_t i = 0; i < cpu->CoreCount; ++i) {
        if (!Dispatch(ctx, cpu, cpu->Cores[i].Processor, Probe)) return 0;
        if (i && id != cpu->Id) return 0;
        id = cpu->Id;
    }
    return cpu->CoreCount != 0;
}

static int SelectOffsets(RESUME_SOCKET *cpu, const SETUP_SETTINGS *settings)
{
    const SETUP_VALUES *values = &settings->Values;
    const uint8_t *offsets = NULL;
    for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) cpu->Requested[d] = 0;
    cpu->SaRequested = -(int32_t)values->Reserved;
    // The embedded profile supplies the defaults; Setup overrides them where set.
    if (mProfile.Count) {
        if (mProfile.Count > MAX_SOCKETS) return 0;
        const volatile UV_ENTRY *match = NULL;
        for (size_t i = 0; i < mProfile.Count; ++i) {
            const volatile UV_ENTRY *entry = &mProfile.Entries[i];
            if (entry->Id != cpu->Id) continue;
            if (match) return 0;
            match = entry;
        }
        if (!match) return 0;
        for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) {
            cpu->Requested[d] = match->Mv[d];
            if (!UvValid(cpu->Requested[d], d)) return 0;
        }
        // SA is programmed exactly like Core/Cache: read back, write, verify.
        cpu->SaRequested = (int32_t)match->Reserved;
        if (cpu->SaRequested < -SETUP_SA_LIMIT || cpu->SaRequested > 0) return 0;
    }
    if (values->Undervolt == UvAll) offsets = values->All;
    else if (values->Undervolt == UvPerSocket)
        for (size_t i = 0; i < settings->Count; ++i)
            if (settings->PackageIds[i] == cpu->Id) offsets = values->Socket[i];
    if (offsets)
        for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) {
            int32_t mv = -(int32_t)offsets[d];
            if (!UvValid(mv, d)) return 0;
            if (mv) cpu->Requested[d] = mv;
        }
    if (values->Reserved) cpu->SaRequested = -(int32_t)values->Reserved;
    return 1;
}

static int ReadOffset(size_t d, uint32_t *value)
{
    uint8_t completion;
    return UvExchange(mUvDomains[d], 0x10, 0, value, &completion) == UvCommandOk && !(*value & UV_OVERRIDE);
}

static int ReadSa(uint32_t *value)
{
    uint8_t completion;
    return UvExchange(3, 0x10, 0, value, &completion) == UvCommandOk && !(*value & UV_OVERRIDE);
}

static void EFIAPI ReadPrevious(void *argument)
{
    RESUME_SOCKET *cpu = argument;
    uint8_t ratio;
    for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) cpu->Previous[d] = 0;
    if (UvReadRatio(ReadMsr(MSR_PLATFORM_INFO), &ratio) != UvCommandOk || !ratio) return;
    for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d)
        if (cpu->Requested[d] && !ReadOffset(d, &cpu->Previous[d])) return;
    cpu->SaPrevious = 0;
    cpu->SaChanged = 0;
    // A Core/Cache transaction can reset SA even with no new SA target.
    int saveSa = cpu->SaRequested != 0;
    for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) saveSa |= cpu->Requested[d] != 0;
    if (saveSa && !ReadSa(&cpu->SaPrevious)) return;
    cpu->Success = 1;
}

static int WriteOffset(RESUME_SOCKET *cpu, size_t d, uint32_t value)
{
    uint32_t response;
    uint8_t completion;
    UV_COMMAND_STATUS status = UvProgramOffset(d, value, &cpu->Changed, &completion);
    return status == UvCommandOk && ReadOffset(d, &response) && !((response ^ value) & UV_VERIFY_MASK);
}

static void EFIAPI Apply(void *argument)
{
    RESUME_SOCKET *cpu = argument;
    cpu->Success = 0;
    uint32_t id;
    if (!CanProgram(&id) || id != cpu->Id) return;
    // No separate probe write: every real write is verified, and an extra 0x11
    // transaction may make the PCU re-apply the domain configuration (SA reset).
    (void)ReadMicrocode();
    for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) {
        if (!cpu->Requested[d]) continue;
        uint32_t target = (cpu->Previous[d] & ~UV_MASK) | UvEncode(cpu->Requested[d]);
        if (target != cpu->Previous[d] && !WriteOffset(cpu, d, target)) return;
    }
    // Core/Cache transactions can reset SA. Compare with the live value.
    uint8_t completion = 0;
    uint32_t sa = 0;
    int verifySa = cpu->SaRequested || cpu->Changed;
    if (cpu->Diag || verifySa) {
        UV_COMMAND_STATUS status = UvExchange(3, 0x10, 0, &sa, &completion);
        if (cpu->Diag) DiagTrace(cpu->Diag, 24, sa, completion);
        if (verifySa && (status != UvCommandOk || (sa & UV_OVERRIDE))) return;
    }
    uint32_t offset = cpu->SaRequested ? UvEncode(cpu->SaRequested) : cpu->SaPrevious & UV_MASK;
    if (verifySa && (sa & UV_MASK) != offset) {
        uint32_t response;
        // Same policy as the DXE driver: an inconclusive 0x14 readback must not
        // abort the restore, only a definite "faults disabled" does.
        if (cpu->SaRequested &&
            (UvExchange(0, 0x15, FIVR_FAULTS_ENABLE, &response, &completion) != UvCommandOk ||
             UvExchange(0, 0x14, 0, &response, &completion) != UvCommandOk ||
             UV_FAULTS_DEFINITELY_DISABLED(response))) return;
        if (!ReadSa(&sa)) return;
        if (cpu->Diag) DiagTrace(cpu->Diag, 48, sa, 0);
        uint32_t target = (sa & ~UV_MASK) | offset;
        // AP termination may interrupt a command after the PCU accepted it.
        cpu->SaChanged = 1;
        if (UvExchange(3, 0x11, target, &response, &completion) != UvCommandOk ||
            !ReadSa(&response) || ((response ^ target) & UV_VERIFY_MASK)) return;
    }
    if (cpu->Diag) {
        // Trace the final SA state even when the requested offset was already active.
        completion = 0;
        sa = 0;
        (void)UvExchange(3, 0x10, 0, &sa, &completion);
        DiagTrace(cpu->Diag, 56, sa, completion);
    }
    cpu->Success = 1;
}

static void EFIAPI Rollback(void *argument)
{
    RESUME_SOCKET *cpu = argument;
    uint32_t id;
    if (!CanProgram(&id) || id != cpu->Id) return;
    cpu->Success = 1;
    for (size_t d = UV_DOMAIN_COUNT; d-- > 0;) {
        if (!(cpu->Changed & (1U << d))) continue;
        uint32_t current;
        if (ReadOffset(d, &current) && !((current ^ cpu->Previous[d]) & UV_VERIFY_MASK)) continue;
        if (!WriteOffset(cpu, d, cpu->Previous[d])) cpu->Success = 0;
    }
    // A Core/Cache write can also disturb an existing SA offset.
    if (cpu->SaChanged || cpu->Changed) {
        uint32_t response;
        uint8_t completion;
        if (!ReadSa(&response)) cpu->Success = 0;
        else if ((response ^ cpu->SaPrevious) & UV_VERIFY_MASK) {
            if (UvExchange(3, 0x11, cpu->SaPrevious, &response, &completion) != UvCommandOk ||
                !ReadSa(&response) || ((response ^ cpu->SaPrevious) & UV_VERIFY_MASK)) cpu->Success = 0;
        }
    }
}

// MP services are absent in the S3 resume path on this platform. Still
// program the package that runs this PEIM, so a surviving offset proves the
// restore mechanism itself works.
static void RestoreLocal(RESUME_CONTEXT *ctx, const SETUP_SETTINGS *settings)
{
    uint8_t *diag = ctx->Diag;
    RESUME_SOCKET *cpu = &ctx->Sockets[0];
    cpu->Diag = ctx->Diag;
    cpu->Changed = 0;
    cpu->Success = 0;
    // Earliest readbacks: is the FIVR state already lost before the PEIM changes anything?
    uint8_t completion = 0;
    uint32_t core = 0, sa = 0;
    (void)UvExchange(0, 0x10, 0, &core, &completion);
    DiagTrace(diag, 40, core, completion);
    completion = 0;
    (void)UvExchange(3, 0x10, 0, &sa, &completion);
    DiagTrace(diag, 16, sa, completion);
    uint8_t blocked = ProgramBlock(&cpu->Id);
    if (blocked != 0xFF) {
        DiagFail(diag, S3DiagProbeFail, blocked);
        return;
    }
    if (!SelectOffsets(cpu, settings)) {
        DiagFail(diag, S3DiagSelectFail, 0);
        return;
    }
    DiagStage(diag, S3DiagProbed);
    ReadPrevious(cpu);
    if (!cpu->Success) {
        DiagFail(diag, S3DiagPreviousFail, 0);
        return;
    }
    DiagStage(diag, S3DiagPrevious);
    Apply(cpu);
    if (!cpu->Success) {
        if (cpu->Changed || cpu->SaChanged) Rollback(cpu);
        DiagFail(diag, S3DiagApplyFail, 0);
        return;
    }
    DiagStage(diag, S3DiagApplied);
}

static void RestoreOffsets(RESUME_CONTEXT *ctx, const SETUP_SETTINGS *settings)
{
    uint8_t *diag = ctx->Diag;
    if (!FindPackages(ctx)) {
        if (ctx->Mp == NULL) RestoreLocal(ctx, settings);
        else DiagFail(diag, S3DiagPackagesFail, 0);
        return;
    }
    if ((settings->Values.Undervolt == UvImage && ctx->Count != mProfile.Count) ||
        (settings->Values.Undervolt == UvPerSocket && ctx->Count != settings->Count)) {
        DiagFail(diag, S3DiagPackagesFail, 1);
        return;
    }
    DiagStage(diag, S3DiagPackages);
    // Resolve every package and validate all mailboxes before the first voltage write.
    for (size_t i = 0; i < ctx->Count; ++i) {
        RESUME_SOCKET *cpu = &ctx->Sockets[i];
        if (!ProbePackage(ctx, cpu)) {
            DiagFail(diag, S3DiagProbeFail, (uint8_t)i);
            return;
        }
        if (!SelectOffsets(cpu, settings)) {
            DiagFail(diag, S3DiagSelectFail, (uint8_t)i);
            return;
        }
        for (size_t j = 0; j < i; ++j)
            if (ctx->Sockets[j].Id == cpu->Id) {
                DiagFail(diag, S3DiagProbeFail, (uint8_t)i);
                return;
            }
    }
    DiagStage(diag, S3DiagProbed);
    for (size_t i = 0; i < ctx->Count; ++i) {
        RESUME_SOCKET *cpu = &ctx->Sockets[i];
        if (!Dispatch(ctx, cpu, cpu->Processor, ReadPrevious)) {
            DiagFail(diag, S3DiagPreviousFail, (uint8_t)i);
            return;
        }
    }
    DiagStage(diag, S3DiagPrevious);
    for (size_t i = 0; i < ctx->Count; ++i) {
        RESUME_SOCKET *cpu = &ctx->Sockets[i];
        if (Dispatch(ctx, cpu, cpu->Processor, Apply)) continue;
        // Recovery is best effort if an AP or the mailbox stops responding.
        for (size_t j = i + 1; j-- > 0;) {
            RESUME_SOCKET *previous = &ctx->Sockets[j];
            if (previous->Changed || previous->SaChanged) Dispatch(ctx, previous, previous->Processor, Rollback);
        }
        DiagFail(diag, S3DiagApplyFail, (uint8_t)i);
        return;
    }
    DiagStage(diag, S3DiagApplied);
}

// Re-raise RAPL limits after the platform reset that happens before this PEIM.
static void RestorePowerLimit(void)
{
    uint64_t limit = ReadMsr(0x610);
    if (limit & (UINT64_C(1) << 63)) return; /* Power Limit Lock */
    uint32_t scale = 1U << (ReadMsr(0x606) & 0xF);
    uint64_t target = limit | (UINT64_C(1) << 15) | (UINT64_C(1) << 47);
    target = (target & ~UINT64_C(0x7FFF)) | ((uint32_t)200 * scale);
    target = (target & ~(UINT64_C(0x7FFF) << 32)) | ((uint64_t)((uint32_t)250 * scale) << 32);
    WriteMsr(0x610, target);
}

EFI_STATUS EFIAPI TurboS3Entry(EFI_HANDLE file, PEI services)
{
    (void)file;
    uint32_t mode = 0;
    SETUP_SETTINGS settings;
    if (!services || !*services || !(*services)->GetBootMode || !(*services)->LocatePpi ||
        (*services)->GetBootMode(services, &mode) != EFI_SUCCESS || mode != BOOT_ON_S3_RESUME)
        return EFI_SUCCESS;
    uint8_t *diag = OpenDiag(services);
    DiagStage(diag, S3DiagResume);
    DiagRatios(diag, S3_DIAG_RATIO_BEFORE_OFFSET);
    if (diag) {
        uint64_t power = ReadMsr(0x610);
        for (size_t i = 0; i < 8; ++i) diag[S3_DIAG_POWER_BEFORE_OFFSET + i] = (uint8_t)(power >> (i * 8));
    }
    int configured = ReadSettings(services, &settings);
    if (configured < 0) {
        DiagFail(diag, S3DiagSettingsFail, 0);
        return EFI_SUCCESS;
    }
    if (configured == 0) return EFI_SUCCESS; /* undervolt deliberately disabled */
    DiagStage(diag, S3DiagSettings);
    RESUME_CONTEXT context;
    context.Services = services;
    context.Diag = diag;
    context.Mp = NULL;
    RestoreOffsets(&context, &settings);
    RestorePowerLimit();
    if (diag) {
        uint64_t power = ReadMsr(0x610);
        for (size_t i = 0; i < 8; ++i) diag[S3_DIAG_POWER_AFTER_OFFSET + i] = (uint8_t)(power >> (i * 8));
    }
    /* No OC Lock here: the lock blocks ratio MSR writes, and the BSP lock would
       stop the S3 table replay from restoring this package. The replay's own
       0x194 row locks every package at the end. */
    if (diag && !diag[S3_DIAG_FAIL_OFFSET]) DiagStage(diag, S3DiagDone);
    return EFI_SUCCESS;
}
