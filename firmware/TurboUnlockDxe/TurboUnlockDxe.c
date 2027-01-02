#include "Uefi.h"
#include "SetupSettings.h"
#include "VoltageMailbox.h"
#include "BootBadge.h"
#include "qrcodegen/qrcodegen.h"

#define MSR_UNCORE_RATIO_LIMIT UINT32_C(0x620)
#define MSR_TURBO_RATIO_LIMIT UINT32_C(0x1AD)
#define USE_RATIO_OVERRIDE (UINT64_C(1) << 63)

_Static_assert(MAX_SOCKETS == SETUP_SOCKET_LIMIT, "Matching setup topology limit");

typedef enum {
    NotRun, UnsupportedCpu, MicrocodeLoaded, OcLocked, TurboUnavailable, RatioReadOnly, MailboxBusy,
    MailboxError, InvalidRatio, Ready, DispatchFailed, StateChanged, ReadbackFailed,
    UvReadFailed, UvModeUnsupported, UvWriteFailed, UvReadbackFailed, FivrWriteFailed,
    Applied,
    Restored, RestoreFailed
} STAGE;

typedef struct {
    size_t Processor;
    uint32_t Package;
    CORE Cores[MAX_CORES];
    size_t CoreCount;
    uint32_t Signature;
    uint32_t Microcode;
    uint8_t Ratio;
    uint8_t ChecksRead;
    uint8_t Locked;
    uint8_t Changed;
    uint8_t UvChanged;
    uint8_t UvFailureDomain, UvCompletion, UvFailureCommand, FivrDetail;
    UV_COMMAND_STATUS UvFailure;
    UV_COMMAND_STATUS FivrFailure;
    uint8_t FivrFailureCommand, FivrCompletion;
    uint8_t UvBugFivr, SvidAttempted;
    STAGE FivrStage;
    uint8_t SvidResetRequested;
    uint32_t UvVccin;
    uint8_t UvUncoreChanged;
    uint64_t UvUncore;
    uint32_t UvPrevious[UV_DOMAIN_COUNT];
    uint32_t UvPackageId;
    uint64_t UvUncoreTarget;
    uint32_t UvFivrPrevious[3];
    uint8_t UvFivrChanged;
    int32_t UvSaRequested;
    uint32_t UvSaPrevious;
    uint8_t UvSaChanged;
    int32_t UvRequested[UV_DOMAIN_COUNT];
    STAGE Stage;
    STAGE Apply;
    STAGE Restore;
    uint64_t Previous[3];
    uint64_t Target[3];
    uint64_t RaplLimit;
    uint64_t PowerPrevious;
    uint64_t PowerTarget;
    uint8_t PowerChanged;
    uint64_t IccPrevious;
    uint64_t IccTarget;
    uint8_t IccChanged;
    uint64_t C1ePrevious;
    uint64_t C1eTarget;
    uint8_t C1eChanged;
    uint64_t PmA01Previous;
    uint64_t PmA01Target;
    uint64_t PmEpbPrevious;
    uint8_t PmA01Changed;
    uint8_t PmEpbChanged;
} SOCKET;

typedef struct {
    SOCKET Sockets[MAX_SOCKETS];
    size_t Count;
    size_t Bsp;
    size_t Order[MAX_SOCKETS];
} TOPOLOGY;

static const EFI_GUID mMpGuid = {0x3FDDA605, 0xA76E, 0x4F46, {0xAD, 0x29, 0x12, 0xF4, 0x53, 0x1B, 0x3D, 0x08}};
static const EFI_GUID mReadyToBootGuid = {0x7CE88FB3, 0x4BD7, 0x4679, {0x87, 0xA8, 0xA8, 0xD8, 0xDE, 0xE5, 0x0D, 0x2B}};
static const void *volatile mRelocationAnchor = &mMpGuid;

#ifdef TURBO_UNLOCK_TEST
static void WritePostCode(uint8_t code);
#else
static void WritePostCode(uint8_t code)
{
    __asm__ volatile ("outb %0, $0x80" : : "a" (code) : "memory");
}
#endif

#include "Undervolt.h"

static void EFIAPI ProbeCore(void *context)
{
    SOCKET *socket = context;
    CPU_REGISTERS vendor = Cpuid(0);
    CPU_REGISTERS cpu = Cpuid(1);
    socket->Signature = cpu.A;
    socket->Stage = UnsupportedCpu;
    if (!UvSupportedCpu(vendor, cpu)) return;

    uint32_t revision = ReadMicrocode();
    if (revision != 0) socket->Microcode = revision;
    socket->Stage = revision == 0 ? Ready : MicrocodeLoaded;
}

static void EFIAPI ProbeSocket(void *context)
{
    SOCKET *socket = context;
    ProbeCore(socket);
    if (socket->Stage == UnsupportedCpu) return;
    /* Boot-time RAPL limit, replayed per package after S3 (see AmiCpuS3.h). */
    socket->RaplLimit = ReadMsr(MSR_PACKAGE_POWER_LIMIT);
    socket->Locked = (ReadMsr(MSR_FLEX_RATIO) & OC_LOCK) != 0;
    socket->ChecksRead = 1;
    if (socket->Microcode != 0) { socket->Stage = MicrocodeLoaded; return; }
    if (socket->Locked) { socket->Stage = OcLocked; return; }
    if ((Cpuid(6).A & (1U << 1)) == 0) { socket->Stage = TurboUnavailable; return; }
    uint64_t platformInfo = ReadMsr(MSR_PLATFORM_INFO);
    if ((platformInfo & RATIO_LIMIT_WRITABLE) == 0) { socket->Stage = RatioReadOnly; return; }

    UV_COMMAND_STATUS status = UvReadRatio(platformInfo, &socket->Ratio);
    if (status == UvRejected) { socket->Stage = MailboxError; return; }
    if (status != UvCommandOk) { socket->Stage = MailboxBusy; return; }
    if (!socket->Ratio) { socket->Stage = InvalidRatio; return; }
    if (!UvProbe(socket)) { socket->Stage = MailboxError; return; }
    socket->Stage = Ready;
}

static void ReadLimits(uint64_t values[3], size_t cores)
{
    values[0] = ReadMsr(MSR_TURBO_RATIO_LIMIT);
    values[1] = cores > 8 ? ReadMsr(MSR_TURBO_RATIO_LIMIT + 1) : 0;
    values[2] = ReadMsr(MSR_TURBO_RATIO_LIMIT + 2);
}

static int SetLimits(const uint64_t from[3], const uint64_t to[3], size_t cores)
{
    if (from[0] == to[0] && from[1] == to[1] && from[2] == to[2]) return 1;
    const uint32_t selector = MSR_TURBO_RATIO_LIMIT + 2;
    uint64_t inactiveFrom = from[2] & ~USE_RATIO_OVERRIDE;
    uint64_t inactiveTo = to[2] & ~USE_RATIO_OVERRIDE;
    if (from[2] != inactiveFrom) {
        WriteMsr(selector, inactiveFrom);
        if (ReadMsr(selector) != inactiveFrom) return 0;
    }
    if (from[0] != to[0]) WriteMsr(MSR_TURBO_RATIO_LIMIT, to[0]);
    if (from[1] != to[1]) WriteMsr(MSR_TURBO_RATIO_LIMIT + 1, to[1]);
    if (inactiveFrom != inactiveTo) WriteMsr(selector, inactiveTo);
    if (ReadMsr(MSR_TURBO_RATIO_LIMIT) != to[0] ||
        (cores > 8 && ReadMsr(MSR_TURBO_RATIO_LIMIT + 1) != to[1]) || ReadMsr(selector) != inactiveTo) return 0;
    if (to[2] != inactiveTo) {
        WriteMsr(selector, to[2]);
        if (ReadMsr(selector) != to[2]) return 0;
    }
    return 1;
}

static STAGE SetPowerLimits(SOCKET *socket)
{
    uint64_t limit = ReadMsr(MSR_PACKAGE_POWER_LIMIT);
    socket->PowerPrevious = limit;
    socket->PowerTarget = limit;
    socket->PowerChanged = 0;
    socket->RaplLimit = limit;
    if (limit & MSR_LOCK) return Applied; /* firmware locked RAPL: keep it */
    uint32_t scale = 1U << (ReadMsr(MSR_RAPL_POWER_UNIT) & 0xF); /* 1 W in power units */
    uint32_t pl1, pl2;
    ResolvePowerLimits(&mSetupBoot, OVERRIDE_PL1_WATTS, OVERRIDE_PL2_WATTS, &pl1, &pl2);
    uint32_t tau = mSetupBoot.Tau;
    uint8_t mask = mSetupBoot.PowerMask;
    if (mask == 0) mask = 3; /* legacy default: enforce both limits */
    uint64_t target = EncodePowerLimit(limit, pl1, pl2, tau, scale, mask);
    socket->PowerTarget = target;
    if (target != limit) {
        WriteMsr(MSR_PACKAGE_POWER_LIMIT, target);
        socket->PowerChanged = 1;
    }
    socket->RaplLimit = ReadMsr(MSR_PACKAGE_POWER_LIMIT);
    return socket->RaplLimit == target ? Applied : ReadbackFailed;
}

/* Applies the Setup IccMax, preserving the time window and lock state. */
static STAGE SetIccMax(SOCKET *socket)
{
    uint32_t requested = SetupWord(mSetupBoot.IccMax);
    socket->IccChanged = 0;
    if (requested == 0) return Applied;
    socket->IccPrevious = ReadMsr(MSR_PKG_CURRENT_LIMIT);
    if ((socket->IccPrevious & ICC_LOCK) != 0) return Applied;
    uint64_t target = (socket->IccPrevious & ~ICC_MAX_MASK) | (requested & ICC_MAX_MASK);
    if (target == socket->IccPrevious) return Applied;
    socket->IccTarget = target;
    WriteMsr(MSR_PKG_CURRENT_LIMIT, target);
    socket->IccChanged = 1;
    return ReadMsr(MSR_PKG_CURRENT_LIMIT) == target ? Applied : ReadbackFailed;
}

/* Applies the Setup C1E choice to MSR_POWER_CTL bit 1. The form has no
   "unchanged" option: anything except Enable disables C1E. */
static STAGE SetC1e(SOCKET *socket)
{
    uint8_t requested = mSetupBoot.C1e;
    socket->C1eChanged = 0;
    socket->C1ePrevious = ReadMsr(MSR_POWER_CTL);
    uint64_t target = requested == 1
        ? socket->C1ePrevious | C1E_ENABLE
        : socket->C1ePrevious & ~C1E_ENABLE;
    if (target == socket->C1ePrevious) return Applied;
    WriteMsr(MSR_POWER_CTL, target);
    socket->C1eTarget = target;
    socket->C1eChanged = 1;
    return ReadMsr(MSR_POWER_CTL) == target ? Applied : ReadbackFailed;
}

/* Clears the performance-limit bits requested by the mod policy and programs
   Energy Performance Bias and the workload hint. */
static STAGE SetPmPolicy(SOCKET *socket)
{
    uint8_t policy = mSetupBoot.PowerCtlPolicy;
    uint8_t epb = mSetupBoot.Epb;
    uint8_t workload = mSetupBoot.Workload;
    socket->PmA01Changed = 0;
    socket->PmEpbChanged = 0;
    if (policy) {
        // Per-bit writes: a read-only bit must not block the others.
        // 0x1FC[19] = 1 disables Energy Efficient Turbo; [24] = 0 disables the
        // dynamic power/performance switch; [30] = 0 keeps latency negotiation
        // (the platform default). Bit 0 controls Bi-directional PROCHOT# and is
        // deliberately left alone: the VRM must keep its request path.
        static const struct { uint64_t Mask; int Set; } bits[] = {
            {ENERGY_EFFICIENT_TURBO, 1},
            {POWER_PERFORMANCE_SWITCH, 0},
            {PKG_CSTATE_LATENCY_NEG, 0},
        };
        uint64_t original = ReadMsr(MSR_POWER_CTL);
        uint64_t current = original;
        for (size_t i = 0; i < sizeof(bits) / sizeof(bits[0]); ++i) {
            uint64_t requested = bits[i].Set ? current | bits[i].Mask : current & ~bits[i].Mask;
            if (requested == current) continue;
            WriteMsr(MSR_POWER_CTL, requested);
            uint64_t readback = ReadMsr(MSR_POWER_CTL);
            if ((readback & bits[i].Mask) == (requested & bits[i].Mask)) current = readback;
        }
        if (current != original) {
            if (!socket->C1eChanged) {
                socket->C1ePrevious = original;
                socket->C1eChanged = 1;
            }
            socket->C1eTarget = current;
        }
    }
    if (epb || workload) {
        uint64_t original = ReadMsr(MSR_EPB_CONTROL);
        uint64_t target = original;
        if (epb) target = (target & ~(UINT64_C(0xF) << 3)) | ((uint64_t)(epb - 1) << 3);
        if (workload) target = (target & ~UINT64_C(7)) | (uint64_t)(workload - 1);
        if (target != original) {
            WriteMsr(MSR_EPB_CONTROL, target);
            uint64_t readback = ReadMsr(MSR_EPB_CONTROL);
            if (readback != original) {
                socket->PmA01Previous = original;
                socket->PmA01Target = readback;
                socket->PmA01Changed = 1;
            }
        }
        if (epb) {
            uint64_t previous = ReadMsr(MSR_EPB);
            WriteMsr(MSR_EPB, (uint64_t)(epb - 1));
            if (ReadMsr(MSR_EPB) != previous) {
                socket->PmEpbPrevious = previous;
                socket->PmEpbChanged = 1;
            }
        }
    }
    return Applied;
}

static void EFIAPI ApplySocket(void *context)
{
    SOCKET *socket = context;
    socket->Stage = StateChanged;
    if (ReadMicrocode() != 0 || (ReadMsr(MSR_FLEX_RATIO) & OC_LOCK) != 0) return;

    const uint64_t ratioBytes = UINT64_C(0x0101010101010101) * socket->Ratio;
    uint64_t *target = socket->Target;
    size_t remaining = socket->CoreCount;
    ReadLimits(socket->Previous, remaining);
    for (size_t i = 0; i < 3; ++i) {
        size_t bins = remaining >= 8 ? 8 : remaining;
        remaining -= bins;
        uint64_t mask = bins == 8 ? UINT64_MAX : (UINT64_C(1) << (bins * 8)) - 1;
        target[i] = (socket->Previous[i] & ~mask) | (ratioBytes & mask);
    }
    /* The 17/18-core fields and semaphore are the only defined bits in 0x1AF. */
    target[2] |= USE_RATIO_OVERRIDE;

    socket->Changed = 0;
    socket->UvChanged = 0;
    if (socket->UvBugFivr) {
        socket->Stage = UvBugFivr(socket);
        if (socket->Stage == UvWriteFailed) socket->Stage = FivrWriteFailed;
        socket->FivrStage = socket->Stage;
        socket->FivrFailure = socket->UvFailure;
        socket->FivrFailureCommand = socket->UvFailureCommand;
        socket->FivrCompletion = socket->UvCompletion;
        if (socket->Stage != Applied) {
            // Restore the FIVR domains. A rejected SVID setpoint must not drop the
            // overclock, but a definite "faults disabled" is a safety stop.
            int continueAfter = socket->Stage == FivrWriteFailed && socket->UvFailure != UvCommandOk;
            if (!UvFivrRestore(socket)) {
                socket->Stage = RestoreFailed;
                return;
            }
            if (!continueAfter) return;
        }
    }
    socket->Stage = UvApply(socket);
    if (socket->Stage != Applied) return;
    /* Ring lock is independent of Bug FIVR being configured. */
    socket->Stage = UvLockUncore(socket);
    if (socket->Stage != Applied) return;
    /* RAPL package limits: applied before the ratio so a rejected write rolls back. */
    socket->Stage = SetPowerLimits(socket);
    if (socket->Stage != Applied) return;
    socket->Stage = SetIccMax(socket);
    if (socket->Stage != Applied) return;
    socket->Stage = SetC1e(socket);
    if (socket->Stage != Applied) return;
    socket->Stage = SetPmPolicy(socket);
    if (socket->Stage != Applied) return;
    uint64_t current[3];
    ReadLimits(current, socket->CoreCount);
    socket->Changed |= current[0] != target[0] || current[1] != target[1] || current[2] != target[2];
    socket->Stage = SetLimits(current, target, socket->CoreCount) ? Applied : ReadbackFailed;
}

static void EFIAPI RestoreSocket(void *context)
{
    SOCKET *socket = context;
    socket->Stage = RestoreFailed;
    int blocked = ReadMicrocode() != 0;
    int locked = (ReadMsr(MSR_FLEX_RATIO) & OC_LOCK) != 0;
    int uvRestored = 0;
    if (!blocked && !locked) uvRestored = UvRestore(socket);
    int powerRestored = 1;
    if (socket->PowerChanged) {
        WriteMsr(MSR_PACKAGE_POWER_LIMIT, socket->PowerPrevious);
        powerRestored = ReadMsr(MSR_PACKAGE_POWER_LIMIT) == socket->PowerPrevious;
    }
    if (socket->IccChanged) {
        WriteMsr(MSR_PKG_CURRENT_LIMIT, socket->IccPrevious);
        powerRestored = powerRestored && ReadMsr(MSR_PKG_CURRENT_LIMIT) == socket->IccPrevious;
    }
    if (socket->C1eChanged) {
        WriteMsr(MSR_POWER_CTL, socket->C1ePrevious);
        powerRestored = powerRestored && ReadMsr(MSR_POWER_CTL) == socket->C1ePrevious;
    }
    if (socket->PmA01Changed) {
        WriteMsr(MSR_EPB_CONTROL, socket->PmA01Previous);
        powerRestored = powerRestored && ReadMsr(MSR_EPB_CONTROL) == socket->PmA01Previous;
    }
    if (socket->PmEpbChanged) {
        WriteMsr(MSR_EPB, socket->PmEpbPrevious);
        powerRestored = powerRestored && ReadMsr(MSR_EPB) == socket->PmEpbPrevious;
    }
    if (!blocked && !locked) {
        uint64_t current[3];
        ReadLimits(current, socket->CoreCount);
        if (!SetLimits(current, socket->Previous, socket->CoreCount)) uvRestored = 0;
    }
    if (!blocked && !locked && uvRestored && powerRestored) socket->Stage = Restored;
}

static const char *CollectTopology(EFI_MP_SERVICES *mp, TOPOLOGY *topology)
{
    size_t total, enabled;
    if (mp->GetNumberOfProcessors == NULL || mp->WhoAmI == NULL || mp->GetProcessorInfo == NULL ||
        mp->StartupThisAP == NULL || mp->GetNumberOfProcessors(mp, &total, &enabled) != EFI_SUCCESS ||
        enabled == 0 || enabled > total || mp->WhoAmI(mp, &topology->Bsp) != EFI_SUCCESS || topology->Bsp >= total) {
        return "invalid MP topology";
    }

    size_t seen = 0;
    for (size_t index = 0; index < total; ++index) {
        EFI_PROCESSOR_INFORMATION info;
        if (mp->GetProcessorInfo(mp, index, &info) != EFI_SUCCESS) return "cannot read MP topology";
        if ((info.StatusFlag & PROCESSOR_ENABLED_BIT) == 0) {
            if (index == topology->Bsp) return "invalid BSP topology";
            continue;
        }
        ++seen;
        size_t slot = 0;
        while (slot < topology->Count && topology->Sockets[slot].Package != info.Package) ++slot;
        SOCKET *socket = &topology->Sockets[slot];
        if (slot == topology->Count) {
            if (slot == MAX_SOCKETS) return "more than four CPU sockets";
            *socket = (SOCKET){0};
            socket->UvBugFivr = 0;
            socket->UvVccin = 0;
            socket->UvUncoreChanged = 0;
            socket->UvUncore = 0;
            socket->UvFivrChanged = 0;
            socket->UvSaChanged = 0;
            for (size_t domain = 0; domain < UV_DOMAIN_COUNT; ++domain) {
                socket->UvRequested[domain] = 0;
                socket->UvPrevious[domain] = 0;
            }
            socket->Package = info.Package;
            socket->Processor = index;
            socket->CoreCount = 0;
            socket->Signature = 0;
            socket->Microcode = 0;
            socket->ChecksRead = 0;
            socket->Ratio = 0;
            socket->Changed = 0;
            socket->UvChanged = 0;
            socket->UvFailure = UvCommandOk;
            socket->FivrFailure = UvCommandOk;
            socket->FivrFailureCommand = 0;
            socket->FivrCompletion = 0;
            socket->FivrStage = NotRun;
            socket->FivrDetail = 0;
            socket->UvUncoreChanged = 0;
            socket->Stage = NotRun;
            socket->Apply = socket->Restore = NotRun;

            size_t position = topology->Count++;
            while (position != 0 && topology->Sockets[topology->Order[position - 1]].Package > info.Package) {
                topology->Order[position] = topology->Order[position - 1];
                --position;
            }
            topology->Order[position] = slot;
        }
        if (index == topology->Bsp) socket->Processor = index;
        if (!RememberCore(socket->Cores, &socket->CoreCount, info.Core, index, topology->Bsp))
            return "more than 18 cores in a socket";
    }
    return seen == enabled ? NULL : "inconsistent MP topology";
}

static void RunOnProcessor(EFI_MP_SERVICES *mp, size_t bsp, size_t processor, SOCKET *socket, EFI_AP_PROCEDURE procedure)
{
    if (processor == bsp) {
        procedure(socket);
    } else if (mp->StartupThisAP(mp, procedure, processor, NULL, AP_TIMEOUT_US, socket, NULL) != EFI_SUCCESS) {
        socket->Stage = DispatchFailed;
    }
}

static const char *GetTopology(EFI_BOOT_SERVICES *boot, EFI_MP_SERVICES **mp, TOPOLOGY *topology)
{
    topology->Count = 0;
    void *interface = NULL;
    if (boot->LocateProtocol(&mMpGuid, NULL, &interface) != EFI_SUCCESS || interface == NULL) return "MP Services unavailable";
    *mp = interface;
    return CollectTopology(*mp, topology);
}

static void EFIAPI ReadSetupPackageId(void *context)
{
    SOCKET *socket = context;
    socket->Stage = UvPackageId(&socket->UvPackageId) ? Ready : UnsupportedCpu;
}

static int SetupPackageIds(EFI_MP_SERVICES *mp, TOPOLOGY *topology, uint32_t ids[MAX_SOCKETS])
{
    for (size_t i = 0; i < topology->Count; ++i) {
        SOCKET *socket = &topology->Sockets[topology->Order[i]];
        RunOnProcessor(mp, topology->Bsp, socket->Processor, socket, ReadSetupPackageId);
        int valid = socket->Stage == Ready;
        socket->Stage = NotRun;
        if (!valid) return 0;
        ids[i] = socket->UvPackageId;
        for (size_t j = 0; j < i; ++j)
            if (ids[j] == ids[i]) return 0;
    }
    return topology->Count != 0;
}

static int SetupIdsMatch(const SETUP_SETTINGS *settings, size_t count, const uint32_t *ids)
{
    if (settings->Count != count) return 0;
    for (size_t i = 0; i < count; ++i) {
        size_t j = 0;
        while (j < count && settings->PackageIds[j] != ids[i]) ++j;
        if (j == count) return 0;
    }
    return 1;
}

static void EFIAPI LockSocket(void *context)
{
    SOCKET *socket = context;
    uint64_t flex = ReadMsr(MSR_FLEX_RATIO);
    if ((flex & OC_LOCK) != 0) return;
    WriteMsr(MSR_FLEX_RATIO, flex | OC_LOCK);
    if ((ReadMsr(MSR_FLEX_RATIO) & OC_LOCK) == 0) socket->Stage = ReadbackFailed;
}

/* Confirms an AP runs and can reach the lock MSR before anything is locked. */
static void EFIAPI ReachSocket(void *context)
{
    (void)context;
    (void)ReadMsr(MSR_FLEX_RATIO);
}

static int ProbeSockets(EFI_MP_SERVICES *mp, TOPOLOGY *topology)
{
    if (mSetupBoot.Values.Undervolt == UvPerSocket) {
        uint32_t ids[MAX_SOCKETS];
        mSetupSocketMismatch = !SetupPackageIds(mp, topology, ids) || !SetupIdsMatch(&mSetupBoot, topology->Count, ids);
    }
    int allReady = 1;
    for (size_t i = 0; i < topology->Count; ++i) {
        SOCKET *socket = &topology->Sockets[topology->Order[i]];
        RunOnProcessor(mp, topology->Bsp, socket->Processor, socket, ProbeSocket);
        for (size_t core = 0; socket->Stage == Ready && core < socket->CoreCount; ++core) {
            size_t processor = socket->Cores[core].Processor;
            if (processor != socket->Processor) RunOnProcessor(mp, topology->Bsp, processor, socket, ProbeCore);
        }
        if (socket->Stage != Ready) allReady = 0;
    }
    return allReady && UvTopologyValid(topology);
}

static int SocketNeedsRestore(const SOCKET *socket)
{
    return socket->Changed || socket->UvChanged || socket->UvSaChanged || socket->UvFivrChanged ||
        socket->UvUncoreChanged || socket->PowerChanged || socket->IccChanged ||
        socket->C1eChanged || socket->PmA01Changed || socket->PmEpbChanged;
}

static void RestoreSockets(EFI_MP_SERVICES *mp, TOPOLOGY *topology, size_t count)
{
    for (size_t rollback = count; rollback != 0; --rollback) {
        SOCKET *previous = &topology->Sockets[topology->Order[rollback - 1]];
        if (!SocketNeedsRestore(previous)) continue;
        STAGE result = previous->Stage;
        RunOnProcessor(mp, topology->Bsp, previous->Processor, previous, RestoreSocket);
        previous->Restore = previous->Stage;
        if (previous->Stage != Restored) {
            previous->Stage = RestoreFailed;
        } else if (result != Applied) {
            previous->Stage = result == RestoreFailed &&
                previous->FivrStage != NotRun && previous->FivrStage != Applied
                ? previous->FivrStage : result;
        }
    }
}

static int ApplySockets(EFI_MP_SERVICES *mp, TOPOLOGY *topology)
{
    for (size_t i = 0; i < topology->Count; ++i) {
        SOCKET *socket = &topology->Sockets[topology->Order[i]];
        RunOnProcessor(mp, topology->Bsp, socket->Processor, socket, ApplySocket);
        socket->Apply = socket->Stage;
        if (socket->Stage == Applied) continue;

        RestoreSockets(mp, topology, i + 1);
        for (size_t i = 0; i < topology->Count; ++i)
            if (topology->Sockets[i].SvidResetRequested) { SvidResetOnce(); break; }
        return 0;
    }
    /* OC Lock on every socket only after all of them applied: the lock is
       one-way until a power cycle and would block rollback. A reachability pass
       first: a dispatch failure must not leave an earlier socket locked. A
       failed FIVR setpoint also stays unlocked so the next boot can retry it. */
    for (size_t i = 0; i < topology->Count; ++i) {
        STAGE fivr = topology->Sockets[i].FivrStage;
        // The restore table is still valid and the ratios are applied, but a
        // failed FIVR setpoint stays unlocked so the next boot can retry it.
        if (fivr == FivrWriteFailed || fivr == MailboxError) return 1;
    }
    for (size_t i = 0; i < topology->Count; ++i) {
        SOCKET *socket = &topology->Sockets[topology->Order[i]];
        RunOnProcessor(mp, topology->Bsp, socket->Processor, socket, ReachSocket);
        if (socket->Stage != Applied) {
            RestoreSockets(mp, topology, topology->Count);
            return 0;
        }
    }
    for (size_t i = 0; i < topology->Count; ++i) {
        SOCKET *socket = &topology->Sockets[topology->Order[i]];
        RunOnProcessor(mp, topology->Bsp, socket->Processor, socket, LockSocket);
        if (socket->Stage != Applied) {
            RestoreSockets(mp, topology, topology->Count);
            return 0;
        }
    }
    SvidResetClear();
    return 1;
}

/* Power policy is independent of the ratio/undervolt chain and of the S3 pass:
   it runs even when the S3 configuration already ran or failed. */
static void EFIAPI PowerPolicySocket(void *context)
{
    SOCKET *socket = context;
    socket->C1eChanged = 0;
    socket->PmA01Changed = 0;
    socket->PmEpbChanged = 0;
    socket->Stage = SetC1e(socket);
    if (socket->Stage == Applied) socket->Stage = SetPmPolicy(socket);
}

static void ApplyPowerPolicy(EFI_MP_SERVICES *mp, TOPOLOGY *topology)
{
    for (size_t i = 0; i < topology->Count; ++i) {
        SOCKET *socket = &topology->Sockets[topology->Order[i]];
        RunOnProcessor(mp, topology->Bsp, socket->Processor, socket, PowerPolicySocket);
    }
}

static void SetupRegister(EFI_SYSTEM_TABLE *system);

#include "S3Diag.h"

#ifdef TURBO_UNLOCK_TEST
static _Alignas(S3_DIAG_PAGE_SIZE) uint8_t mS3DiagPage[S3_DIAG_PAGE_SIZE];
#endif

/* Reserve the ACPI NVS stage page for the resume PEIM and publish its
 * address. Called only when S3 resume is fully configured, so a page is
 * armed exactly on the boots that may enter sleep. */
static int ArmS3Diag(EFI_BOOT_SERVICES *boot, EFI_RUNTIME_SERVICES *runtime);


#include "AmiCpuS3.h"

static int ClearS3Diag(EFI_RUNTIME_SERVICES *runtime);

static uint64_t DiagToken(void)
{
    uint32_t low = 0, high = 0;
    __asm__ volatile("rdtsc" : "=a"(low), "=d"(high));
    uint64_t token = ((uint64_t)high << 32) | low;
    return token != 0 ? token : 1;
}

static int ArmS3Diag(EFI_BOOT_SERVICES *boot, EFI_RUNTIME_SERVICES *runtime)
{
    if (runtime == NULL || runtime->SetVariable == NULL) return 0;
    uint64_t address;
#ifdef TURBO_UNLOCK_TEST
    (void)boot;
    address = (uintptr_t)mS3DiagPage;
#else
    if (boot == NULL || boot->AllocatePages == NULL) return 0;
    address = S3_DIAG_FIXED_ADDRESS;
    if (boot->AllocatePages(AllocateAddress, RuntimeServicesData, 1, &address) != EFI_SUCCESS)
        return 0;
#endif
    uint8_t *page = (void *)(uintptr_t)address;
    for (size_t i = 0; i < S3_DIAG_PAGE_SIZE; ++i) page[i] = 0;
    S3_DIAG_POINTER pointer;
    pointer.Address = address;
    pointer.Token = DiagToken();
    for (size_t i = 0; i < sizeof(S3_DIAG_MAGIC) - 1; ++i) page[i] = (uint8_t)S3_DIAG_MAGIC[i];
    for (size_t i = 0; i < sizeof(pointer.Token); ++i)
        page[S3_DIAG_TOKEN_OFFSET + i] = (uint8_t)(pointer.Token >> (i * 8));
    if (runtime->SetVariable(mS3DiagName, &mS3DiagGuid, S3_DIAG_ATTRIBUTES,
            sizeof(pointer), &pointer) != EFI_SUCCESS) {
        /* Wipe the signature before releasing the page or leaving a stale pointer. */
        for (size_t i = 0; i < S3_DIAG_PAGE_SIZE; ++i) page[i] = 0;
        (void)ClearS3Diag(runtime);
#ifndef TURBO_UNLOCK_TEST
        if (boot->FreePages != NULL) (void)boot->FreePages(address, 1);
#endif
        return 0;
    }
    return 1;
}

static int ClearS3Diag(EFI_RUNTIME_SERVICES *runtime)
{
    if (runtime == NULL || runtime->SetVariable == NULL) return 1;
    /* Drop a previous boot's pointer only if the variable actually exists. */
    EFI_STATUS status = runtime->SetVariable(mS3DiagName, &mS3DiagGuid, 0, 0, NULL);
    if (status == EFI_SUCCESS || status == EFI_NOT_FOUND) return 1;
    S3_DIAG_POINTER zero = {0, 0};
    return runtime->SetVariable(mS3DiagName, &mS3DiagGuid, S3_DIAG_ATTRIBUTES,
        sizeof(zero), &zero) == EFI_SUCCESS;
}

static CHAR16 *Append(CHAR16 *line, const char *value)
{
    while (*value != '\0') *line++ = (uint8_t)*value++;
    return line;
}

static CHAR16 *AppendHex(CHAR16 *line, uint32_t value, size_t digits)
{
    const char hex[] = "0123456789ABCDEF";
    while (digits != 0) *line++ = hex[(value >> (--digits * 4)) & 15];
    return line;
}

static CHAR16 *AppendRatio(CHAR16 *line, uint8_t ratio)
{
    if (ratio >= 100) *line++ = (CHAR16)('0' + ratio / 100);
    if (ratio >= 10) *line++ = (CHAR16)('0' + (ratio / 10) % 10);
    *line++ = (CHAR16)('0' + ratio % 10);
    return line;
}

static CHAR16 *AppendNumber(CHAR16 *line, uint32_t value)
{
    CHAR16 digits[10];
    size_t count = 0;
    do { digits[count++] = (CHAR16)('0' + value % 10); value /= 10; } while (value);
    while (count) *line++ = digits[--count];
    return line;
}

static CHAR16 *AppendSignedOffset(CHAR16 *line, int32_t mv)
{
    if (mv < 0) {
        *line++ = '-';
        mv = -mv;
    } else if (mv > 0) {
        *line++ = '+';
    }
    return AppendNumber(line, (uint32_t)mv);
}

/* RAPL watts: raw field scaled by 2^-exponent, printed with one decimal. */
static CHAR16 *AppendWatts(CHAR16 *line, uint64_t raw, uint32_t exponent)
{
    uint64_t milli = ((raw & 0x7FFF) * 1000) >> exponent;
    line = AppendNumber(line, (uint32_t)(milli / 1000));
    uint32_t fraction = (uint32_t)((milli % 1000) / 100);
    if (fraction != 0) {
        *line++ = '.';
        *line++ = (CHAR16)('0' + fraction);
    }
    return line;
}

// Broadwell-EP/E: family 6, model 0x4F (CPUID signature 0x406F1).
static int IsBroadwellE(uint32_t signature)
{
    uint32_t family = (signature >> 8) & 0xFU;
    uint32_t model = (((signature >> 16) & 0xFU) << 4) | ((signature >> 4) & 0xFU);
    return family == 6U && model == 0x4FU;
}

static const char *ActivationStatus(STAGE stage)
{
    switch (stage) {
        case UnsupportedCpu: return "unsupported";
        case MicrocodeLoaded: return "microcode";
        case OcLocked: return "OC locked";
        case TurboUnavailable: return "Turbo off";
        case RatioReadOnly: return "ratio R/O";
        case MailboxBusy: return "mailbox busy";
        case MailboxError: return "mailbox err";
        case InvalidRatio: return "bad ratio";
        case DispatchFailed: return "AP failed";
        case StateChanged: return "changed";
        case ReadbackFailed: return "verify fail";
        case UvReadFailed: return "UV read failed";
        case UvModeUnsupported: return "UV override mode";
        case UvWriteFailed: return "UV write failed";
        case UvReadbackFailed: return "UV verify failed";
        case FivrWriteFailed: return "Bug FIVR write failed";
        case Restored: return "rolled back";
        case RestoreFailed: return "rollback err";
        default: return "skipped";
    }
}

static CHAR16 *AppendActivation(CHAR16 *out, const SOCKET *socket, STAGE stage)
{
    if (stage == Applied) return AppendRatio(Append(out, "x"), socket->Ratio);
    if (stage == Restored && socket->SvidAttempted) return Append(out, "VCCIN unverified");
    if (stage == UnsupportedCpu && IsBroadwellE(socket->Signature))
        return Append(out, "v4 - unlock not applied");
    out = Append(out, ActivationStatus(stage));
    if ((stage != UvWriteFailed && stage != UvReadFailed && stage != UvReadbackFailed) ||
        socket->UvFailure == UvCommandOk) return out;
    out = Append(out, socket->UvFailureDomain == 0 ? " (Core, " : socket->UvFailureDomain == 3 ? " (SA, " : " (Cache, ");
    if (socket->UvFailure == UvRejected)
        out = AppendHex(Append(out, "OC 0x"), socket->UvCompletion, 2);
    else
        out = Append(out, socket->UvFailure == UvBusyBefore ? "mailbox busy" : "timeout");
    return Append(out, ")");
}

/* A socket that failed a check keeps its failure stage; Ready/NotRun are not failures. */
static int IsFailureStage(STAGE stage)
{
    return stage != Ready && stage != NotRun && stage != Applied && stage != Restored;
}

/* Index of the first socket that did not reach Applied, in banner order. A socket that was
   applied and then rolled back reports Restored, so the original failure is preferred. */
static size_t FailedSocket(const TOPOLOGY *topology)
{
    /* An original operation failure is the root cause; a rollback error is its consequence. */
    for (size_t i = 0; i < topology->Count; ++i) {
        STAGE stage = topology->Sockets[topology->Order[i]].Stage;
        if (IsFailureStage(stage) && stage != RestoreFailed) return i;
    }
    for (size_t i = 0; i < topology->Count; ++i)
        if (IsFailureStage(topology->Sockets[topology->Order[i]].Stage)) return i;
    for (size_t i = 0; i < topology->Count; ++i) {
        STAGE stage = topology->Sockets[topology->Order[i]].Stage;
        if (stage != Applied && stage != Restored) return i;
    }
    size_t i = 0;
    while (i < topology->Count && topology->Sockets[topology->Order[i]].Stage == Applied) ++i;
    return i;
}

typedef struct {
    const TOPOLOGY *Topology;
    const char *Error, *S3;
    int Applied;
} BOOT_RESULT;

#ifdef TURBO_UNLOCK_TEST
static BOOT_RESULT mLastBootResult;
static TOPOLOGY mLastBootTopology;
#endif
/* Memory timings read from IntelSetup at boot, for the diagnostic QR. */
static char mMemoryTimings[160];
static uint8_t mMemoryTimingMask;
static uint32_t mMemoryTimingValues[8];

typedef struct {
    EFI_TEXT_OUTPUT *Console;
    char *Text;
    size_t TextSize, TextLength;
} DIAGNOSTIC_OUTPUT;

static void EmitDiagnosticLine(DIAGNOSTIC_OUTPUT *output, const CHAR16 *line)
{
    if (output->Console != NULL && output->Console->OutputString != NULL)
        output->Console->OutputString(output->Console, (CHAR16 *)line);
    if (output->Text == NULL) return;
    for (const CHAR16 *c = line; *c != 0 && output->TextLength + 1 < output->TextSize; ++c) {
        if (*c == '\r') continue;
        output->Text[output->TextLength++] = (char)(*c < 0x80 ? *c : '?');
    }
    output->Text[output->TextLength] = 0;
}

static int EncodeQrText(const char *text, uint8_t *qr, uint8_t *temp)
{
    // Byte mode only: the diagnostic text is ASCII, and this avoids linking the
    // numeric/alphanumeric/kanji segment encoders of the text API.
    size_t length = 0;
    while (text[length] != 0) ++length;
    if (length >= qrcodegen_BUFFER_LEN_MAX) return 0;
    for (size_t i = 0; i < length; ++i) temp[i] = (uint8_t)text[i];
    return qrcodegen_encodeBinary(temp, length, qr, qrcodegen_Ecc_LOW, qrcodegen_VERSION_MIN,
        qrcodegen_VERSION_MAX, qrcodegen_Mask_AUTO, false) ? 1 : 0;
}

static void RenderDiagnostics(const BOOT_RESULT *result, DIAGNOSTIC_OUTPUT *output)
{
    const TOPOLOGY *topology = result->Topology;
    const char *error = result->Error;

    static const char *const labels[] = {
        TURBO_UNLOCK_BANNER,
        "Check CPU: ", "Check microcode: ",
        "Check OC Lock: ", "Check MAX_RATIO: ", "Activate TurboBoost: "
    };
    for (size_t row = 0; row < sizeof(labels) / sizeof(labels[0]); ++row) {
        /* Four sockets with a detailed failure status can exceed 128 characters. */
        CHAR16 line[512];
        CHAR16 *out = Append(line, labels[row]);
        if (row == 5 && error != NULL) {
            out = Append(out, error);
        } else if (row != 0) {
            if (error != NULL) out = Append(out, "n/a");
            for (size_t i = 0; error == NULL && i < topology->Count; ++i) {
                const SOCKET *socket = &topology->Sockets[topology->Order[i]];
                if (i != 0) out = Append(out, " / ");
                switch (row) {
                    case 1:
                        out = socket->Signature != 0 ? AppendHex(out, socket->Signature, 8) : Append(out, "n/a");
                        break;
                    case 2:
                        out = socket->ChecksRead ? AppendHex(out, socket->Microcode, 8) : Append(out, "n/a");
                        break;
                    case 3:
                        out = Append(out, socket->ChecksRead ? (socket->Locked ? "locked" : "clear") : "n/a");
                        break;
                    case 4:
                        out = socket->Ratio ? AppendRatio(Append(out, "x"), socket->Ratio) : Append(out, "n/a");
                        break;
                    case 5:
                        out = Append(out, "CPU");
                        out = AppendNumber(out, (uint32_t)i);
                        *out++ = ' ';
                        out = AppendActivation(out, socket, socket->Stage);
                        if (socket->Stage == RestoreFailed && socket->Apply != NotRun) {
                            out = Append(out, " after ");
                            out = AppendActivation(out, socket, socket->Apply);
                        }
                        break;
                }
            }
        }
        *Append(out, "\r\n") = 0;
        EmitDiagnosticLine(output, line);
    }
    if (result->S3 != NULL) {
        CHAR16 line[128];
        CHAR16 *out = Append(Append(line, "S3: "), result->S3);
        *Append(out, "\r\n") = 0;
        EmitDiagnosticLine(output, line);
    }
    int ok = result->Applied;
    int reportUv = mSetupBoot.Values.Undervolt == UvImage
        ? mUvConfig.Count != 0 || mSetupBoot.Values.Reserved != 0
        : mSetupBoot.Values.Undervolt != UvOff;
    size_t failed = !ok && error == NULL ? FailedSocket(topology) : 0;
    const SOCKET *failure = !ok && error == NULL && failed < topology->Count
        ? &topology->Sockets[topology->Order[failed]] : NULL;
    if (mSetupSource == SetupInvalid || mSetupSocketMismatch) {
        CHAR16 line[128];
        *Append(line, mSetupSocketMismatch ? "Undervolt: skipped (socket profile mismatch)\r\n" :
            "Settings: invalid or unreadable UEFI variable\r\n") = 0;
        EmitDiagnosticLine(output, line);
    } else if (failure != NULL && failure->Stage == FivrWriteFailed) {
        // The profile was never attempted on this socket. Earlier changes may remain.
        CHAR16 line[128];
        CHAR16 *out = AppendNumber(Append(line, reportUv ? "Undervolt: CPU" : "CPU"), (uint32_t)failed);
        if (reportUv) out = Append(out, " profile skipped,");
        *Append(out, " state unverified\r\n") = 0;
        EmitDiagnosticLine(output, line);
    } else if (reportUv && mSetupBoot.Values.Enabled) {
        CHAR16 line[256];
        CHAR16 *out = Append(line, "Undervolt: ");
        if (!ok) {
            out = Append(out, "failed");
            if (failure != NULL) {
                out = Append(out, "; CPU");
                out = AppendNumber(out, (uint32_t)failed);
                out = Append(out, " ");
                out = AppendActivation(out, failure, failure->Stage);
            }
        }
        int uniform = 1;
        for (size_t i = 1; ok && i < topology->Count; ++i) {
            const SOCKET *first = &topology->Sockets[topology->Order[0]];
            const SOCKET *other = &topology->Sockets[topology->Order[i]];
            if (first->UvSaRequested != other->UvSaRequested) uniform = 0;
            for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d)
                if (first->UvRequested[d] != other->UvRequested[d]) uniform = 0;
        }
        for (size_t i = 0; ok && i < topology->Count; ++i) {
            const SOCKET *socket = &topology->Sockets[topology->Order[i]];
            if (uniform && i != 0) break;
            if (!uniform) {
                if (i != 0) out = Append(out, " | ");
                out = Append(out, "CPU");
                out = AppendNumber(out, (uint32_t)i);
                out = Append(out, " ");
            }
            out = AppendSignedOffset(out, socket->UvRequested[0]);
            *out++ = '/';
            out = AppendSignedOffset(out, socket->UvRequested[1]);
            if (socket->UvSaRequested) {
                *out++ = '/';
                out = AppendSignedOffset(out, socket->UvSaRequested);
            }
        }
        *Append(out, "\r\n") = 0;
        EmitDiagnosticLine(output, line);
    }
    int showFivr = 0;
    for (size_t i = 0; error == NULL && i < topology->Count; ++i) {
        const SOCKET *socket = &topology->Sockets[topology->Order[i]];
        if (socket->UvBugFivr || socket->FivrStage == FivrWriteFailed || socket->FivrStage == MailboxError ||
            socket->Stage == FivrWriteFailed || socket->Stage == MailboxError) showFivr = 1;
    }
    if (showFivr) {
        CHAR16 line[256];
        CHAR16 *out = Append(line, "Bug FIVR: ");
        int first = 1;
        for (size_t i = 0; i < topology->Count; ++i) {
            const SOCKET *socket = &topology->Sockets[topology->Order[i]];
            STAGE fivr = socket->FivrStage != NotRun ? socket->FivrStage : socket->Stage;
            if (!socket->UvBugFivr && fivr != FivrWriteFailed && fivr != MailboxError) continue;
            if (!first) out = Append(out, " / ");
            first = 0;
            out = Append(out, "CPU");
            out = AppendNumber(out, (uint32_t)i);
            *out++ = ' ';
            if (fivr == FivrWriteFailed || fivr == MailboxError) {
                int inFivr = socket->FivrStage != NotRun;
                UV_COMMAND_STATUS failure = inFivr ? socket->FivrFailure : socket->UvFailure;
                uint8_t failureCommand = inFivr ? socket->FivrFailureCommand : socket->UvFailureCommand;
                uint8_t completion = inFivr ? socket->FivrCompletion : socket->UvCompletion;
                switch (failure) {
                    case UvCommandOk:
                        out = Append(out, "step 0x");
                        out = AppendHex(out, socket->FivrDetail, 2);
                        break;
                    case UvRejected:
                        out = Append(out, "0x");
                        out = AppendHex(out, failureCommand, 2);
                        out = Append(out, " -> 0x");
                        out = AppendHex(out, completion, 2);
                        break;
                    case UvBusyBefore: out = Append(out, "mailbox busy"); break;
                    case UvBusyAfter: out = Append(out, "timeout"); break;
                    default: out = Append(out, ActivationStatus(socket->Stage)); break;
                }
            } else if (fivr == Applied) {
                /* The setpoint is a 1/1024 V value; report it in millivolts. */
                out = Append(out, "set ");
                out = AppendNumber(out, UvVccinMillivolts(socket->UvVccin));
                out = Append(out, " mV (0x");
                out = AppendHex(out, socket->UvVccin, 3);
                out = Append(out, ")");
            } else {
                out = AppendActivation(out, socket, fivr);
            }
        }
        *Append(out, "\r\n") = 0;
        EmitDiagnosticLine(output, line);
    }
    if (error == NULL && topology->Count != 0) {
        CHAR16 line[256];
        CHAR16 *out = Append(line, "Ring: ");
        uint32_t exponent = (uint32_t)(ReadMsr(MSR_RAPL_POWER_UNIT) & 0xF);
        for (size_t i = 0; i < topology->Count; ++i) {
            const SOCKET *socket = &topology->Sockets[topology->Order[i]];
            if (i != 0) out = Append(out, " | ");
            if (topology->Count > 1) {
                out = Append(out, "CPU");
                out = AppendNumber(out, (uint32_t)i);
                *out++ = ' ';
            }
            if (socket->UvUncoreChanged) out = AppendRatio(Append(out, "x"), (uint8_t)(socket->UvUncoreTarget & 0x7F));
            else out = Append(out, "n/a");
            out = Append(out, " / PL1 ");
            out = AppendWatts(out, socket->RaplLimit, exponent);
            out = Append(out, " W / PL2 ");
            out = AppendWatts(out, socket->RaplLimit >> 32, exponent);
            out = Append(out, " W");
        }
        *Append(out, "\r\n") = 0;
        EmitDiagnosticLine(output, line);
    }
    if (mMemoryTimings[0] != 0) {
        CHAR16 line[192];
        CHAR16 *out = line;
        for (const char *c = mMemoryTimings; *c != 0; ++c) *out++ = (CHAR16)*c;
        *Append(out, "\r\n") = 0;
        EmitDiagnosticLine(output, line);
    }
}

/* Compact, versioned QR diagnostics: "XV3D2:" + unpadded base64url(binary).
 * The binary contains values only; the application expands it to readable
 * lines and still accepts the old verbose text for existing photos. */
#define DIAGNOSTIC_COMPACT_PREFIX "XV3D2:"
#define DIAGNOSTIC_COMPACT_FORMAT 2U
#define DIAGNOSTIC_COMPACT_BINARY_MAX 768U
#define DIAGNOSTIC_TOKEN_MAX 63U

typedef struct {
    uint8_t *Data;
    size_t Capacity, Length;
    int Failed;
} COMPACT_WRITER;

static const char *const mDiagnosticErrors[] = {
    "MP Services unavailable",
    "invalid MP topology",
    "cannot read MP topology",
    "invalid BSP topology",
    "more than four CPU sockets",
    "more than 18 cores in a socket",
    "inconsistent MP topology",
    "disabled"
};

static const char *const mDiagnosticS3[] = {
    "EndOfDxe not seen", "variable error", "event error", "CPU topology",
    "CPU data missing", "memory map", "CPU data range", "CPU count",
    "CPU table range", "APIC mismatch", "MSR row conflict", "MSR table full",
    "NVS page allocation", "socket setup", "incomplete", "multiple CPU tables",
    "configured", "skipped"
};

static int CompactTextEqual(const char *left, const char *right)
{
    while (*left != 0 && *left == *right) { ++left; ++right; }
    return *left == 0 && *right == 0;
}

static void CompactU8(COMPACT_WRITER *writer, uint32_t value)
{
    if (writer->Failed || writer->Length >= writer->Capacity) { writer->Failed = 1; return; }
    writer->Data[writer->Length++] = (uint8_t)value;
}

static void CompactU16(COMPACT_WRITER *writer, uint32_t value)
{
    CompactU8(writer, value & 0xFF);
    CompactU8(writer, (value >> 8) & 0xFF);
}

static void CompactU32(COMPACT_WRITER *writer, uint32_t value)
{
    for (size_t i = 0; i < 4; ++i) CompactU8(writer, (value >> (i * 8)) & 0xFF);
}

static void CompactVarU32(COMPACT_WRITER *writer, uint32_t value)
{
    do {
        uint8_t byte = (uint8_t)(value & 0x7FU);
        value >>= 7;
        if (value != 0) byte |= 0x80U;
        CompactU8(writer, byte);
    } while (value != 0);
}

static void CompactVarU64(COMPACT_WRITER *writer, uint64_t value)
{
    do {
        uint8_t byte = (uint8_t)(value & 0x7FU);
        value >>= 7;
        if (value != 0) byte |= 0x80U;
        CompactU8(writer, byte);
    } while (value != 0);
}

static void CompactI16(COMPACT_WRITER *writer, int32_t value)
{
    if (value < -32768 || value > 32767) { writer->Failed = 1; return; }
    CompactU16(writer, (uint16_t)(int16_t)value);
}

static void CompactToken(COMPACT_WRITER *writer, const char *text,
    const char *const *table, size_t count)
{
    for (size_t i = 0; i < count; ++i) {
        if (CompactTextEqual(text, table[i])) { CompactU8(writer, (uint32_t)(i + 1)); return; }
    }
    size_t length = 0;
    while (text[length] != 0 && length <= DIAGNOSTIC_TOKEN_MAX) ++length;
    if (length > DIAGNOSTIC_TOKEN_MAX) { writer->Failed = 1; return; }
    CompactU8(writer, 0xFF);
    CompactU8(writer, (uint32_t)length);
    for (size_t i = 0; i < length; ++i) CompactU8(writer, (uint8_t)text[i]);
}

static int CompactVersion(uint8_t *major, uint8_t *minor)
{
    const char *text = TURBO_UNLOCK_VERSION;
    uint32_t first = 0, second = 0;
    size_t digits = 0;
    while (*text >= '0' && *text <= '9') {
        first = first * 10 + (uint32_t)(*text - '0');
        if (first > 255) return 0;
        ++digits; ++text;
    }
    if (digits == 0 || *text != '.') return 0;
    ++text; digits = 0;
    while (*text >= '0' && *text <= '9') {
        second = second * 10 + (uint32_t)(*text - '0');
        if (second > 255) return 0;
        ++digits; ++text;
    }
    if (digits == 0 || *text != 0) return 0;
    *major = (uint8_t)first;
    *minor = (uint8_t)second;
    return 1;
}

static int CompactStageValid(STAGE stage)
{
    return (unsigned)stage <= (unsigned)RestoreFailed;
}

static int16_t CompactOffsetTicks(uint32_t value)
{
    int32_t ticks = (int32_t)((value >> 21) & 0x7FFU);
    if ((ticks & 0x400) != 0) ticks -= 0x800;
    return (int16_t)ticks;
}

static uint8_t CompactC1eFlags(uint64_t value)
{
    uint8_t flags = 0;
    if ((value & C1E_ENABLE) != 0) flags |= 1;
    if ((value & ENERGY_EFFICIENT_TURBO) != 0) flags |= 2;
    if ((value & POWER_PERFORMANCE_SWITCH) != 0) flags |= 4;
    if ((value & PKG_CSTATE_LATENCY_NEG) != 0) flags |= 8;
    if ((value & PERF_P_LIMIT) != 0) flags |= 16;
    return flags;
}

static void CompactRapl(COMPACT_WRITER *writer, uint64_t raw)
{
    uint64_t packed = (raw & 0x7FFFU)
        | (((raw >> 32) & 0x7FFFU) << 15)
        | (((raw >> POWER_TAU_SHIFT) & 0x7FU) << 30)
        | (((raw >> 15) & 1U) << 37)
        | (((raw >> 47) & 1U) << 38)
        | (((raw >> 63) & 1U) << 39);
    for (size_t i = 0; i < 5; ++i) CompactU8(writer, (uint32_t)((packed >> (i * 8)) & 0xFF));
}

static int RenderCompactDiagnostics(const BOOT_RESULT *result, char *out, size_t size)
{
    if (result == NULL || out == NULL || size <= sizeof(DIAGNOSTIC_COMPACT_PREFIX)) return 0;
    static uint8_t binary[DIAGNOSTIC_COMPACT_BINARY_MAX];
    COMPACT_WRITER writer = {binary, sizeof(binary), 0, 0};
    const TOPOLOGY *topology = result->Topology;
    size_t count = topology != NULL ? topology->Count : 0;
    if (count > MAX_SOCKETS) return 0;

    uint8_t flags1 = 0;
    if (result->Applied) flags1 |= 1;
    if (result->Error != NULL) flags1 |= 2;
    if ((unsigned)mSetupSource > (unsigned)SetupInvalid) return 0;
    flags1 |= (uint8_t)((unsigned)mSetupSource << 2);
    if (mSetupSocketMismatch) flags1 |= 0x10;
    if (mSetupBoot.Values.Enabled) flags1 |= 0x20;
    if (mSetupBoot.Values.Undervolt > UvPerSocket) return 0;
    flags1 |= (uint8_t)(mSetupBoot.Values.Undervolt << 6);

    int hasMemoryTimings = mMemoryTimings[0] != 0 && mMemoryTimingMask != 0;
    uint8_t flags2 = 0;
    if (result->S3 != NULL) flags2 |= 1;
    if (mS3DiagArmed) flags2 |= 2;
    if (hasMemoryTimings) flags2 |= 4;

    int reportUv = mSetupBoot.Values.Undervolt == UvImage
        ? mUvConfig.Count != 0 || mSetupBoot.Values.Reserved != 0
        : mSetupBoot.Values.Undervolt != UvOff;
    uint8_t diagFlags = reportUv ? 1 : 0;

    uint8_t versionMajor = 0, versionMinor = 0;
    if (!CompactVersion(&versionMajor, &versionMinor)) return 0;

    CompactU8(&writer, DIAGNOSTIC_COMPACT_FORMAT);
    CompactU8(&writer, flags1);
    CompactU8(&writer, flags2);
    CompactU8(&writer, diagFlags);
    CompactU8(&writer, (uint32_t)count);
    CompactU8(&writer, versionMajor);
    CompactU8(&writer, versionMinor);
    if (result->Error != NULL)
        CompactToken(&writer, result->Error, mDiagnosticErrors,
            sizeof(mDiagnosticErrors) / sizeof(mDiagnosticErrors[0]));
    if (result->S3 != NULL)
        CompactToken(&writer, result->S3, mDiagnosticS3,
            sizeof(mDiagnosticS3) / sizeof(mDiagnosticS3[0]));

    if (mSetupBoot.BugFivr > 1 || mSetupBoot.PowerMask > 3 || mSetupBoot.C1e > 2 ||
        mSetupBoot.PowerCtlPolicy > 1 || mSetupBoot.FivrEfficiency > 1 || mSetupBoot.Tau > 127 ||
        mSetupBoot.Epb > 16 || mSetupBoot.Workload > 8 || mSetupBoot.TStates > 2 ||
        mSetupBoot.PowerTechnology > 3 || mSetupBoot.PerfPLimit > 2 ||
        mSetupBoot.Values.Reserved > SETUP_SA_LIMIT) return 0;
    uint8_t setupFlags = (uint8_t)((mSetupBoot.BugFivr ? 1 : 0) |
        (mSetupBoot.PowerMask << 1) | (mSetupBoot.C1e << 3) |
        (mSetupBoot.PowerCtlPolicy << 5) | (mSetupBoot.FivrEfficiency << 6));
    uint8_t policy = (uint8_t)(mSetupBoot.TStates | (mSetupBoot.PowerTechnology << 2) |
        (mSetupBoot.PerfPLimit << 4));
    uint32_t pl1 = 0, pl2 = 0;
    ResolvePowerLimits(&mSetupBoot, OVERRIDE_PL1_WATTS, OVERRIDE_PL2_WATTS, &pl1, &pl2);
    uint32_t iccMax = SetupWord(mSetupBoot.IccMax);
    if (pl1 > SETUP_POWER_LIMIT || pl2 > SETUP_POWER_LIMIT || iccMax > SETUP_ICC_LIMIT) return 0;
    CompactVarU32(&writer, UvEffectiveVccin(&mSetupBoot));
    CompactU8(&writer, setupFlags);
    CompactU8(&writer, mSetupBoot.Tau);
    CompactU8(&writer, mSetupBoot.Epb);
    CompactU8(&writer, mSetupBoot.Workload);
    CompactU8(&writer, policy);
    CompactU8(&writer, mSetupBoot.Values.Reserved);
    CompactU16(&writer, pl1);
    CompactU16(&writer, pl2);
    CompactU16(&writer, iccMax);
    uint32_t exponent = topology != NULL && topology->Count != 0
        ? (uint32_t)(ReadMsr(MSR_RAPL_POWER_UNIT) & 0xF) : 0;
    CompactU8(&writer, exponent);
    if (hasMemoryTimings) {
        CompactU8(&writer, mMemoryTimingMask);
        for (size_t i = 0; i < 8; ++i)
            if ((mMemoryTimingMask & (1U << i)) != 0) CompactVarU32(&writer, mMemoryTimingValues[i]);
    }

    for (size_t i = 0; i < count && !writer.Failed; ++i) {
        size_t index = topology->Order[i];
        if (index >= MAX_SOCKETS) return 0;
        const SOCKET *socket = &topology->Sockets[index];
        if (!CompactStageValid(socket->Stage) || !CompactStageValid(socket->Apply) ||
            !CompactStageValid(socket->Restore) || !CompactStageValid(socket->FivrStage) ||
            (unsigned)socket->UvFailure > (unsigned)UvRejected ||
            (unsigned)socket->FivrFailure > (unsigned)UvRejected ||
            socket->UvFailureDomain > 3 || socket->UvChanged > 3 ||
            socket->CoreCount > MAX_CORES || (socket->Processor >> 32) != 0 ||
            socket->UvVccin > 0xFFFF) return 0;
        uint8_t socketFlags1 = (uint8_t)((socket->ChecksRead ? 1 : 0) | (socket->Locked ? 2 : 0) |
            (socket->UvBugFivr ? 4 : 0) | (socket->SvidAttempted ? 8 : 0) |
            (socket->SvidResetRequested ? 16 : 0) | (socket->UvSaChanged ? 32 : 0) |
            (socket->UvFivrChanged ? 64 : 0) | (socket->UvUncoreChanged ? 128 : 0));
        uint8_t socketFlags2 = (uint8_t)((socket->Changed ? 1 : 0) | (socket->PowerChanged ? 2 : 0) |
            (socket->IccChanged ? 4 : 0) | (socket->C1eChanged ? 8 : 0) |
            (socket->PmA01Changed ? 16 : 0) | (socket->PmEpbChanged ? 32 : 0) |
            (socket->UvChanged << 6));
        CompactU8(&writer, socketFlags1);
        CompactU8(&writer, socketFlags2);
        CompactU8(&writer, (uint32_t)socket->Stage);
        CompactU8(&writer, (uint32_t)socket->Apply);
        CompactU8(&writer, (uint32_t)socket->Restore);
        CompactU8(&writer, (uint32_t)socket->FivrStage);
        CompactVarU32(&writer, socket->Package);
        CompactVarU32(&writer, (uint32_t)socket->Processor);
        CompactU8(&writer, socket->CoreCount);
        CompactVarU32(&writer, socket->UvPackageId);
        CompactU32(&writer, socket->Signature);
        CompactU32(&writer, socket->Microcode);
        CompactU8(&writer, socket->Ratio);
        CompactI16(&writer, socket->UvRequested[0]);
        CompactI16(&writer, socket->UvRequested[1]);
        CompactI16(&writer, socket->UvSaRequested);
        CompactI16(&writer, CompactOffsetTicks(socket->UvPrevious[0]));
        CompactI16(&writer, CompactOffsetTicks(socket->UvPrevious[1]));
        CompactI16(&writer, CompactOffsetTicks(socket->UvSaPrevious));
        CompactU8(&writer, (uint32_t)socket->UvFailure);
        CompactU8(&writer, socket->UvFailureDomain);
        CompactU8(&writer, socket->UvFailureCommand);
        CompactU8(&writer, socket->UvCompletion);
        CompactU8(&writer, (uint32_t)socket->FivrFailure);
        CompactU8(&writer, socket->FivrFailureCommand);
        CompactU8(&writer, socket->FivrCompletion);
        CompactU8(&writer, socket->FivrDetail);
        CompactU16(&writer, socket->UvVccin);
        CompactRapl(&writer, socket->RaplLimit);
        if (socket->PowerChanged) {
            CompactRapl(&writer, socket->PowerPrevious);
            CompactRapl(&writer, socket->PowerTarget);
        }
        if (socket->UvUncoreChanged) {
            CompactVarU64(&writer, socket->UvUncore);
            CompactVarU64(&writer, socket->UvUncoreTarget);
        }
        if (socket->IccChanged) {
            CompactVarU64(&writer, socket->IccPrevious);
            CompactVarU64(&writer, socket->IccTarget);
        } else if (iccMax != 0) {
            CompactVarU64(&writer, socket->IccPrevious);
        }
        if (socket->UvFivrChanged)
            for (size_t domain = 0; domain < 3; ++domain)
                CompactU32(&writer, socket->UvFivrPrevious[domain]);
        if (socket->C1eChanged) {
            CompactU8(&writer, CompactC1eFlags(socket->C1ePrevious));
            CompactU8(&writer, CompactC1eFlags(socket->C1eTarget));
        }
        if (socket->PmA01Changed) {
            CompactVarU64(&writer, socket->PmA01Previous);
            CompactVarU64(&writer, socket->PmA01Target);
        }
        if (socket->PmEpbChanged) CompactVarU64(&writer, socket->PmEpbPrevious);
    }
    if (writer.Failed) return 0;

    static const char alphabet[] =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    size_t prefix = sizeof(DIAGNOSTIC_COMPACT_PREFIX) - 1;
    size_t full = writer.Length / 3 * 4;
    size_t remainder = writer.Length % 3;
    size_t encoded = full + (remainder == 0 ? 0 : remainder == 1 ? 2 : 3);
    if (prefix + encoded >= size) return 0;
    for (size_t i = 0; i < prefix; ++i) out[i] = DIAGNOSTIC_COMPACT_PREFIX[i];
    size_t position = prefix;
    for (size_t i = 0; i < writer.Length; i += 3) {
        uint32_t first = writer.Data[i];
        uint32_t second = i + 1 < writer.Length ? writer.Data[i + 1] : 0;
        uint32_t third = i + 2 < writer.Length ? writer.Data[i + 2] : 0;
        uint32_t triple = (first << 16) | (second << 8) | third;
        out[position++] = alphabet[(triple >> 18) & 63];
        out[position++] = alphabet[(triple >> 12) & 63];
        if (i + 1 < writer.Length) out[position++] = alphabet[(triple >> 6) & 63];
        if (i + 2 < writer.Length) out[position++] = alphabet[triple & 63];
    }
    if (position != prefix + encoded) return 0;
    out[position] = 0;
    return 1;
}

/* Boot diagnostics are published for the Windows application, which reads UEFI
 * variables through GetFirmwareEnvironmentVariable. The QR code is regenerated
 * from this text, so only the text is stored; the compact payload is the
 * canonical form and legacy verbose text remains a fail-safe fallback. */
static const EFI_GUID mDiagGuid = {0x2F6A1D83, 0x4C57, 0x4E8B, {
    0xA9, 0x14, 0x7E, 0x62, 0x35, 0xD8, 0xB1, 0x90}};
static const CHAR16 mDiagName[] = {'X', 'V', '3', 'B', 'o', 'o', 't', 'D', 'i', 'a', 'g', 0};
#define DIAG_ATTRIBUTES (EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS | \
    EFI_VARIABLE_RUNTIME_ACCESS)

typedef struct {
    uint32_t Magic;
    uint16_t Version;
    uint16_t Length;
    char Text[1024];
} BOOT_DIAGNOSTIC;

#define BOOT_DIAGNOSTIC_MAGIC UINT32_C(0x44335856) /* "XV3D" */
#define BOOT_DIAGNOSTIC_VERSION 2
#define BOOT_DIAGNOSTIC_VERSION_LEGACY 1

static int FormatDiagnosticPayload(const BOOT_RESULT *result, char *text, size_t size)
{
    if (RenderCompactDiagnostics(result, text, size)) return BOOT_DIAGNOSTIC_VERSION;
    DIAGNOSTIC_OUTPUT output = {NULL, text, size, 0};
    text[0] = 0;
    RenderDiagnostics(result, &output);
    return output.TextLength != 0 ? BOOT_DIAGNOSTIC_VERSION_LEGACY : 0;
}

static void PublishDiagnostics(EFI_SYSTEM_TABLE *system, const BOOT_RESULT *result)
{
    EFI_RUNTIME_SERVICES *runtime = system->RuntimeServices;
    if (runtime == NULL || runtime->SetVariable == NULL) return;
    if (result->Topology == NULL && result->Error == NULL) return;
    static BOOT_DIAGNOSTIC record;
    int version = FormatDiagnosticPayload(result, record.Text, sizeof(record.Text));
    if (version == 0) return;
    record.Magic = BOOT_DIAGNOSTIC_MAGIC;
    record.Version = (uint16_t)version;
    size_t length = 0;
    while (length < sizeof(record.Text) && record.Text[length] != 0) ++length;
    record.Length = (uint16_t)length;
    runtime->SetVariable(mDiagName, &mDiagGuid, DIAG_ATTRIBUTES,
        8 + length, &record);
}

#include "SetupMenu.h"

static void EFIAPI EndOfDxe(EFI_EVENT event, void *context)
{
    PrepareS3(event, context);
    EFI_SYSTEM_TABLE *system = context;
    if (system != NULL && (mS3Status != S3Configured || !mS3DiagArmed))
        (void)ClearS3Diag(system->RuntimeServices);
    if (mSetupForm == NULL) return;
    const char *s3 = mSetupBoot.Values.Enabled ? S3StatusText() : "skipped";
    if (mS3Status == S3SocketSetup || mS3Status == S3Configured) {
        const BOOT_RESULT result = {&mS3Topology, NULL, s3, mS3Status == S3Configured};
        SetupBootStatus(&result);
    } else {
        CHAR16 text[64];
        *Append(text, s3) = 0;
        SetupSetText(SetupS3Token, text);
    }
}

static void DrawDiagnosticQr(EFI_SYSTEM_TABLE *system, const BOOT_RESULT *result)
{
    if (result->Topology == NULL && result->Error == NULL) return;
    // Large buffers are static: the driver never runs this concurrently and a
    // 10 KiB stack frame would pull in the MSVC stack probe.
    static char text[2048];
    static uint8_t qr[qrcodegen_BUFFER_LEN_MAX];
    static uint8_t temp[qrcodegen_BUFFER_LEN_MAX];
    if (FormatDiagnosticPayload(result, text, sizeof(text)) == 0) return;
    if (!EncodeQrText(text, qr, temp)) return;
    int size = qrcodegen_getSize(qr);
    EFI_BOOT_SERVICES *boot = system->BootServices;
    if (boot->AllocatePool == NULL || boot->FreePool == NULL) return;
    uint8_t *modules = NULL;
    if (EFI_ERROR(boot->AllocatePool(4, (size_t)size * (size_t)size, (void **)&modules)) || modules == NULL) return;
    for (int y = 0; y < size; ++y)
        for (int x = 0; x < size; ++x)
            modules[y * size + x] = qrcodegen_getModule(qr, x, y) ? 1 : 0;
    DrawGraphicsQr(system, modules, size);
    boot->FreePool(modules);
}

static void ShowBootResult(EFI_SYSTEM_TABLE *system, const TOPOLOGY *topology, const char *error, const char *s3)
{
    BOOT_RESULT result = {topology, error, s3, error == NULL && topology->Count != 0};
    for (size_t i = 0; result.Applied && i < topology->Count; ++i)
        result.Applied = topology->Sockets[i].Stage == Applied;
    SetupBootStatus(&result);
#ifdef TURBO_UNLOCK_TEST
    // The caller may pass a stack topology; keep a copy for post-boot assertions.
    if (result.Topology != NULL) {
        mLastBootTopology = *result.Topology;
        mLastBootResult = result;
        mLastBootResult.Topology = &mLastBootTopology;
    } else {
        mLastBootResult = result;
    }
#endif
    BADGE_STATUS badge = BadgeGood;
    if (mSetupSource == SetupInvalid) badge = BadgeFailed;
    else if (!mSetupBoot.Values.Enabled) badge = BadgeDisabled;
    else if (!result.Applied) badge = BadgeFailed;
    else if (mSetupSocketMismatch || mS3Status != S3Configured) badge = BadgeWarning;
    if (!DrawGraphicsBadge(system, badge)) DrawTextBadge(system->ConOut, badge);
    DrawDiagnosticQr(system, &result);
    PublishDiagnostics(system, &result);
}

static void EFIAPI ReadyToBoot(EFI_EVENT event, void *context)
{
    EFI_SYSTEM_TABLE *system = context;
    EFI_BOOT_SERVICES *boot = system->BootServices;
    if (boot->CloseEvent(event) != EFI_SUCCESS) return;
    SetupReadBoot(system);
    SetupRegister(system);
    SetupApplyIntelPolicies(system);
    if (!mSetupBoot.Values.Enabled) {
        ShowBootResult(system, NULL, "disabled", "skipped");
        return;
    }
    const char *s3 = S3StatusText();
    TOPOLOGY topology;
    EFI_MP_SERVICES *mp;
    const char *error = GetTopology(boot, &mp, &topology);
    if (mS3Status == S3SocketSetup || mS3Status == S3Configured) {
        // The S3 pass already configured (and possibly locked) the sockets. Re-probing
        // here would see our own OC Lock after the table was written and report a false
        // "check failed", so the saved topology is rendered instead. The power policy
        // does not depend on that chain and is still applied.
        if (error == NULL) ApplyPowerPolicy(mp, &topology);
        ShowBootResult(system, &mS3Topology, NULL, s3);
        // The S3 table is written; show the standard end-of-POST code instead of
        // leaving the last intermediate S3 checkpoint on the board display.
        if (mS3Status == S3Configured) WritePostCode(0xAA);
        return;
    }
    if (error == NULL && ProbeSockets(mp, &topology)) ApplySockets(mp, &topology);
    ShowBootResult(system, &topology, error, s3);
}

EFI_STATUS EFIAPI TurboUnlockEntry(EFI_HANDLE image, EFI_SYSTEM_TABLE *system)
{
    (void)image;
    (void)mRelocationAnchor;
    if (system == NULL || system->BootServices == NULL) return EFI_INVALID_PARAMETER;
    EFI_BOOT_SERVICES *boot = system->BootServices;
    if (boot->CreateEventEx == NULL || boot->LocateProtocol == NULL || boot->CloseEvent == NULL || boot->Stall == NULL) {
        return EFI_UNSUPPORTED;
    }
    mSetupBootRead = 0;
    mRuntime = system->RuntimeServices;
    /* Bind the variable to this boot cycle before any driver event can arm it. */
    if (mRuntime != NULL && mRuntime->SetVariable != NULL) (void)ClearS3Diag(mRuntime);
    EFI_EVENT event;
    EFI_STATUS status = boot->CreateEventEx(EVT_NOTIFY_SIGNAL, TPL_CALLBACK, ReadyToBoot, system, &mReadyToBootGuid, &event);
    if (status == EFI_SUCCESS) {
        EFI_EVENT endOfDxe;
        if (boot->CreateEventEx(EVT_NOTIFY_SIGNAL, TPL_CALLBACK, EndOfDxe, system,
            &mEndOfDxeGuid, &endOfDxe) != EFI_SUCCESS) mS3Status = S3Event;
    }
    return status;
}
