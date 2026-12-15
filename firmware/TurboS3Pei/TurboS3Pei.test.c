#include <assert.h>
#include <setjmp.h>
#include <string.h>
#define TURBO_UNLOCK_TEST
#include "TurboS3Pei.c"

// Model two logical processors per core. Package numbers from MP do not
// coincide with x2APIC IDs and the NVRAM order is deliberately reversed.
static struct {
    uint32_t Mode, Signature, Microcode, Locked;
    size_t Count, Cores, Running, Processor, PatchedProcessor;
    EFI_STATUS VariableStatus;
    SETUP_SETTINGS Settings;
    int NoMp, NoVariables, DispatchFailure, RejectWrite, Busy;
    int TurboDisabled, RatioReadOnly, InvalidRatio;
    unsigned AbortWrite;
    unsigned TimeoutDispatch, Dispatches, MailboxCommands, Writes;
    uint32_t Id[MAX_SOCKETS], Values[MAX_SOCKETS][UV_DOMAIN_COUNT], PowerLimit;
    uint64_t Reply;
    int DiagPresent;
} test;

static uint8_t diagPage[S3_DIAG_PAGE_SIZE];

static jmp_buf apTimeout;
#define EFI_TIMEOUT (EFI_ERROR_BIT | 18)

static CPU_REGISTERS Cpuid(uint32_t leaf)
{
    if (leaf == 0) return (CPU_REGISTERS){0xB, 0x756E6547, 0x6C65746E, 0x49656E69};
    if (leaf == 6) return (CPU_REGISTERS){test.TurboDisabled ? 0 : 2, 0, 0, 0};
    assert(leaf == 1);
    return (CPU_REGISTERS){test.Signature, 0, 0, 1U << 5};
}

static int UvPackageId(uint32_t *id)
{
    *id = test.Id[test.Running];
    return 1;
}

static uint64_t ReadMsr(uint32_t index)
{
    if (index == MSR_BIOS_SIGN_ID)
        return (uint64_t)(test.Processor == test.PatchedProcessor ? 1 : test.Microcode) << 32;
    if (index == MSR_PLATFORM_INFO) return (test.RatioReadOnly ? 0 : RATIO_LIMIT_WRITABLE) | (20U << 8);
    if (index == 0x610) return test.PowerLimit;
    if (index == 0x606) return 3; // 1/8 W power unit
    if (index == MSR_FLEX_RATIO) return test.Locked ? OC_LOCK : 0;
    assert(index == MSR_OC_MAILBOX);
    return test.Busy ? MAILBOX_BUSY : test.Reply;
}

static void WriteMsr(uint32_t index, uint64_t value)
{
    if (index == MSR_BIOS_SIGN_ID) { assert(value == 0); return; }
    if (index == MSR_FLEX_RATIO) { assert(!(value & OC_LOCK)); test.Locked = 0; return; }
    if (index == 0x610) { test.PowerLimit = (uint32_t)value; return; }
    assert(index == MSR_OC_MAILBOX && (value & MAILBOX_BUSY));
    ++test.MailboxCommands;
    uint8_t command = (uint8_t)(value >> 32), domain = (uint8_t)(value >> 40);
    assert(domain == 0 || domain == 2);
    uint32_t *current = &test.Values[test.Running][domain / 2];
    if (command == 1) {
        test.Reply = test.InvalidRatio ? 20 : 34;
        return;
    }
    if (command == 0x11) {
        *current = (uint32_t)value;
        ++test.Writes;
        if (test.Writes == test.AbortWrite) {
            assert(test.Processor != 1);
            longjmp(apTimeout, 1);
        }
        if ((int)test.Writes == test.RejectWrite) {
            test.Reply = UINT64_C(2) << 32;
            return;
        }
    } else assert(command == 0x10);
    test.Reply = *current;
}

static EFI_STATUS EFIAPI GetMode(PEI services, uint32_t *mode)
{
    assert(services);
    *mode = test.Mode;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI Count(PEI services, PEI_MP *mp, size_t *total, size_t *enabled)
{
    assert(services && mp);
    *total = *enabled = test.Count * test.Cores * 2;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI Info(PEI services, PEI_MP *mp, size_t n, EFI_PROCESSOR_INFORMATION *cpu)
{
    assert(services && mp && n < test.Count * test.Cores * 2);
    cpu->StatusFlag = PROCESSOR_ENABLED_BIT;
    cpu->Package = (uint32_t)(n / 2 / test.Cores + 7);
    cpu->Core = (uint32_t)(n / 2 % test.Cores * 3 + 5);
    cpu->ProcessorId = n * 4 + 1;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI Who(PEI services, PEI_MP *mp, size_t *bsp)
{
    assert(services && mp);
    *bsp = 1;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI Start(PEI services, PEI_MP *mp, EFI_AP_PROCEDURE fn,
                               size_t n, size_t timeout, void *argument)
{
    assert(services && mp && n > 1 && n < test.Count * test.Cores * 2 && timeout);
    if (test.DispatchFailure) return EFI_DEVICE_ERROR;
    ++test.Dispatches;
    if (test.Dispatches == test.TimeoutDispatch) return EFI_TIMEOUT;
    test.Running = n / 2 / test.Cores;
    test.Processor = n;
    if (setjmp(apTimeout)) {
        test.Running = 0;
        test.Processor = 1;
        return EFI_TIMEOUT;
    }
    fn(argument);
    test.Running = 0;
    test.Processor = 1;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI GetVariable(const PEI_VARIABLES *vars, const CHAR16 *name,
                                     const EFI_GUID *guid, uint32_t *attributes, size_t *size, void *data)
{
    assert(vars);
    if (name == mS3DiagName) {
        uint64_t address = (uintptr_t)diagPage;
        assert(guid == &mS3DiagGuid && *size == sizeof(address));
        if (!test.DiagPresent) return EFI_NOT_FOUND;
        *attributes = S3_DIAG_ATTRIBUTES;
        memcpy(data, &address, sizeof(address));
        return EFI_SUCCESS;
    }
    assert(name == mSetupName && guid == &mSetupGuid && *size == sizeof(SETUP_SETTINGS));
    *attributes = SETUP_ATTRIBUTES;
    memcpy(data, &test.Settings, sizeof(test.Settings));
    return test.VariableStatus;
}

static EFI_STATUS EFIAPI Locate(PEI services, const EFI_GUID *guid, size_t index, void **desc, void **out)
{
    static PEI_MP mp = {.GetNumberOfProcessors = Count, .GetProcessorInfo = Info,
                        .StartupThisAP = Start, .WhoAmI = Who};
    static PEI_VARIABLES variables = {GetVariable};
    assert(services && !index && !desc && test.Mode == BOOT_ON_S3_RESUME);
    if (guid == &mVariablesGuid) {
        if (test.NoVariables) return EFI_NOT_FOUND;
        *out = &variables;
    }
    else if (guid == &mMpGuid && !test.NoMp) *out = &mp;
    else return EFI_NOT_FOUND;
    return EFI_SUCCESS;
}

static void Resume(void)
{
    static const PEI_SERVICES table = {.LocatePpi = Locate, .GetBootMode = GetMode};
    const PEI_SERVICES *services = &table;
    assert(TurboS3Entry(NULL, &services) == EFI_SUCCESS);
}

static void Init(size_t count)
{
    memset(&test, 0, sizeof(test));
    memset(diagPage, 0, sizeof(diagPage));
    memcpy(diagPage, S3_DIAG_MAGIC, sizeof(S3_DIAG_MAGIC) - 1);
    test.DiagPresent = 1;
    test.Count = count;
    test.Cores = test.Processor = 1;
    test.PatchedProcessor = SIZE_MAX;
    test.Mode = BOOT_ON_S3_RESUME;
    test.Signature = TARGET_SIGNATURE;
    test.Settings = mSetupDefaults;
    mProfile.Count = (uint32_t)count;
    for (size_t i = 0; i < count; ++i) {
        test.Id[i] = (uint32_t)i * 2 + 1;
        test.Values[i][0] = 0x135;
        mProfile.Entries[i] = (UV_ENTRY){test.Id[i], {-50 - (int)i, -125}, 0};
    }
}

static void ExpectSkipped(void)
{
    Resume();
    assert(!test.MailboxCommands && !test.Writes);
}

// Stage byte, failure code and detail left by the last resume.
static void ExpectStage(uint8_t stage, uint8_t fail, uint8_t detail)
{
    assert(diagPage[S3_DIAG_STAGE_OFFSET] == stage &&
           diagPage[S3_DIAG_FAIL_OFFSET] == fail &&
           diagPage[S3_DIAG_DETAIL_OFFSET] == detail);
}

int main(void)
{
    for (size_t count = 1; count <= 4; count *= 2) {
        Init(count);
        test.VariableStatus = EFI_NOT_FOUND;
        Resume();
        assert(test.Writes == count * 2);
        assert(diagPage[S3_DIAG_STAGE_OFFSET] == S3DiagDone &&
               diagPage[S3_DIAG_FAIL_OFFSET] == 0);
        for (size_t i = 0; i < count; ++i) {
            assert(test.Values[i][0] == (UvEncode(-50 - (int)i) | 0x135));
            assert(test.Values[i][1] == UvEncode(-125));
        }
        Resume();
        assert(test.Writes == count * 2);
    }

    Init(2);
    test.Settings.Values.Undervolt = UvPerSocket;
    test.Settings.Count = 2;
    test.Settings.PackageIds[0] = test.Id[1];
    test.Settings.PackageIds[1] = test.Id[0];
    test.Settings.Values.Socket[0][1] = 30;
    test.Settings.Values.Socket[1][0] = 60;
    Resume();
    assert(test.Writes == 2 && test.Values[1][1] == UvEncode(-30) &&
           test.Values[0][0] == (UvEncode(-60) | 0x135));
    Init(2);
    test.Settings.Values.Undervolt = UvAll;
    test.Settings.Values.All[0] = 100;
    Resume();
    assert(test.Writes == 2 && test.Values[1][0] == (UvEncode(-100) | 0x135));

    Init(2); test.Mode = 0; ExpectSkipped();
    Init(2); test.Mode = 0x12; ExpectSkipped();
    ExpectStage(0, 0, 0); // boot mode gate runs before the page is opened
    Init(2); test.Signature++; ExpectSkipped();
    ExpectStage(S3DiagPackages, S3DiagProbeFail, 0);
    Init(2); test.Microcode = 1; Resume();
    assert(test.Writes == 6 && test.Values[0][0] == (UvEncode(-50) | 0x135));
    ExpectStage(S3DiagDone, 0, 0);
    Init(2); test.Microcode = 1; test.RejectWrite = 1; Resume();
    assert(test.Writes == 1 && test.Values[0][0] == 0x135);
    ExpectStage(S3DiagPrevious, S3DiagApplyFail, 0);
    Init(2); test.Locked = 1; Resume();
    assert(!test.Locked && test.Writes == 4); // OC lock is cleared like on a normal boot
    ExpectStage(S3DiagDone, 0, 0);
    Init(2); test.NoMp = 1; Resume();
    assert(test.Writes == 2); // local restore of the package running the PEIM
    ExpectStage(S3DiagDone, 0, 0);
    Init(2); test.DispatchFailure = 1; ExpectSkipped();
    ExpectStage(S3DiagPackages, S3DiagProbeFail, 1); // BSP probes locally, the AP dispatch fails
    Init(2); test.VariableStatus = EFI_DEVICE_ERROR; ExpectSkipped();
    ExpectStage(S3DiagResume, S3DiagSettingsFail, 0);
    // Without variable services the baked image profile still restores; the stage page stays dark.
    Init(2); test.NoVariables = 1; Resume();
    assert(test.Writes == 4 && diagPage[S3_DIAG_STAGE_OFFSET] == 0);
    // The PEIM records the package power limit it sees: 200 W at 1/8 W units.
    Init(2); test.PowerLimit = 200 * 8; Resume();
    assert(diagPage[S3_DIAG_POWER_OFFSET] == 0x40 && diagPage[S3_DIAG_POWER_OFFSET + 1] == 0x06);
    // After the restore it re-raises RAPL with the distinctive 198/248 W values.
    Init(2); Resume();
    assert((test.PowerLimit & 0x7FFF) == 198 * 8);
    // Page lookup by magic for the no-variable resume path.
    assert(FindDiag(diagPage, sizeof(diagPage)) == diagPage);
    uint8_t blank[S3_DIAG_PAGE_SIZE] = {0};
    assert(FindDiag(blank, sizeof(blank)) == NULL);
    Init(2); test.Settings.Version++; ExpectSkipped();
    ExpectStage(S3DiagResume, S3DiagSettingsFail, 0);
    Init(2); test.Settings.Values.Enabled = 0; ExpectSkipped();
    ExpectStage(S3DiagResume, S3DiagSettingsFail, 0);
    Init(2); test.Settings.Values.Undervolt = UvOff; ExpectSkipped();
    ExpectStage(S3DiagResume, S3DiagSettingsFail, 0);
    Init(2); test.Settings.Values.Reserved = 1; ExpectSkipped();
    ExpectStage(S3DiagResume, S3DiagSettingsFail, 0);
    Init(2); test.Id[1] = test.Id[0]; ExpectSkipped();
    ExpectStage(S3DiagPackages, S3DiagProbeFail, 1);
    Init(2); mProfile.Count = 4; ExpectSkipped();
    ExpectStage(S3DiagSettings, S3DiagPackagesFail, 1);
    Init(2); mProfile.Entries[1].Mv[1] = -126; ExpectSkipped();
    ExpectStage(S3DiagPackages, S3DiagSelectFail, 1);
    Init(2); test.Busy = 1; ExpectSkipped();
    ExpectStage(S3DiagProbed, S3DiagPreviousFail, 0);
    Init(2); test.Values[1][1] = UV_OVERRIDE; Resume(); assert(!test.Writes);
    ExpectStage(S3DiagProbed, S3DiagPreviousFail, 1);
    Init(2); test.RejectWrite = 4; Resume();
    assert(test.Writes == 8 && test.Values[0][0] == 0x135 && test.Values[1][0] == 0x135 &&
           !test.Values[0][1] && !test.Values[1][1]);
    ExpectStage(S3DiagPrevious, S3DiagApplyFail, 1);

    // The stage page is optional: without it the resume still runs.
    Init(2); test.DiagPresent = 0; Resume();
    assert(test.Writes == 4 && diagPage[S3_DIAG_STAGE_OFFSET] == 0);
    test.DiagPresent = 1;

    Init(2); test.TurboDisabled = 1; Resume(); assert(test.Writes == 4);
    Init(2); test.RatioReadOnly = 1; Resume(); assert(test.Writes == 4);
    Init(2); test.InvalidRatio = 1; Resume(); assert(!test.Writes);
    Init(4); test.Cores = MAX_CORES; Resume();
    assert(test.Writes == 8 && test.Dispatches == 4 * MAX_CORES - 1 + 6);
    // Microcode on one processor is no longer a hard skip: the probe decides.
    Init(4); test.Cores = MAX_CORES; test.PatchedProcessor = 142; Resume();
    assert(test.Values[3][0] != 0x135);
    Init(1); test.Cores = MAX_CORES + 1; ExpectSkipped();

    // Timeout before dispatch, during a write, and during rollback. MP Services
    // terminates the AP; the BSP must recover all other packages and return.
    Init(2); test.TimeoutDispatch = 1; ExpectSkipped();
    Init(2); test.TimeoutDispatch = 3; Resume();
    assert(test.Writes == 4 && test.Values[0][0] == 0x135 && !test.Values[0][1]);
    Init(2); test.AbortWrite = 3; Resume();
    assert(test.Writes == 6 && test.Values[0][0] == 0x135 && test.Values[1][0] == 0x135 &&
           !test.Values[0][1] && !test.Values[1][1]);
    Init(2); test.AbortWrite = 4; test.TimeoutDispatch = 4; Resume();
    assert(test.Writes == 6 && test.Values[0][0] == 0x135 && !test.Values[0][1]);

    // Duplicate image entries are rejected before any mailbox write.
    Init(2);
    mProfile.Entries[1].Id = mProfile.Entries[0].Id;
    ExpectSkipped();

    // Explicit modes never read the image, so its package count is irrelevant.
    Init(2);
    mProfile.Count = 4;
    test.Settings.Values.Undervolt = UvAll;
    test.Settings.Values.All[0] = 100;
    test.Settings.Values.All[1] = 50;
    Resume();
    assert(test.Writes == 4);

    Init(2);
    mProfile.Count = 4;
    test.Settings.Values.Undervolt = UvPerSocket;
    test.Settings.Count = 2;
    test.Settings.PackageIds[0] = test.Id[1];
    test.Settings.PackageIds[1] = test.Id[0];
    test.Settings.Values.Socket[0][0] = 40;
    test.Settings.Values.Socket[1][1] = 20;
    Resume();
    assert(test.Writes == 2 && test.Values[1][0] == (UvEncode(-40) | 0x135) &&
           test.Values[0][1] == UvEncode(-20));
    return 0;
}
