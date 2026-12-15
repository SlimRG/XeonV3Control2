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
static int UvProbe(SOCKET *socket)
{
    uint32_t flags = mUvConfig.Reserved[0], setpoint = mUvConfig.Reserved[1];
    socket->UvBugFivr = 0;
    socket->UvVccin = 0;
    if (mSetupBoot.Values.Undervolt != UvImage) {
        const uint8_t *offsets = NULL;
        if (mSetupBoot.Values.Undervolt == UvAll) offsets = mSetupBoot.Values.All;
        else if (mSetupBoot.Values.Undervolt == UvPerSocket && !mSetupSocketMismatch) {
            for (size_t i = 0; i < mSetupBoot.Count; ++i)
                if (mSetupBoot.PackageIds[i] == socket->UvPackageId) offsets = mSetupBoot.Values.Socket[i];
        }
        if (offsets != NULL)
            for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) socket->UvRequested[d] = -(int32_t)offsets[d];
        return 1;
    }
    if ((flags & ~1U) != 0) return 0;
    if (flags) {
        if (setpoint < UvVccinMinimum || setpoint > UvVccinMaximum) return 0;
        socket->UvBugFivr = 1;
        socket->UvVccin = setpoint;
    } else if (setpoint != 0) {
        return 0;
    }
    if (!mUvConfig.Count) return 1;
    if (mUvConfig.Count > MAX_SOCKETS || !UvPackageId(&socket->UvPackageId)) return 0;
    size_t matches = 0;
    for (size_t i = 0; i < mUvConfig.Count; ++i) {
        if (mUvConfig.Entries[i].Id != socket->UvPackageId) continue;
        ++matches;
        if (mUvConfig.Entries[i].Reserved != 0) return 0;
        for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) {
            int32_t mv = mUvConfig.Entries[i].Mv[d];
            if (!UvValid(mv, d)) return 0;
            socket->UvRequested[d] = mv;
        }
    }
    return matches == 1;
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
/* Bug FIVR order as in ser8989's driver: package capabilities, the three FIVR
   parameter writes, then the SVID setpoint. OC Lock and the ratio stay ours. */
/* A rejected SVID setpoint leaves the package without its VCCIN value. Reboot
   once per power cycle to retry from a clean PCU state; a success clears the
   marker so a later failure may reset again. */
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
    mRuntime->SetVariable(mSvidResetName, &mSvidResetGuid,
        EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS, 0, NULL);
}

static STAGE UvBugFivr(SOCKET *socket)
{
    uint32_t caps0, caps2, response;
    if (!UvCommand(socket, 0, 0x01, 0, &caps0) ||
        !UvCommand(socket, 2, 0x01, 0, &caps2)) return MailboxError;
    if (!UvCommand(socket, 2, 0x11, UINT32_C(0xFEA00000) | (caps2 & 0xFF), &response) ||
        !UvCommand(socket, 0, 0x11, UINT32_C(0xFF400000) | (caps0 & 0xFF), &response) ||
        !UvCommand(socket, 3, 0x11, UINT32_C(0xFE000000), &response)) return UvWriteFailed;
    /* v3x4 enables the FIVR overrides before the SVID setpoint: without them the PCU
       rejects the SVID write on this platform. */
    if (!UvCommand(socket, 0, 0x15, 1, &response) ||
        !UvCommand(socket, 0, 0x15, 2, &response)) return UvWriteFailed;
    /* The PCU can reject the first SVID write after a cold boot (0x02); it applies
       on retry, so the same idempotent request is repeated a bounded number of times. */
    STAGE svid = UvWriteFailed;
    for (size_t attempt = 0; attempt < 3 && svid != Applied; ++attempt) {
        if (UvCommand(socket, 0, 0x13, UINT32_C(0x80000000) | socket->UvVccin, &response)) svid = Applied;
        else if (socket->UvFailure != UvRejected) break;
    }
    if (svid != Applied) {
        SvidResetOnce();
        return UvWriteFailed;
    }
    SvidResetClear();
    /* Same 0x620 write as ser8989: fix max and min uncore ratio. */
    uint64_t uncore = ReadMsr(MSR_UNCORE_RATIO_LIMIT);
    if (uncore != UINT64_C(0x1D1D)) {
        socket->UvUncore = uncore;
        socket->UvUncoreChanged = 1;
        socket->Changed = 1;
        WriteMsr(MSR_UNCORE_RATIO_LIMIT, UINT64_C(0x1D1D));
    }
    return Applied;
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
    return ok;
}
static STAGE UvApply(SOCKET *socket)
{
    /* A zero offset leaves the original value unchanged. */
    for (size_t i = 0; i < UV_DOMAIN_COUNT; ++i) {
        if (!socket->UvRequested[i]) continue;
        socket->UvFailureDomain = (uint8_t)i;
        socket->UvFailure = UvExchange(mUvDomains[i], 0x10, 0, &socket->UvPrevious[i], &socket->UvCompletion);
        if (socket->UvFailure != UvCommandOk) return UvReadFailed;
        if (socket->UvPrevious[i] & UV_OVERRIDE) return UvModeUnsupported;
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
    return Applied;
}
