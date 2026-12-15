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

static uint8_t *FindDiag(uint8_t *base, size_t length)
{
    for (size_t offset = 0; offset + S3_DIAG_PAGE_SIZE <= length; offset += S3_DIAG_PAGE_SIZE)
        if (HasMagic(base + offset)) return base + offset;
    return NULL;
}

// Stage page published by the DXE driver (XV3S3Diag); NULL when absent.
// The XIP PEIM has no writable globals, so the pointer travels in the
// resume context (stack) instead of static storage.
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
            address != 0
#ifndef TURBO_UNLOCK_TEST // The XIP PEIM is IA32; the NVS page must lie below 4 GB.
            && address <= UINT32_MAX - (S3_DIAG_PAGE_SIZE - 1)
#endif
           ) page = (void *)(uintptr_t)address;
    }
#ifndef TURBO_UNLOCK_TEST
    // The DXE reserves this exact page first; fall back to the NVS window.
    if (page == NULL || !HasMagic(page)) page = (uint8_t *)(uintptr_t)S3_DIAG_FIXED_ADDRESS;
    if (!HasMagic(page))
        page = FindDiag((uint8_t *)(uintptr_t)S3_DIAG_FALLBACK_BASE, S3_DIAG_FALLBACK_SIZE);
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
    else if (status != EFI_SUCCESS || !SetupSettingsValid(settings, size, attributes)) return 0;
    return settings->Values.Enabled && settings->Values.Undervolt != UvOff;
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
    // The mailbox probe in Apply is the real capability check: it verifies a
    // no-op write before any offset changes.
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
    if (values->Undervolt == UvImage) {
        const volatile UV_ENTRY *match = NULL;
        for (size_t i = 0; i < mProfile.Count; ++i) {
            const volatile UV_ENTRY *entry = &mProfile.Entries[i];
            if (entry->Id != cpu->Id) continue;
            if (match || entry->Reserved) return 0;
            match = entry;
        }
        if (!match) return 0;
        for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) {
            cpu->Requested[d] = match->Mv[d];
            if (!UvValid(cpu->Requested[d], d)) return 0;
        }
        return 1;
    }
    if (values->Undervolt == UvAll) offsets = values->All;
    if (values->Undervolt == UvPerSocket)
        for (size_t i = 0; i < settings->Count; ++i)
            if (settings->PackageIds[i] == cpu->Id) offsets = values->Socket[i];
    if (!offsets) return 0;
    for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) cpu->Requested[d] = -(int32_t)offsets[d];
    return 1;
}

static int ReadOffset(size_t d, uint32_t *value)
{
    uint8_t completion;
    return UvExchange(mUvDomains[d], 0x10, 0, value, &completion) == UvCommandOk && !(*value & UV_OVERRIDE);
}

static void EFIAPI ReadPrevious(void *argument)
{
    RESUME_SOCKET *cpu = argument;
    uint8_t ratio;
    if (UvReadRatio(ReadMsr(MSR_PLATFORM_INFO), &ratio) != UvCommandOk || !ratio) return;
    for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d)
        if (cpu->Requested[d] && !ReadOffset(d, &cpu->Previous[d])) return;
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
    uint32_t id;
    if (!CanProgram(&id) || id != cpu->Id) return;
    // Microcode is normally loaded after resume. Probe the mailbox with the
    // unchanged value first: the restore may only proceed if it is accepted.
    if (ReadMicrocode() && !WriteOffset(cpu, 0, cpu->Previous[0])) return;
    for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) {
        if (!cpu->Requested[d]) continue;
        uint32_t target = (cpu->Previous[d] & ~UV_MASK) | UvEncode(cpu->Requested[d]);
        if (target != cpu->Previous[d] && !WriteOffset(cpu, d, target)) return;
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
}

// MP services are absent in the S3 resume path on this platform. Still
// program the package that runs this PEIM, so a surviving offset proves the
// restore mechanism itself works.
static void RestoreLocal(RESUME_CONTEXT *ctx, const SETUP_SETTINGS *settings)
{
    uint8_t *diag = ctx->Diag;
    RESUME_SOCKET *cpu = &ctx->Sockets[0];
    cpu->Changed = 0;
    cpu->Success = 0;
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
            if (previous->Changed) Dispatch(ctx, previous, previous->Processor, Rollback);
        }
        DiagFail(diag, S3DiagApplyFail, (uint8_t)i);
        return;
    }
    DiagStage(diag, S3DiagApplied);
}

// Re-raise RAPL limits after the platform reset that happens before this PEIM.
// Distinctive values separate a PEIM restore from the DXE S3-table entry.
static uint32_t RestorePowerLimit(void)
{
    uint64_t limit = ReadMsr(0x610);
    if (limit & (UINT64_C(1) << 63)) return (uint32_t)limit; /* Power Limit Lock */
    uint32_t scale = 1U << (ReadMsr(0x606) & 0xF);
    uint64_t target = limit | (UINT64_C(1) << 15) | (UINT64_C(1) << 47);
    target = (target & ~UINT64_C(0x7FFF)) | ((uint32_t)198 * scale);
    target = (target & ~(UINT64_C(0x7FFF) << 32)) | ((uint64_t)((uint32_t)248 * scale) << 32);
    WriteMsr(0x610, target);
    return (uint32_t)ReadMsr(0x610);
}

// Runs from the S3 boot script DISPATCH record at the very end of resume.
// No PEI services are available here: only MSRs and the fixed stage page.
void EFIAPI TurboLatePower(void)
{
    uint8_t *page = (uint8_t *)(uintptr_t)S3_DIAG_FIXED_ADDRESS;
    if (!HasMagic(page)) return;
    uint32_t esp = 0, caller = 0;
    __asm__ volatile("movl %%esp, %0" : "=r"(esp));
    caller = (uint32_t)(uintptr_t)__builtin_return_address(0);
    for (size_t i = 0; i < 4; ++i) {
        page[S3_DIAG_STACK_OFFSET + i] = (uint8_t)(esp >> (i * 8));
        page[S3_DIAG_RETURN_OFFSET + i] = (uint8_t)(caller >> (i * 8));
    }
    uint64_t limit = ReadMsr(0x610);
    uint32_t before = (uint32_t)limit;
    for (size_t i = 0; i < 4; ++i) page[S3_DIAG_LATE_OFFSET + i] = (uint8_t)(before >> (i * 8));
    if (limit & (UINT64_C(1) << 63)) return; /* Power Limit Lock */
    uint32_t scale = 1U << (ReadMsr(0x606) & 0xF);
    uint64_t target = limit | (UINT64_C(1) << 15) | (UINT64_C(1) << 47);
    target = (target & ~UINT64_C(0x7FFF)) | ((uint32_t)200 * scale);
    target = (target & ~(UINT64_C(0x7FFF) << 32)) | ((uint64_t)((uint32_t)250 * scale) << 32);
    WriteMsr(0x610, target);
    uint32_t after = (uint32_t)ReadMsr(0x610);
    for (size_t i = 0; i < 4; ++i) page[S3_DIAG_LATE_AFTER_OFFSET + i] = (uint8_t)(after >> (i * 8));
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
    if (diag) {
        uint32_t power = (uint32_t)ReadMsr(0x610); /* MSR_PKG_POWER_LIMIT, low dword */
        for (size_t i = 0; i < 4; ++i) diag[S3_DIAG_POWER_OFFSET + i] = (uint8_t)(power >> (i * 8));
    }
    if (!ReadSettings(services, &settings)) {
        DiagFail(diag, S3DiagSettingsFail, 0);
        return EFI_SUCCESS;
    }
    DiagStage(diag, S3DiagSettings);
    RESUME_CONTEXT context;
    context.Services = services;
    context.Diag = diag;
    context.Mp = NULL;
    RestoreOffsets(&context, &settings);
    uint32_t power = RestorePowerLimit();
    if (diag) for (size_t i = 0; i < 4; ++i) diag[S3_DIAG_POWER_AFTER_OFFSET + i] = (uint8_t)(power >> (i * 8));
    if (diag && !diag[S3_DIAG_FAIL_OFFSET]) DiagStage(diag, S3DiagDone);
    return EFI_SUCCESS;
}
