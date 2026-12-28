/* Per-package adaptive offsets. Match CPUID x2APIC package IDs, never enumeration order. */
/* Fixed VCCIN setpoint carried by Bug FIVR, in 1/1024 V units. */
#define UvVccinMinimum UINT32_C(0x667)
#define UvVccinMaximum UINT32_C(0x867)
typedef struct {
    char Magic[16];
    uint32_t Count;
    UV_ENTRY Entries[MAX_SOCKETS];
    uint32_t Reserved[2];
} UV_CONFIG;

_Static_assert(sizeof(UV_ENTRY) == 16 && sizeof(UV_CONFIG) == 92, "Invalid FFS voltage profile layout");
#ifdef TURBO_UNLOCK_TEST
static volatile UV_CONFIG mUvConfig = {"SLIMRG_UV_CFG03", 0, {{0,{0,0},0}}, {0,0}};
#else
static const volatile UV_CONFIG mUvConfig = {"SLIMRG_UV_CFG03", 0, {{0,{0,0},0}}, {0,0}};
#endif
static int UvVccinValid(uint32_t setpoint)
{
    return setpoint >= UvVccinMinimum && setpoint <= UvVccinMaximum;
}

static uint32_t UvVccinMillivolts(uint32_t setpoint)
{
    return (setpoint * 1000u + 512u) / 1024u;
}

static uint32_t UvEffectiveVccin(const SETUP_SETTINGS *settings)
{
    uint16_t manual = SetupWord(settings->Vccin);
    if (settings->BugFivr && manual != 0) return manual;
    // Older Setup records could enable Bug FIVR without saving a setpoint.
    return mUvConfig.Reserved[0] ? mUvConfig.Reserved[1] : 0;
}

static int UvProbe(SOCKET *socket)
{
    uint32_t setpoint = UvEffectiveVccin(&mSetupBoot);
    if ((setpoint != 0 || mUvConfig.Reserved[0]) && !UvVccinValid(setpoint)) return 0;

    socket->UvBugFivr = 0;
    socket->UvVccin = 0;
    socket->SvidAttempted = 0;
    socket->UvSaRequested = 0;
    if (mSetupBoot.Values.Undervolt == UvOff ||
        (mSetupBoot.Values.Undervolt == UvPerSocket && mSetupSocketMismatch)) return 1;
    socket->UvSaRequested = -(int32_t)mSetupBoot.Values.Reserved;
    if (mUvConfig.Count) {
        if (mUvConfig.Count > MAX_SOCKETS || !UvPackageId(&socket->UvPackageId)) return 0;
        size_t matches = 0;
        for (size_t i = 0; i < mUvConfig.Count; ++i) {
            if (mUvConfig.Entries[i].Id != socket->UvPackageId) continue;
            ++matches;
            int32_t sa = (int32_t)mUvConfig.Entries[i].Reserved;
            if (sa < -SETUP_SA_LIMIT || sa > 0) return 0; /* SA is clamped */
            socket->UvSaRequested = sa;
            for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) {
                int32_t mv = mUvConfig.Entries[i].Mv[d];
                if (!UvValid(mv, d)) return 0;
                socket->UvRequested[d] = mv;
            }
        }
        if (matches != 1) return 0;
    }
    const uint8_t *offsets = NULL;
    if (mSetupBoot.Values.Undervolt == UvAll) offsets = mSetupBoot.Values.All;
    else if (mSetupBoot.Values.Undervolt == UvPerSocket) {
        for (size_t i = 0; i < mSetupBoot.Count; ++i)
            if (mSetupBoot.PackageIds[i] == socket->UvPackageId) offsets = mSetupBoot.Values.Socket[i];
    }
    if (offsets != NULL)
        for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) {
            int32_t mv = -(int32_t)offsets[d];
            if (!UvValid(mv, d)) return 0;
            if (mv) socket->UvRequested[d] = mv;
        }
    if (mSetupBoot.Values.Reserved) socket->UvSaRequested = -(int32_t)mSetupBoot.Values.Reserved;
    if (setpoint != 0) {
        socket->UvBugFivr = 1;
        socket->UvVccin = setpoint;
    }
    return 1;
}
static int UvTopologyValid(const TOPOLOGY *topology)
{
    if (mSetupBoot.Values.Undervolt != UvImage || !mUvConfig.Count) return 1;
    if (mUvConfig.Count != topology->Count) return 0;
    for (size_t i = 0; i < topology->Count; ++i)
        for (size_t j = 0; j < i; ++j)
            if (topology->Sockets[i].UvPackageId == topology->Sockets[j].UvPackageId) return 0;
    return 1;
}
/* Same exchange as UvCommand, but records the command for the boot report. */
static UV_COMMAND_STATUS UvTrack(SOCKET *socket, uint32_t domain, uint32_t command, uint32_t payload,
    uint32_t *result)
{
    uint8_t completion = 0;
    UV_COMMAND_STATUS status = UvExchange(domain, command, payload, result, &completion);
    socket->UvFailure = status;
    socket->UvFailureCommand = (uint8_t)command;
    socket->UvCompletion = completion;
    return status;
}
static int UvCommand(SOCKET *socket, uint32_t domain, uint32_t command,
    uint32_t payload, uint32_t *result)
{
    uint8_t completion = 0;
    UV_COMMAND_STATUS status = UvExchange(domain, command, payload, result, &completion);
    if (socket != NULL) {
        socket->UvFailure = status;
        socket->UvCompletion = completion;
        socket->UvFailureCommand = (uint8_t)command;
    }
    return status == UvCommandOk;
}
/* A rejected SVID setpoint leaves the package without its VCCIN value. Reboot
   once per power cycle to retry from a clean PCU state; a success clears the
   marker so a later failure may reset again. Runs on the BSP only. */
static const EFI_GUID mSvidResetGuid =
    {0x3B7E1C42, 0x9A64, 0x4D0E, {0x8B, 0x51, 0xC2, 0x17, 0x6E, 0x93, 0x44, 0x28}};
static const CHAR16 mSvidResetName[] = {'X','V','3','S','v','i','d','R','e','t','r','y',0};
static EFI_RUNTIME_SERVICES *mRuntime;

static int SvidResetMarker(uint8_t *value)
{
    *value = 0;
    if (mRuntime == NULL || mRuntime->GetVariable == NULL) return 0;
    uint32_t attributes = 0;
    size_t size = 1;
    return mRuntime->GetVariable(mSvidResetName, &mSvidResetGuid, &attributes, &size, value) == EFI_SUCCESS;
}

static void SvidResetOnce(void)
{
    uint8_t marker = 0;
    if (SvidResetMarker(&marker) && marker != 0) return;
    marker = 1;
    if (mRuntime == NULL || mRuntime->SetVariable == NULL ||
        mRuntime->SetVariable(mSvidResetName, &mSvidResetGuid,
            EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS, 1, &marker) != EFI_SUCCESS) return;
#ifndef TURBO_UNLOCK_TEST
    /* Cold reset through the chipset reset control register. */
    __asm__ volatile("outb %0, %w1" : : "a"((uint8_t)0x02), "Nd"((uint16_t)0xCF9));
    __asm__ volatile("outb %0, %w1" : : "a"((uint8_t)0x0E), "Nd"((uint16_t)0xCF9));
#endif
}

static void SvidResetClear(void)
{
    uint8_t marker = 0;
    if (!SvidResetMarker(&marker) || marker == 0) return;
    if (mRuntime == NULL || mRuntime->SetVariable == NULL) return;
    mRuntime->SetVariable(mSvidResetName, &mSvidResetGuid,
        EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS, 0, NULL);
}

/* Set domain overrides before the SVID setpoint. OC Lock remains a separate step. */
static STAGE UvBugFivr(SOCKET *socket)
{
    uint32_t caps0, caps2, response;
    if (!UvCommand(socket, 0, 0x01, 0, &caps0) ||
        !UvCommand(socket, 2, 0x01, 0, &caps2)) {
        socket->FivrDetail = 1;
        return MailboxError;
    }
    static const uint32_t fivrDomains[3] = {2, 0, 3};
    for (size_t i = 0; i < 3; ++i)
        if (UvTrack(socket, fivrDomains[i], 0x10, 0, &socket->UvFivrPrevious[i]) != UvCommandOk) {
            socket->FivrDetail = 2;
            return UvWriteFailed;
        }
    socket->UvFivrChanged = 1; // a rollback must restore these domains
    if (!UvCommand(socket, 2, 0x11, UINT32_C(0xFEA00000) | (caps2 & 0xFF), &response) ||
        !UvCommand(socket, 0, 0x11, UINT32_C(0xFF400000) | (caps0 & 0xFF), &response) ||
        !UvCommand(socket, 3, 0x11, UINT32_C(0xFE000000), &response)) {
        socket->FivrDetail = 3;
        return UvWriteFailed;
    }
    /* v3x4 enables the FIVR overrides before the SVID setpoint: without them the PCU
       rejects the SVID write on this platform. */
    /* Bit 0 keeps FIVR faults (OVP/OCP) enabled; bit 1 is efficiency management.
       A single write avoids the second command clearing the fault-enable bit. */
    if (!UvCommand(socket, 0, 0x15, FIVR_FAULTS_ENABLE, &response)) {
        socket->FivrDetail = 4;
        return UvWriteFailed;
    }
    /* The 0x14 readback is experimental. On this platform it answers 2 even after
       the successful 0x15 enable write, so it is diagnostic only: it must not drop
       the overclock, and the protection is requested by the write above. */
    UvCommand(socket, 0, 0x14, 0, &response);
    if (socket->UvSaRequested != 0) {
        uint32_t previous;
        if (UvTrack(socket, 3, 0x10, 0, &previous) != UvCommandOk) {
            socket->FivrDetail = 5;
            return UvWriteFailed;
        }
        uint32_t target = (previous & ~UV_MASK) | UvEncode(socket->UvSaRequested);
        if (target != previous) {
            if (UvTrack(socket, 3, 0x11, target, &response) != UvCommandOk) {
                socket->FivrDetail = 6;
                return UvWriteFailed;
            }
            if (UvTrack(socket, 3, 0x10, 0, &response) != UvCommandOk) {
                socket->FivrDetail = 5;
                return UvWriteFailed;
            }
            if (((response ^ target) & UV_VERIFY_MASK) != 0) {
                socket->FivrDetail = 7; /* SA readback differs from the written value */
                socket->UvCompletion = (uint8_t)(response >> 24);
                return UvWriteFailed;
            }
        }
    }
    /* The PCU can reject the first SVID write after a cold boot (0x02); it applies
       on retry, so the same idempotent request is repeated a bounded number of times. */
    socket->SvidAttempted = 1;
    STAGE svid = UvWriteFailed;
    for (size_t attempt = 0; attempt < 3 && svid != Applied; ++attempt) {
        if (UvCommand(socket, 0, 0x13, UINT32_C(0x80000000) | socket->UvVccin, &response)) svid = Applied;
        else if (socket->UvFailure != UvRejected || socket->UvCompletion != 0x02) {
            socket->FivrDetail = 8;
            break;
        }
    }
    // Runtime services must not run on an AP: the BSP handles the reset later.
    if (svid != Applied) socket->SvidResetRequested = 1;
    return svid;
}
/* Pin max = min, clamped to this SKU's fused ceiling instead of a fixed 29. */
static STAGE UvLockUncore(SOCKET *socket)
{
    uint64_t uncore = ReadMsr(MSR_UNCORE_RATIO_LIMIT);
    uint64_t ceiling = uncore & 0x7F;
    if (ceiling == 0) return Applied;
    uint64_t ratio = ceiling < UINT64_C(0x1E) ? ceiling : UINT64_C(0x1E);
    uint64_t locked = (uncore & ~UINT64_C(0xFFFF)) | ratio << 8 | ratio;
    /* The S3 table needs the locked value even when it is already in place,
       otherwise the platform resets the ring on resume. */
    socket->UvUncore = uncore;
    socket->UvUncoreTarget = locked;
    socket->UvUncoreChanged = 1;
    if ((uncore & 0xFFFF) != (locked & 0xFFFF)) {
        socket->Changed = 1;
        WriteMsr(MSR_UNCORE_RATIO_LIMIT, locked);
        if (ReadMsr(MSR_UNCORE_RATIO_LIMIT) != locked) return UvWriteFailed;
    }
    return Applied;
}
static int UvFivrRestore(SOCKET *socket)
{
    static const uint32_t fivrDomains[3] = {2, 0, 3};
    int ok = 1;
    if (!socket->UvFivrChanged) return 1;
    for (size_t i = 0; i < 3; ++i) {
        uint32_t response;
        if (!UvCommand(NULL, fivrDomains[i], 0x11, socket->UvFivrPrevious[i], &response) ||
            !UvCommand(NULL, fivrDomains[i], 0x10, 0, &response) ||
            ((response ^ socket->UvFivrPrevious[i]) & UV_VERIFY_MASK) != 0) ok = 0;
    }
    if (ok) socket->UvFivrChanged = 0;
    return ok;
}
static int UvRestore(SOCKET *socket)
{
    // A restore attempt must not replace the original failure in the report.
    int ok = 1;
    for (size_t i = UV_DOMAIN_COUNT; i != 0; --i) {
        size_t n = i - 1;
        if ((socket->UvChanged & (1U << n)) == 0) continue;
        uint32_t domain = mUvDomains[n], previous = socket->UvPrevious[n], current;
        if (UvCommand(NULL, domain, 0x10, 0, &current) && ((current ^ previous) & UV_VERIFY_MASK) == 0) continue;
        if (!UvCommand(NULL, domain, 0x11, previous, &current) ||
            !UvCommand(NULL, domain, 0x10, 0, &current) ||
            ((current ^ previous) & UV_VERIFY_MASK) != 0) ok = 0;
    }
    if (socket->UvUncoreChanged) {
        WriteMsr(MSR_UNCORE_RATIO_LIMIT, socket->UvUncore);
        if (ReadMsr(MSR_UNCORE_RATIO_LIMIT) != socket->UvUncore) ok = 0;
    }
    // Core/Cache programming can also reset an existing SA offset.
    if ((socket->UvSaChanged || socket->UvChanged) && !socket->UvFivrChanged) {
        uint32_t value;
        if (!UvCommand(NULL, 3, 0x10, 0, &value)) ok = 0;
        else if (((value ^ socket->UvSaPrevious) & UV_VERIFY_MASK) != 0 &&
            (!UvCommand(NULL, 3, 0x11, socket->UvSaPrevious, &value) ||
             !UvCommand(NULL, 3, 0x10, 0, &value) ||
             ((value ^ socket->UvSaPrevious) & UV_VERIFY_MASK) != 0)) ok = 0;
    }
    socket->UvSaChanged = 0;
    // Undo the Bug FIVR domain overrides last, so the original values win.
    if (!UvFivrRestore(socket)) ok = 0;
    return ok;
}
static STAGE UvApply(SOCKET *socket)
{
    for (size_t i = 0; i < UV_DOMAIN_COUNT; ++i) {
        if (!socket->UvRequested[i]) continue;
        socket->UvFailureDomain = (uint8_t)i;
        socket->UvFailure = UvExchange(mUvDomains[i], 0x10, 0, &socket->UvPrevious[i], &socket->UvCompletion);
        if (socket->UvFailure != UvCommandOk) return UvReadFailed;
        if (socket->UvPrevious[i] & UV_OVERRIDE) return UvModeUnsupported;
    }
    /* Save SA before any Core/Cache write, even when SA is left unchanged. */
    int saveSa = socket->UvSaRequested != 0;
    for (size_t i = 0; i < UV_DOMAIN_COUNT; ++i) saveSa |= socket->UvRequested[i] != 0;
    if (saveSa) {
        socket->UvFailureDomain = 3;
        if (!UvCommand(socket, 3, 0x10, 0, &socket->UvSaPrevious)) return UvReadFailed;
        if (socket->UvSaPrevious & UV_OVERRIDE) return UvModeUnsupported;
    }
    for (size_t i = 0; i < UV_DOMAIN_COUNT; ++i) {
        if (!socket->UvRequested[i]) continue;
        uint32_t target = (socket->UvPrevious[i] & ~UV_MASK) | UvEncode(socket->UvRequested[i]);
        if (target == socket->UvPrevious[i]) continue;
        uint32_t current;
        socket->UvFailureDomain = (uint8_t)i;
        socket->UvFailure = UvProgramOffset(i, target, &socket->UvChanged, &socket->UvCompletion);
        if (socket->UvFailure != UvCommandOk) return UvWriteFailed;
        socket->UvFailure = UvExchange(mUvDomains[i], 0x10, 0, &current, &socket->UvCompletion);
        // Verify the adaptive mode and offset. The other fields can carry live values.
        if (socket->UvFailure != UvCommandOk || ((current ^ target) & UV_VERIFY_MASK) != 0) return UvReadbackFailed;
    }
    if (socket->UvSaRequested || socket->UvChanged) {
        socket->UvFailureDomain = 3;
        uint32_t response;
        if (!UvCommand(socket, 3, 0x10, 0, &response)) return UvReadFailed;
        if (response & UV_OVERRIDE) return UvModeUnsupported;
        uint32_t offset = socket->UvSaRequested ? UvEncode(socket->UvSaRequested) : socket->UvSaPrevious & UV_MASK;
        uint32_t saTarget = (response & ~UV_MASK) | offset;
        if (saTarget != response) {
            // Dispatch can time out immediately after the write.
            socket->UvSaChanged = 1;
            if (!UvCommand(socket, 3, 0x11, saTarget, &response)) {
                if (socket->UvFailure == UvBusyBefore) socket->UvSaChanged = 0;
                return UvWriteFailed;
            }
            if (!UvCommand(socket, 3, 0x10, 0, &response) ||
                ((response ^ saTarget) & UV_VERIFY_MASK) != 0) return UvReadbackFailed;
        }
    }
    return Applied;
}
