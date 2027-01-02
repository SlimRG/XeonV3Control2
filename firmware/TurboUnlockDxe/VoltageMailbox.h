#ifndef TURBO_UNLOCK_VOLTAGE_MAILBOX_H
#define TURBO_UNLOCK_VOLTAGE_MAILBOX_H

#define MAX_SOCKETS 4
#define MAX_CORES 18
#define UV_DOMAIN_COUNT 2
#define AP_TIMEOUT_US 250000
#define MAILBOX_POLL_LIMIT 100000
#define TARGET_SIGNATURE UINT32_C(0x306F2)
#define MSR_BIOS_SIGN_ID UINT32_C(0x8B)
#define MSR_OC_MAILBOX UINT32_C(0x150)
#define MSR_RAPL_POWER_UNIT UINT32_C(0x606)
#define MSR_PACKAGE_POWER_LIMIT UINT32_C(0x610)
#define MSR_PKG_CURRENT_LIMIT UINT32_C(0x601)
#define MSR_POWER_CTL UINT32_C(0x1FC)
#define MSR_EPB_CONTROL UINT32_C(0xA01)
#define MSR_EPB UINT32_C(0x1B0)
#define C1E_ENABLE (UINT64_C(1) << 1)
#define PERF_P_LIMIT (UINT64_C(1) << 0)
#define ENERGY_EFFICIENT_TURBO (UINT64_C(1) << 19)
#define POWER_PERFORMANCE_SWITCH (UINT64_C(1) << 24)
#define PKG_CSTATE_LATENCY_NEG (UINT64_C(1) << 30)
#define ICC_MAX_MASK UINT64_C(0x1FFF)
#define ICC_LOCK (UINT64_C(1) << 31)
#define MSR_FLEX_RATIO UINT32_C(0x194)
#define MSR_PLATFORM_INFO UINT32_C(0xCE)
#define RATIO_LIMIT_WRITABLE (UINT64_C(1) << 28)
#define OC_LOCK (UINT64_C(1) << 20)
#define MSR_LOCK (UINT64_C(1) << 63)

/* Overclock RAPL package limits, in watts. */
#define OVERRIDE_PL1_WATTS 250U
#define OVERRIDE_PL2_WATTS 300U
#define POWER_PL1_MASK UINT64_C(0x7FFF)
#define POWER_PL2_MASK (UINT64_C(0x7FFF) << 32)
#define POWER_PL1_ENABLE (UINT64_C(1) << 15)
#define POWER_PL2_ENABLE (UINT64_C(1) << 47)
#define POWER_TAU_MASK (UINT64_C(0x7F) << 17)
#define POWER_TAU_SHIFT 17
#define MAILBOX_BUSY (UINT64_C(1) << 63)

/* Keep the package power fields identical on boot and S3 resume. */
static uint64_t EncodePowerLimit(uint64_t limit, uint32_t pl1, uint32_t pl2, uint32_t tau, uint32_t scale,
    uint8_t mask)
{
    uint64_t target = limit;
    if (mask & 1) target |= POWER_PL1_ENABLE; else target &= ~POWER_PL1_ENABLE;
    if (mask & 2) target |= POWER_PL2_ENABLE; else target &= ~POWER_PL2_ENABLE;
    target = (target & ~POWER_PL1_MASK) | ((uint64_t)pl1 * scale & POWER_PL1_MASK);
    target = (target & ~POWER_PL2_MASK) | (((uint64_t)pl2 * scale) << 32 & POWER_PL2_MASK);
    if (tau != 0) target = (target & ~POWER_TAU_MASK) | ((uint64_t)tau << POWER_TAU_SHIFT);
    return target;
}

/* OC mailbox command 0x15 payload bits. Bit 0 keeps FIVR faults (OVP/OCP) enabled;
   bit 1 is FIVR efficiency management. Never write this command without bit 0. */
#define FIVR_FAULTS_ENABLE UINT32_C(1)
/* 0x14 is experimental. A zero or undocumented payload cannot confirm bit 0,
   but only a definite "faults disabled" (bit 1 set, bit 0 clear) blocks an apply. */
#define UV_FAULTS_CONFIRMED(r) ((r) == FIVR_FAULTS_ENABLE || (r) == (FIVR_FAULTS_ENABLE | 2U))
#define UV_FAULTS_DEFINITELY_DISABLED(r) ((r) == 2U)
#define FIVR_EFFICIENCY_MANAGEMENT UINT32_C(2)

typedef enum { UvCommandOk, UvBusyBefore, UvBusyAfter, UvRejected } UV_COMMAND_STATUS;

typedef struct {
    uint32_t A, B, C, D;
} CPU_REGISTERS;

typedef struct {
    uint32_t Id;
    size_t Processor;
} CORE;

// Probe each physical core once, preferring its BSP thread where available.
static int RememberCore(CORE cores[MAX_CORES], size_t *count, uint32_t id, size_t processor, size_t bsp)
{
    size_t i = 0;
    while (i < *count && cores[i].Id != id) ++i;
    if (i == *count) {
        if (i == MAX_CORES) return 0;
        cores[i] = (CORE){id, processor};
        ++*count;
    }
    if (processor == bsp) cores[i].Processor = processor;
    return 1;
}

#ifdef TURBO_UNLOCK_TEST
static CPU_REGISTERS Cpuid(uint32_t leaf);
static int UvPackageId(uint32_t *id);
static uint64_t ReadMsr(uint32_t index);
static void WriteMsr(uint32_t index, uint64_t value);
#else
static CPU_REGISTERS Cpuid(uint32_t leaf)
{
    CPU_REGISTERS result;
    __asm__ volatile ("cpuid" : "=a" (result.A), "=b" (result.B), "=c" (result.C), "=d" (result.D)
                      : "a" (leaf), "c" (0U) : "memory");
    return result;
}

static int UvPackageId(uint32_t *id)
{
    if (Cpuid(0).A < 0xB) return 0;
    CPU_REGISTERS r;
    __asm__ volatile ("cpuid" : "=a" (r.A), "=b" (r.B), "=c" (r.C), "=d" (r.D)
                      : "a" (0xBU), "c" (1U) : "memory");
    if (((r.C >> 8) & 0xFFU) != 2 || !(r.B & 0xFFFFU)) return 0;
    *id = r.D >> (r.A & 31U);
    return 1;
}

static uint64_t ReadMsr(uint32_t index)
{
    uint32_t low, high;
    __asm__ volatile ("rdmsr" : "=a" (low), "=d" (high) : "c" (index) : "memory");
    return ((uint64_t)high << 32) | low;
}

static void WriteMsr(uint32_t index, uint64_t value)
{
    __asm__ volatile ("wrmsr" : : "c" (index), "a" ((uint32_t)value), "d" ((uint32_t)(value >> 32)) : "memory");
}

#endif

static int UvSupportedCpu(CPU_REGISTERS vendor, CPU_REGISTERS signature)
{
    return vendor.A >= 6 && vendor.B == 0x756E6547 && vendor.D == 0x49656E69 && vendor.C == 0x6C65746E &&
           signature.A == TARGET_SIGNATURE && (signature.D & (1U << 5)) && !(signature.C & (1U << 31));
}

static uint32_t ReadMicrocode(void)
{
    WriteMsr(MSR_BIOS_SIGN_ID, 0);
    Cpuid(1);
    return (uint32_t)(ReadMsr(MSR_BIOS_SIGN_ID) >> 32);
}

static int ReadIdleMailbox(uint64_t *response)
{
    for (size_t poll = 0; poll < MAILBOX_POLL_LIMIT; ++poll) {
        *response = ReadMsr(MSR_OC_MAILBOX);
        if ((*response & MAILBOX_BUSY) == 0) return 1;
        __asm__ volatile ("pause");
    }
    return 0;
}

#define UV_MASK UINT32_C(0xFFE00000)
#define UV_OVERRIDE UINT32_C(0x00100000)
#define UV_VERIFY_MASK (UV_MASK | UV_OVERRIDE)
typedef struct { uint32_t Id; int32_t Mv[UV_DOMAIN_COUNT]; uint32_t Reserved; } UV_ENTRY;
#define UV_ALL_PACKAGES UINT32_MAX

static int UvIsCommonProfile(const volatile UV_ENTRY *entries, size_t count)
{
    return count == 1 && entries[0].Id == UV_ALL_PACKAGES;
}

static const volatile UV_ENTRY *UvFindEntry(const volatile UV_ENTRY *entries, size_t count, uint32_t id)
{
    if (UvIsCommonProfile(entries, count)) return &entries[0];
    const volatile UV_ENTRY *match = NULL;
    for (size_t i = 0; i < count; ++i) {
        if (entries[i].Id == UV_ALL_PACKAGES) return NULL;
        if (entries[i].Id != id) continue;
        if (match) return NULL;
        match = &entries[i];
    }
    return match;
}

static const uint32_t mUvDomains[UV_DOMAIN_COUNT] = {0, 2};

static int UvValid(int32_t mv, size_t domain)
{
    int32_t limit;
    if (domain == 0) limit = SETUP_CORE_LIMIT;
    else if (domain == 1) limit = SETUP_CACHE_LIMIT;
    else if (domain == 2) limit = SETUP_SA_LIMIT;
    else return 0;
    return mv >= -limit && mv <= limit;
}
static uint32_t UvEncode(int32_t mv)
{
    /* Round the signed 1/1024 V offset away from zero at half a millivolt. */
    int32_t ticks = (mv * 1024 + (mv >= 0 ? 500 : -500)) / 1000;
    return ((uint32_t)ticks & 0x7FFU) << 21;
}
static UV_COMMAND_STATUS UvExchange(uint32_t domain, uint32_t command, uint32_t payload,
    uint32_t *result, uint8_t *completion)
{
    uint64_t response;
    if (!ReadIdleMailbox(&response)) return UvBusyBefore;
    WriteMsr(MSR_OC_MAILBOX, MAILBOX_BUSY | ((uint64_t)domain << 40) | ((uint64_t)command << 32) | payload);
    if (!ReadIdleMailbox(&response)) return UvBusyAfter;
    *completion = (uint8_t)(response >> 32);
    *result = (uint32_t)response;
    return *completion == 0 ? UvCommandOk : UvRejected;
}

static UV_COMMAND_STATUS UvProgramOffset(size_t index, uint32_t target, uint8_t *changed, uint8_t *completion)
{
    // The MP service can terminate an AP at any instruction. Record the pending
    // domain before WRMSR so a timeout during the transaction also triggers rollback.
    uint8_t before = *changed;
    *changed |= (uint8_t)(1U << index);
    uint32_t response;
    UV_COMMAND_STATUS status = UvExchange(mUvDomains[index], 0x11, target, &response, completion);
    if (status == UvBusyBefore) *changed = before;
    return status;
}

static UV_COMMAND_STATUS UvReadRatio(uint64_t platformInfo, uint8_t *ratio)
{
    uint32_t response;
    uint8_t completion;
    UV_COMMAND_STATUS status = UvExchange(0, 0x01, 0, &response, &completion);
    if (status == UvCommandOk) {
        uint8_t base = (uint8_t)(platformInfo >> 8);
        *ratio = base && (uint8_t)response > base ? (uint8_t)response : 0;
    }
    return status;
}

#endif
