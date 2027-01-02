#include <assert.h>
#include <setjmp.h>
#include <stdio.h>
#include <string.h>
#define TURBO_UNLOCK_TEST
#include "TurboS3Pei.c"

// Model two logical processors per core. Package numbers from MP do not
// coincide with x2APIC IDs and the NVRAM order is deliberately reversed.
static struct {
    uint32_t Mode, Signature, Microcode;
    uint64_t FlexRatio[MAX_SOCKETS]; // per package: OC_LOCK is package scoped
    size_t Count, Cores, Running, Processor, PatchedProcessor;
    EFI_STATUS VariableStatus;
    SETUP_SETTINGS Settings;
    int NoMp, NoVariables, DispatchFailure, RejectWrite, Busy;
    uint64_t DiagAddress;
    uint32_t DiagAttributes;
    int TurboDisabled, RatioReadOnly, InvalidRatio, CoreResetsSa, DefiniteFaultsDisabled;
    unsigned AbortWrite;
    unsigned TimeoutDispatch, Dispatches, MailboxCommands, Writes;
    uint32_t Id[MAX_SOCKETS], Values[MAX_SOCKETS][UV_DOMAIN_COUNT], SaValue[MAX_SOCKETS];
    unsigned FaultCommands, RejectFault, UnknownFault;
    uint64_t Reply;
    uint64_t RatioMsr[3];
    uint64_t DiagToken;
    int DiagPresent;
} test;

_Alignas(4096) static uint8_t diagPage[S3_DIAG_PAGE_SIZE];
typedef struct { HANDOFF_HOB Handoff; MEMORY_HOB Memory; HOB_HEADER End; } DIAG_HOB_LIST;
static DIAG_HOB_LIST diagHobs;
static void *mockHobList;

static HANDOFF_HOB *MakeHandoff(void *buffer, size_t size, HOB_HEADER *end)
{
    HANDOFF_HOB *handoff = buffer;
    *handoff = (HANDOFF_HOB){.Header = {.Type = 0x0001, .Length = sizeof(HANDOFF_HOB)},
        .MemoryBottom = (uintptr_t)buffer, .MemoryTop = (uintptr_t)buffer + size,
        .FreeMemoryTop = (uintptr_t)buffer + size, .FreeMemoryBottom = (uintptr_t)buffer + size,
        .EndOfHobList = (uintptr_t)end};
    return handoff;
}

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

static uint64_t testRapl;

static uint64_t ReadMsr(uint32_t index)
{
    if (index == MSR_BIOS_SIGN_ID)
        return (uint64_t)(test.Processor == test.PatchedProcessor ? 1 : test.Microcode) << 32;
    if (index == MSR_PLATFORM_INFO) return (test.RatioReadOnly ? 0 : RATIO_LIMIT_WRITABLE) | (20U << 8);
    if (index == MSR_FLEX_RATIO) return test.FlexRatio[test.Running];
    if (index == 0x606) return 3;
    if (index == 0x610) return testRapl;
    if (index >= 0x1AD && index <= 0x1AF) return test.RatioMsr[index - 0x1AD];
    assert(index == MSR_OC_MAILBOX);
    return test.Busy ? MAILBOX_BUSY : test.Reply;
}

static void WriteMsr(uint32_t index, uint64_t value)
{
    if (index == MSR_BIOS_SIGN_ID) { assert(value == 0); return; }
    if (index == MSR_FLEX_RATIO) { test.FlexRatio[test.Running] = value; return; }
    if (index == 0x610) { testRapl = value; return; }
    assert(index == MSR_OC_MAILBOX && (value & MAILBOX_BUSY));
    uint8_t command = (uint8_t)(value >> 32), domain = (uint8_t)(value >> 40);
    assert(domain == 0 || domain == 2 || domain == 3);
    uint32_t *current = domain == 3 ? &test.SaValue[test.Running] : &test.Values[test.Running][domain / 2];
    ++test.MailboxCommands;
    if (command == 0x14) {
        assert(domain == 0 && !(uint32_t)value && test.FaultCommands);
        test.Reply = test.DefiniteFaultsDisabled ? 2 :
            test.FaultCommands == test.UnknownFault ? 0 : FIVR_FAULTS_ENABLE;
        return;
    }
    if (command == 0x15) {
        assert(domain == 0 && (uint32_t)value == 1);
        test.Reply = ++test.FaultCommands == test.RejectFault ? UINT64_C(2) << 32 : 0;
        return;
    }
    if (command == 1) {
        test.Reply = test.InvalidRatio ? 20 : 34;
        return;
    }
    if (command == 0x11) {
        *current = (uint32_t)value;
        if (domain == 0 && test.CoreResetsSa) test.SaValue[test.Running] = 0;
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
        uint64_t address = test.DiagAddress ? test.DiagAddress : (uintptr_t)diagPage;
        assert(guid == &mS3DiagGuid && *size == sizeof(S3_DIAG_POINTER));
        if (!test.DiagPresent) return EFI_NOT_FOUND;
        S3_DIAG_POINTER pointer = {.Address = address, .Token = test.DiagToken};
        *attributes = test.DiagAttributes ? test.DiagAttributes : S3_DIAG_ATTRIBUTES;
        memcpy(data, &pointer, sizeof(pointer));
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

static EFI_STATUS EFIAPI GetHobs(PEI services, void **list)
{
    assert(services);
    *list = mockHobList;
    return EFI_SUCCESS;
}

static void Resume(void)
{
    static const PEI_SERVICES table = {.LocatePpi = Locate, .GetBootMode = GetMode, .GetHobList = GetHobs};
    const PEI_SERVICES *services = &table;
    assert(TurboS3Entry(NULL, &services) == EFI_SUCCESS);
}

static unsigned caseNumber;

static void Init(size_t count)
{
    ++caseNumber;
    memset(&test, 0, sizeof(test));
    testRapl = 0;
    memset(diagPage, 0, sizeof(diagPage));
    memcpy(diagPage, S3_DIAG_MAGIC, sizeof(S3_DIAG_MAGIC) - 1);
    test.DiagToken = UINT64_C(0x1122334455667788);
    for (size_t i = 0; i < sizeof(test.DiagToken); ++i)
        diagPage[S3_DIAG_TOKEN_OFFSET + i] = (uint8_t)(test.DiagToken >> (i * 8));
    MakeHandoff(&diagHobs, sizeof(diagHobs), &diagHobs.End);
    diagHobs.Memory = (MEMORY_HOB){.Header = {.Type = 0x0002, .Length = sizeof(MEMORY_HOB)},
        .Base = (uintptr_t)diagPage, .Length = sizeof(diagPage), .MemoryType = 6};
    diagHobs.End = (HOB_HEADER){.Type = 0xFFFF, .Length = sizeof(HOB_HEADER)};
    mockHobList = &diagHobs;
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
    if (test.MailboxCommands || test.Writes)
        fprintf(stderr, "skip failed at case %u: mailbox=%u writes=%u Reserved=%u Uv=%u Enabled=%u NoMp=%u\n",
            caseNumber, test.MailboxCommands, test.Writes, test.Settings.Values.Reserved,
            test.Settings.Values.Undervolt, test.Settings.Values.Enabled, test.NoMp);
    assert(!test.MailboxCommands && !test.Writes);
}

// Stage byte, failure code and detail left by the last resume.
static void ExpectStage(uint8_t stage, uint8_t fail, uint8_t detail)
{
    if (diagPage[S3_DIAG_STAGE_OFFSET] != stage || diagPage[S3_DIAG_FAIL_OFFSET] != fail || diagPage[S3_DIAG_DETAIL_OFFSET] != detail) fprintf(stderr, "stage expected %02X/%02X/%02X actual %02X/%02X/%02X`n", stage, fail, detail, diagPage[S3_DIAG_STAGE_OFFSET], diagPage[S3_DIAG_FAIL_OFFSET], diagPage[S3_DIAG_DETAIL_OFFSET]);
    assert(diagPage[S3_DIAG_STAGE_OFFSET] == stage &&
           diagPage[S3_DIAG_FAIL_OFFSET] == fail &&
           diagPage[S3_DIAG_DETAIL_OFFSET] == detail);
}

static void TestSavedPowerLimits(void)
{
    Init(1);
    Resume();
    assert(testRapl == (POWER_PL1_ENABLE | POWER_PL2_ENABLE | (200U * 8U) | (UINT64_C(250) * 8U << 32)));

    Init(2);
    mImagePowerLimits.LongWatts = 120;
    mImagePowerLimits.ShortWatts = 190;
    Resume();
    assert(testRapl == (POWER_PL1_ENABLE | POWER_PL2_ENABLE | (120U * 8U) | (UINT64_C(190) * 8U << 32)));

    Init(1);
    mImagePowerLimits.LongWatts = 120;
    mImagePowerLimits.ShortWatts = 190;
    test.Signature++;
    testRapl = POWER_PL2_ENABLE;
    ExpectSkipped();
    assert(testRapl == POWER_PL2_ENABLE);

    Init(2);
    /* Keep the clamp bits and use the stored watts, time window and enable mask. */
    const uint64_t clamp = (UINT64_C(1) << 16) | (UINT64_C(1) << 48);
    testRapl = clamp | POWER_PL2_ENABLE;
    test.Settings.LongLimit[0] = 230;
    test.Settings.ShortLimit[0] = 24;
    test.Settings.ShortLimit[1] = 1; /* 280 watts */
    test.Settings.Tau = 42;
    test.Settings.PowerMask = 1;
    Resume();
    assert(testRapl == (clamp | POWER_PL1_ENABLE | (UINT64_C(42) << 17) |
                        (230U * 8U) | (UINT64_C(280) * 8U << 32)));

    const uint64_t locked = MSR_LOCK | POWER_PL2_ENABLE | POWER_PL2_MASK;
    testRapl = locked;
    Resume();
    assert(testRapl == locked);
    mImagePowerLimits.LongWatts = mImagePowerLimits.ShortWatts = 0;
}

static void TestSystemAgent(void)
{
    Init(2);
    test.Settings.Values.Undervolt = UvOff;
    test.Settings.Values.Reserved = 20;
    ExpectSkipped();

    Init(2);
    mProfile.Count = 1;
    mProfile.Entries[0] = (UV_ENTRY){UV_ALL_PACKAGES, {-40, -60}, (uint32_t)-20};
    Resume();
    ExpectStage(S3DiagDone, 0, 0);
    for (size_t i = 0; i < test.Count; ++i) {
        assert(test.Values[i][0] == (UvEncode(-40) | 0x135) && test.Values[i][1] == UvEncode(-60));
        assert(test.SaValue[i] == UvEncode(-20));
    }

    Init(2);
    test.Settings.Values.Undervolt = UvPerSocket;
    test.Settings.Count = 2;
    test.Settings.PackageIds[0] = test.Id[0];
    test.Settings.PackageIds[1] = test.Id[1] + 1;
    test.Settings.Values.Reserved = 20;
    // A per-socket mismatch falls back to the embedded profile defaults.
    Resume();
    ExpectStage(S3DiagDone, 0, 0);
    assert(test.Writes == 6);

    for (size_t count = 1; count <= 4; count *= 2) {
        Init(count);
        test.Settings.Values.Reserved = 20;
        for (size_t i = 0; i < count; i++)
            mProfile.Entries[i] = (UV_ENTRY){test.Id[i], {0, 0}, (uint32_t)(-60 + (int)i)};
        Resume();
        ExpectStage(S3DiagDone, 0, 0);
        // Setup SA overrides the profile SA.
        for (size_t i = 0; i < count; i++) assert(test.SaValue[i] == UvEncode(-20));
        assert(test.FaultCommands == count && test.Writes == count);
        Resume();
        assert(test.FaultCommands == count && test.Writes == count);
    }

    Init(2);
    test.Settings.Values.Undervolt = UvAll;
    test.Settings.Values.Reserved = 20;
    test.SaValue[1] = UV_OVERRIDE;
    Resume();
    ExpectStage(S3DiagProbed, S3DiagPreviousFail, 1);
    assert(test.FaultCommands == 0 && test.Writes == 0);

    Init(2);
    test.Settings.Values.Undervolt = UvAll;
    test.Settings.Values.Reserved = 20;
    test.AbortWrite = 4;
    Resume();
    ExpectStage(S3DiagPrevious, S3DiagApplyFail, 1);
    assert(test.Writes == 8 && !test.SaValue[0] && !test.SaValue[1]);

    // An inconclusive 0x14 readback (0) must not abort the restore: both packages
    // still program SA and re-lock, matching the DXE driver's policy.
    Init(2);
    test.Settings.Values.Undervolt = UvAll;
    test.Settings.Values.Reserved = 20;
    test.UnknownFault = 2;
    Resume();
    ExpectStage(S3DiagDone, 0, 0);
    assert(test.Writes == 6 && test.SaValue[0] == UvEncode(-20) && test.SaValue[1] == UvEncode(-20));
    // The PEIM leaves OC Lock clear so the S3 table replay can still write ratios;
    // the replay's own 0x194 row restores the lock afterwards.
    assert(((test.FlexRatio[0] | test.FlexRatio[1]) & OC_LOCK) == 0);

    // A definite "faults disabled" (2) still blocks the apply.
    Init(2);
    test.Settings.Values.Undervolt = UvAll;
    test.Settings.Values.Reserved = 20;
    test.DefiniteFaultsDisabled = 1;
    Resume();
    ExpectStage(S3DiagPrevious, S3DiagApplyFail, 0);
    assert(test.Writes == 4 && !test.SaValue[0] && !test.SaValue[1]);

    Init(2);
    test.Settings.Values.Undervolt = UvAll;
    test.Settings.Values.Reserved = 20;
    test.RejectFault = 2;
    Resume();
    ExpectStage(S3DiagPrevious, S3DiagApplyFail, 1);
    assert(test.Writes == 10 && !test.SaValue[0] && !test.SaValue[1]);

    Init(2);
    test.NoMp = 1;
    test.Settings.Values.Undervolt = UvAll;
    test.Settings.Values.All[0] = 30;
    test.Settings.Values.Reserved = 20;
    test.RejectFault = 1;
    Resume();
    ExpectStage(S3DiagPrevious, S3DiagApplyFail, 0);
    assert(test.Writes == 4 && test.Values[0][0] == 0x135 && !test.SaValue[0]);

    Init(1);
    test.CoreResetsSa = 1;
    test.SaValue[0] = UvEncode(-20);
    test.Settings.Values.Undervolt = UvAll;
    test.Settings.Values.All[0] = 30;
    test.Settings.Values.Reserved = 20;
    Resume();
    ExpectStage(S3DiagDone, 0, 0);
    assert(test.Writes == 3 && test.SaValue[0] == UvEncode(-20));

    for (int reject = 0; reject <= 1; ++reject) {
        Init(1);
        test.CoreResetsSa = 1;
        test.SaValue[0] = UvEncode(-25);
        test.Settings.Values.Undervolt = UvAll;
        test.Settings.Values.All[0] = 30;
        test.RejectWrite = reject;
        Resume();
        if (reject) ExpectStage(S3DiagPrevious, S3DiagApplyFail, 0);
        else ExpectStage(S3DiagDone, 0, 0);
        assert(test.SaValue[0] == UvEncode(-25) && !test.FaultCommands);
        assert(test.Values[0][0] == (reject ? 0x135 : UvEncode(-30) | 0x135));
    }
}

static void TestSignedOffsets(void)
{
    assert(UvValid(120, 0) && UvValid(-120, 0) && !UvValid(121, 0) && !UvValid(-121, 0));
    assert(UvValid(150, 1) && UvValid(-150, 1) && !UvValid(151, 1) && !UvValid(-151, 1));
    assert(UvValid(60, 2) && UvValid(-60, 2) && !UvValid(61, 2) && !UvValid(-61, 2));
    assert(UvEncode(20) == UINT32_C(0x02800000));
    assert(UvEncode(-20) == UINT32_C(0xFD800000));

    Init(2);
    mProfile.Count = 1;
    mProfile.Entries[0] = (UV_ENTRY){UV_ALL_PACKAGES, {25, 0}, (uint32_t)15};
    Resume();
    ExpectStage(S3DiagDone, 0, 0);
    for (size_t i = 0; i < test.Count; ++i) {
        assert(test.Values[i][0] == (UvEncode(25) | 0x135));
        assert(test.Values[i][1] == 0);
        assert(test.SaValue[i] == UvEncode(15));
    }

    Init(2);
    mProfile.Entries[0] = (UV_ENTRY){test.Id[0], {-40, 150}, (uint32_t)-60};
    mProfile.Entries[1] = (UV_ENTRY){test.Id[1], {120, -150}, (uint32_t)60};
    Resume();
    ExpectStage(S3DiagDone, 0, 0);
    assert(test.Values[0][0] == (UvEncode(-40) | 0x135) && test.Values[0][1] == UvEncode(150));
    assert(test.Values[1][0] == (UvEncode(120) | 0x135) && test.Values[1][1] == UvEncode(-150));
    assert(test.SaValue[0] == UvEncode(-60) && test.SaValue[1] == UvEncode(60));

    static const struct { size_t Domain; int32_t Value; int32_t Sa; } invalid[] = {
        {0, 121, 0}, {1, 151, 0}, {0, 0, 61},
        {0, -121, 0}, {1, -151, 0}, {0, 0, -61},
    };
    for (size_t i = 0; i < sizeof(invalid) / sizeof(invalid[0]); ++i) {
        Init(2);
        mProfile.Entries[1].Mv[invalid[i].Domain] = invalid[i].Value;
        mProfile.Entries[1].Reserved = (uint32_t)invalid[i].Sa;
        ExpectSkipped();
    }
}

int main(void)
{
    TestSavedPowerLimits();
    TestSystemAgent();
    TestSignedOffsets();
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
    test.Settings.Values.Reserved = 20;
    Resume();
    assert(test.SaValue[0] == UvEncode(-20) && test.SaValue[1] == UvEncode(-20));
    assert(test.Writes == 6 && test.Values[1][1] == UvEncode(-30) &&
           test.Values[0][0] == (UvEncode(-60) | 0x135));
    Init(2);
    test.Settings.Values.Undervolt = UvAll;
    test.Settings.Values.All[0] = 100;
    Resume();
    assert(test.Writes == 4 && test.Values[1][0] == (UvEncode(-100) | 0x135));

    Init(2); test.Mode = 0; ExpectSkipped();
    Init(2); test.Mode = 0x12; ExpectSkipped();
    ExpectStage(0, 0, 0); // boot mode gate runs before the page is opened
    Init(2); test.Signature++; ExpectSkipped();
    ExpectStage(0, 0, 0); // CPU identity gate also runs before opening the page
    Init(2); test.Microcode = 1; Resume();
    assert(test.Writes == 4 && test.Values[0][0] == (UvEncode(-50) | 0x135));
    ExpectStage(S3DiagDone, 0, 0);
    Init(2); test.Microcode = 1; test.RejectWrite = 1; Resume();
    assert(test.Writes == 2 && test.Values[0][0] == 0x135);
    ExpectStage(S3DiagPrevious, S3DiagApplyFail, 0);
    Init(2);
    for (size_t i = 0; i < 2; ++i) test.FlexRatio[i] = OC_LOCK;
    Resume();
    assert(((test.FlexRatio[0] | test.FlexRatio[1]) & OC_LOCK) == 0 &&
           test.Writes == 4); // the cleared lock stays clear for the S3 replay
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
    Init(2); Resume();
    // Page lookup is fail-closed without a HOB list and uses runtime/ACPI-NVS memory HOBs otherwise.
    static const PEI_SERVICES noHobs = {.LocatePpi = Locate, .GetBootMode = GetMode};
    const PEI_SERVICES *local = &noHobs;
    assert(PageInRamHobs(&local, (uintptr_t)diagPage) == 0);
    _Alignas(4096) uint8_t blank[S3_DIAG_PAGE_SIZE] = {0};
    // With a HOB list only RuntimeServicesData/ACPI-NVS memory HOBs are accepted.
    static const PEI_SERVICES withHobs = {.LocatePpi = Locate, .GetBootMode = GetMode, .GetHobList = GetHobs};
    const PEI_SERVICES *hobServices = &withHobs;
    _Alignas(8) uint8_t hobs[sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB) + sizeof(HOB_HEADER)];
    MEMORY_HOB *memory = (void *)(hobs + sizeof(HANDOFF_HOB));
    HOB_HEADER *hobsEnd = (void *)(hobs + sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB));
    MakeHandoff(hobs, sizeof(hobs), hobsEnd);
    *memory = (MEMORY_HOB){.Header = {.Type = 0x0002, .Length = sizeof(MEMORY_HOB)},
        .Base = (uintptr_t)blank, .Length = sizeof(blank), .MemoryType = 6};
    *hobsEnd = (HOB_HEADER){.Type = 0xFFFF, .Length = sizeof(HOB_HEADER)};
    mockHobList = hobs;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    memory->Base = (uintptr_t)diagPage;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 1);
    memory->MemoryType = 7; // ordinary system memory is not a diagnostics reservation
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    memory->MemoryType = 6;

    // A safe resource HOB permits the allocation, while any protected/MMIO overlap denies it.
    _Alignas(8) uint8_t conflictHobs[
        sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB) + sizeof(RESOURCE_HOB) + sizeof(HOB_HEADER)];
    MEMORY_HOB *conflictMemory = (void *)(conflictHobs + sizeof(HANDOFF_HOB));
    RESOURCE_HOB *conflictResource = (void *)(conflictHobs + sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB));
    HOB_HEADER *conflictEnd = (void *)(conflictHobs + sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB) + sizeof(RESOURCE_HOB));
    MakeHandoff(conflictHobs, sizeof(conflictHobs), conflictEnd);
    *conflictMemory = (MEMORY_HOB){.Header = {.Type = 0x0002, .Length = sizeof(MEMORY_HOB)},
        .Base = (uintptr_t)diagPage, .Length = sizeof(diagPage), .MemoryType = 6};
    *conflictResource = (RESOURCE_HOB){.Header = {.Type = 0x0003, .Length = sizeof(RESOURCE_HOB)},
        .ResourceType = 0, .ResourceAttribute = RESOURCE_ATTRIBUTE_USABLE,
        .PhysicalStart = (uintptr_t)diagPage, .ResourceLength = sizeof(diagPage)};
    *conflictEnd = (HOB_HEADER){.Type = 0xFFFF, .Length = sizeof(HOB_HEADER)};
    mockHobList = conflictHobs;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 1);
    conflictResource->ResourceAttribute = 1; // initialized bit missing
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    conflictResource->ResourceAttribute = RESOURCE_ATTRIBUTE_USABLE | 0x80U; // read-protected
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    conflictResource->ResourceAttribute = RESOURCE_ATTRIBUTE_USABLE;
    conflictResource->ResourceType = 1; // MMIO is not RAM
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    conflictResource->ResourceType = 0;
    conflictResource->PhysicalStart = (uintptr_t)diagPage + S3_DIAG_PAGE_SIZE / 2; // partial MMIO overlap
    conflictResource->ResourceType = 1;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    conflictResource->ResourceType = 0;

    // A malformed short resource HOB fails closed instead of being ignored.
    RESOURCE_HOB savedResource = *conflictResource;
    conflictResource->Header.Length = sizeof(HOB_HEADER);
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    *conflictResource = savedResource;

    // EfiEndOfHobList bounds the walk; a missing/corrupt terminator fails closed.
    *conflictEnd = (HOB_HEADER){.Type = 0xFFFE, .Length = sizeof(HOB_HEADER)};
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    *conflictEnd = (HOB_HEADER){.Type = 0xFFFF, .Length = sizeof(HOB_HEADER) + 8};
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    *conflictEnd = (HOB_HEADER){.Type = 0xFFFF, .Length = sizeof(HOB_HEADER)};
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 1);
    HANDOFF_HOB *conflictHandoff = (HANDOFF_HOB *)conflictHobs;
    uint64_t savedFreeBottom = conflictHandoff->FreeMemoryBottom;
    conflictHandoff->FreeMemoryBottom = (uintptr_t)conflictEnd; // terminator header no longer fits
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    conflictHandoff->FreeMemoryBottom = savedFreeBottom;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 1);

    // A resource descriptor2 (0x000D) describing the same range as MMIO or
    // restricted memory (WP/RP/RO) also denies access; its 56-byte layout is required.
    _Alignas(8) uint8_t descriptor2Hobs[
        sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB) + sizeof(RESOURCE_HOB2) + sizeof(HOB_HEADER)];
    MEMORY_HOB *descriptor2Memory = (void *)(descriptor2Hobs + sizeof(HANDOFF_HOB));
    RESOURCE_HOB2 *descriptor2Resource =
        (void *)(descriptor2Hobs + sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB));
    HOB_HEADER *descriptor2End =
        (void *)(descriptor2Hobs + sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB) + sizeof(RESOURCE_HOB2));
    MakeHandoff(descriptor2Hobs, sizeof(descriptor2Hobs), descriptor2End);
    *descriptor2Memory = (MEMORY_HOB){.Header = {.Type = 0x0002, .Length = sizeof(MEMORY_HOB)},
        .Base = (uintptr_t)diagPage, .Length = sizeof(diagPage), .MemoryType = 10};
    *descriptor2Resource = (RESOURCE_HOB2){
        .Base = {.Header = {.Type = 0x000D, .Length = sizeof(RESOURCE_HOB2)},
            .ResourceType = 1, .ResourceAttribute = RESOURCE_ATTRIBUTE_USABLE,
            .PhysicalStart = (uintptr_t)diagPage, .ResourceLength = sizeof(diagPage)},
        .MemoryAttributes = 0};
    *descriptor2End = (HOB_HEADER){.Type = 0xFFFF, .Length = sizeof(HOB_HEADER)};
    mockHobList = descriptor2Hobs;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    descriptor2Resource->Base.ResourceType = 0;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 1);
    descriptor2Resource->MemoryAttributes = 0x2000; // EFI_MEMORY_RP
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    descriptor2Resource->MemoryAttributes = 0x20000; // EFI_MEMORY_RO
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    descriptor2Resource->MemoryAttributes = 0x1000; // EFI_MEMORY_WP
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    descriptor2Resource->MemoryAttributes = 0;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 1);

    // A truncated 48-byte descriptor2 must fail closed rather than be misread.
    _Alignas(8) uint8_t shortDescriptor2Hobs[
        sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB) + sizeof(RESOURCE_HOB) + sizeof(HOB_HEADER)];
    MEMORY_HOB *shortMemory = (void *)(shortDescriptor2Hobs + sizeof(HANDOFF_HOB));
    RESOURCE_HOB *shortResource = (void *)(shortDescriptor2Hobs + sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB));
    HOB_HEADER *shortEnd = (void *)(shortDescriptor2Hobs + sizeof(HANDOFF_HOB) +
        sizeof(MEMORY_HOB) + sizeof(RESOURCE_HOB));
    MakeHandoff(shortDescriptor2Hobs, sizeof(shortDescriptor2Hobs), shortEnd);
    *shortMemory = *descriptor2Memory;
    *shortResource = (RESOURCE_HOB){.Header = {.Type = 0x000D, .Length = sizeof(RESOURCE_HOB)},
        .ResourceType = 0, .ResourceAttribute = RESOURCE_ATTRIBUTE_USABLE,
        .PhysicalStart = (uintptr_t)diagPage, .ResourceLength = sizeof(diagPage)};
    *shortEnd = (HOB_HEADER){.Type = 0xFFFF, .Length = sizeof(HOB_HEADER)};
    mockHobList = shortDescriptor2Hobs;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);

    // A Resource HOB describing ordinary System RAM never reserves the page for
    // the DXE diagnostic allocation: a stale variable must not pass this check.
    _Alignas(8) uint8_t resourceOnlyHobs[
        sizeof(HANDOFF_HOB) + sizeof(RESOURCE_HOB) + sizeof(HOB_HEADER)];
    RESOURCE_HOB *resourceOnly = (void *)(resourceOnlyHobs + sizeof(HANDOFF_HOB));
    HOB_HEADER *resourceOnlyEnd = (void *)(resourceOnlyHobs + sizeof(HANDOFF_HOB) + sizeof(RESOURCE_HOB));
    MakeHandoff(resourceOnlyHobs, sizeof(resourceOnlyHobs), resourceOnlyEnd);
    *resourceOnly = (RESOURCE_HOB){.Header = {.Type = 0x0003, .Length = sizeof(RESOURCE_HOB)},
        .ResourceType = 0, .ResourceAttribute = RESOURCE_ATTRIBUTE_USABLE,
        .PhysicalStart = (uintptr_t)diagPage, .ResourceLength = sizeof(diagPage)};
    *resourceOnlyEnd = (HOB_HEADER){.Type = 0xFFFF, .Length = sizeof(HOB_HEADER)};
    mockHobList = resourceOnlyHobs;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    assert(OpenDiag(&hobServices) == NULL);
    resourceOnly->PhysicalStart = (uintptr_t)diagPage + S3_DIAG_PAGE_SIZE / 2;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    resourceOnly->PhysicalStart = (uintptr_t)diagPage;
    resourceOnly->ResourceType = 1; // MMIO
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);
    resourceOnly->ResourceType = 0;
    resourceOnly->ResourceAttribute = RESOURCE_ATTRIBUTE_USABLE | 0x80U; // read-protected
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 0);

    // EFI_HOB_TYPE_UNUSED (0xFFFE) is a valid placeholder and must not stop the walk.
    _Alignas(8) uint8_t unusedHobs[
        sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB) + sizeof(HOB_HEADER) + sizeof(MEMORY_HOB) + sizeof(HOB_HEADER)];
    MEMORY_HOB *firstMemory = (void *)(unusedHobs + sizeof(HANDOFF_HOB));
    HOB_HEADER *unused = (void *)(unusedHobs + sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB));
    MEMORY_HOB *secondMemory = (void *)(unusedHobs + sizeof(HANDOFF_HOB) + sizeof(MEMORY_HOB) + sizeof(HOB_HEADER));
    HOB_HEADER *unusedEnd = (void *)(unusedHobs + sizeof(HANDOFF_HOB) + 2 * sizeof(MEMORY_HOB) + sizeof(HOB_HEADER));
    MakeHandoff(unusedHobs, sizeof(unusedHobs), unusedEnd);
    *firstMemory = (MEMORY_HOB){.Header = {.Type = 0x0002, .Length = sizeof(MEMORY_HOB)},
        .Base = (uintptr_t)blank, .Length = sizeof(blank), .MemoryType = 6};
    *unused = (HOB_HEADER){.Type = 0xFFFE, .Length = sizeof(HOB_HEADER)};
    *secondMemory = (MEMORY_HOB){.Header = {.Type = 0x0002, .Length = sizeof(MEMORY_HOB)},
        .Base = (uintptr_t)diagPage, .Length = sizeof(diagPage), .MemoryType = 10};
    *unusedEnd = (HOB_HEADER){.Type = 0xFFFF, .Length = sizeof(HOB_HEADER)};
    mockHobList = unusedHobs;
    assert(PageInRamHobs(&hobServices, (uintptr_t)diagPage) == 1);
    mockHobList = &diagHobs;
    // A corrupted diagnostic page address or attribute set must not be dereferenced.
    Init(2); test.DiagAddress = (uintptr_t)diagPage + 1; Resume();
    assert(test.Writes == 4 && diagPage[S3_DIAG_STAGE_OFFSET] == 0);
    Init(2); test.DiagAddress = (uintptr_t)diagPage + S3_DIAG_PAGE_SIZE; Resume();
    assert(test.Writes == 4 && diagPage[S3_DIAG_STAGE_OFFSET] == 0);
    Init(2); test.DiagAttributes = EFI_VARIABLE_BOOTSERVICE_ACCESS; Resume();
    assert(test.Writes == 4 && diagPage[S3_DIAG_STAGE_OFFSET] == 0);
    Init(2); test.DiagToken ^= 1; Resume();
    assert(test.Writes == 4 && diagPage[S3_DIAG_STAGE_OFFSET] == 0);
    Init(2); test.Settings.Version++; ExpectSkipped();
    ExpectStage(S3DiagResume, S3DiagSettingsFail, 0);
    Init(2); test.Settings.Values.Enabled = 0; ExpectSkipped();
    ExpectStage(S3DiagResume, 0, 0); // deliberately disabled, not a failure
    Init(2); test.Settings.Values.Undervolt = UvOff; ExpectSkipped();
    ExpectStage(S3DiagResume, 0, 0);
    Init(2); test.Settings.Values.Reserved = 1; Resume();
    assert(test.Writes == 6);
    ExpectStage(S3DiagDone, 0, 0);
    Init(2); test.Id[1] = test.Id[0]; ExpectSkipped();
    ExpectStage(S3DiagPackages, S3DiagProbeFail, 1);
    Init(2); mProfile.Count = 4; ExpectSkipped();
    ExpectStage(S3DiagSettings, S3DiagPackagesFail, 1);
    Init(2); mProfile.Entries[1].Mv[1] = -151; ExpectSkipped();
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
    assert(test.Writes == 4 && test.Values[1][0] == (UvEncode(-40) | 0x135) &&
           test.Values[0][1] == UvEncode(-20));
    return 0;
}
