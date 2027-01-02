#ifndef TURBO_UNLOCK_SETUP_MENU_H
#define TURBO_UNLOCK_SETUP_MENU_H

#include "SetupFormData.h"
#include "HiiForms.h"

typedef struct HII_DATABASE HII_DATABASE;
struct HII_DATABASE {
    EFI_STATUS (EFIAPI *NewPackageList)(HII_DATABASE *, const void *, EFI_HANDLE, void **);
    void *RemovePackageList;
    void *UpdatePackageList;
    EFI_STATUS (EFIAPI *ListPackageLists)(HII_DATABASE *, uint8_t, const EFI_GUID *, size_t *, EFI_HANDLE **);
    EFI_STATUS (EFIAPI *ExportPackageLists)(HII_DATABASE *, EFI_HANDLE, size_t *, void *);
};
_Static_assert(offsetof(HII_DATABASE, ListPackageLists) == 24 &&
    offsetof(HII_DATABASE, ExportPackageLists) == 32, "HII database protocol ABI");

typedef struct HII_ROUTING HII_ROUTING;
struct HII_ROUTING {
    void *BeforeBlockToConfig[3];
    EFI_STATUS (EFIAPI *BlockToConfig)(HII_ROUTING *, const CHAR16 *, const uint8_t *, size_t, CHAR16 **, const CHAR16 **);
    EFI_STATUS (EFIAPI *ConfigToBlock)(HII_ROUTING *, const CHAR16 *, uint8_t *, size_t *, const CHAR16 **);
};

typedef struct HII_STRING HII_STRING;
struct HII_STRING {
    void *NewString, *GetString;
    EFI_STATUS (EFIAPI *SetString)(HII_STRING *, void *, uint16_t, const char *, const CHAR16 *, const void *);
};

typedef struct HII_ACCESS HII_ACCESS;
struct HII_ACCESS {
    EFI_STATUS (EFIAPI *ExtractConfig)(HII_ACCESS *, const CHAR16 *, const CHAR16 **, CHAR16 **);
    EFI_STATUS (EFIAPI *RouteConfig)(HII_ACCESS *, const CHAR16 *, const CHAR16 **);
    EFI_STATUS (EFIAPI *Callback)(HII_ACCESS *, size_t, uint16_t, uint8_t, void *, size_t *);
};

static const EFI_GUID mHiiDatabaseGuid = {0xEF9FC172,0xA1B2,0x4693,{0xB3,0x27,0x6D,0x32,0xFC,0x41,0x60,0x42}};
static const EFI_GUID mHiiRoutingGuid = {0x587E72D7,0xCC50,0x4F79,{0x82,0x09,0xCA,0x29,0x1F,0xC1,0xA1,0x0F}};
static const EFI_GUID mHiiStringGuid = {0x0FD96974,0x23AA,0x4CDC,{0xB9,0xCB,0x98,0xD1,0x77,0x50,0x32,0x2A}};
static const EFI_GUID mHiiAccessGuid = {0x330D4706,0xF2A0,0x4E4F,{0xA3,0x69,0xB6,0x6F,0xA8,0xD5,0x43,0x85}};
static const EFI_GUID mDevicePathGuid = {0x09576E91,0x6D3F,0x11D2,{0x8E,0x39,0x00,0xA0,0xC9,0x69,0x72,0x3B}};

static const struct {
    uint8_t Vendor[4];
    EFI_GUID Guid;
    uint8_t End[4];
} mSetupDevicePath = {{1,4,20,0}, SETUP_GUID, {0x7F,0xFF,4,0}};
_Static_assert(sizeof(mSetupDevicePath) == 24, "Setup vendor device path layout");

static EFI_SYSTEM_TABLE *mSetupSystem;
static HII_ROUTING *mRouting;
static HII_DATABASE *mHiiDatabase;
static HII_STRING *mHiiString;
static void *mSetupForm;
static uint32_t mSetupIds[MAX_SOCKETS];
static size_t mSetupCount;
static int mReportedSource = -1;

// The embedded firmware Setup page is intentionally English-only. The application
// does not advertise or switch languages for this page; any localized display
// would require rebuilding the firmware resource and re-auditing the form.
static int SetupSetText(uint16_t id, const CHAR16 *text)
{
    return mSetupForm != NULL && mHiiString != NULL && mHiiString->SetString != NULL &&
        !EFI_ERROR(mHiiString->SetString(mHiiString, mSetupForm, id, "en-US", text, NULL));
}

static CHAR16 *SetupHex(CHAR16 *out, uint32_t value, size_t digits)
{
    for (size_t i = digits; i != 0; --i) *out++ = "0123456789abcdef"[(value >> ((i - 1) * 4)) & 15];
    return out;
}

static CHAR16 *SetupHexBytes(CHAR16 *out, const void *buffer, size_t size)
{
    const uint8_t *bytes = buffer;
    for (size_t i = 0; i < size; ++i) out = SetupHex(out, bytes[i], 2);
    return out;
}

static CHAR16 *SetupConfigHeader(CHAR16 *out)
{
    out = SetupHexBytes(Append(out, "GUID="), &mSetupGuid, sizeof(mSetupGuid));
    out = Append(out, "&NAME=");
    for (size_t i = 0; mSetupName[i] != 0; ++i) out = SetupHex(out, mSetupName[i], 4);
    return SetupHexBytes(Append(out, "&PATH="), &mSetupDevicePath, sizeof(mSetupDevicePath));
}

static CHAR16 SetupLower(CHAR16 character)
{
    return character >= 'A' && character <= 'Z' ? character + ('a' - 'A') : character;
}

static const CHAR16 *SetupMatchHeader(const CHAR16 *request, const CHAR16 *header, const CHAR16 *end)
{
    for (; header != end; ++request, ++header) {
        if (*request == 0 || SetupLower(*request) != SetupLower(*header)) return NULL;
    }
    return *request == 0 || *request == '&' ? request : NULL;
}

static void SetupShowVccin(const SETUP_SETTINGS *settings)
{
    CHAR16 value[32];
    uint32_t setpoint = UvEffectiveVccin(settings);
    CHAR16 *out = value;
    if (UvVccinValid(setpoint)) {
        uint32_t mv = UvVccinMillivolts(setpoint);
        out = AppendNumber(out, mv / 1000);
        *out++ = '.';
        *out++ = (CHAR16)('0' + (mv / 100) % 10);
        *out++ = (CHAR16)('0' + (mv / 10) % 10);
        *out++ = (CHAR16)('0' + mv % 10);
        out = Append(out, " V");
    } else {
        out = Append(out, setpoint == 0 ? "Not configured" : "Invalid setpoint");
    }
    *out = 0;
    SetupSetText(SetupVccinToken, value);
}

static void SetupReadMenu(SETUP_SETTINGS *settings)
{
    SETUP_SOURCE source = SetupRead(mSetupSystem->RuntimeServices, settings);
    if (settings->Values.Undervolt == UvPerSocket) {
        if (SetupIdsMatch(settings, mSetupCount, mSetupIds)) {
            uint8_t reordered[SETUP_SOCKET_LIMIT][2];
            for (size_t i = 0; i < mSetupCount; ++i) {
                size_t saved = 0;
                while (settings->PackageIds[saved] != mSetupIds[i]) ++saved;
                for (size_t d = 0; d < 2; ++d) reordered[i][d] = settings->Values.Socket[saved][d];
            }
            for (size_t i = 0; i < mSetupCount; ++i)
                for (size_t d = 0; d < 2; ++d) settings->Values.Socket[i][d] = reordered[i][d];
        } else {
            settings->Values.Undervolt = UvOff;
            for (size_t i = 0; i < MAX_SOCKETS; ++i)
                settings->Values.Socket[i][0] = settings->Values.Socket[i][1] = 0;
            source = SetupInvalid;
        }
    }
    if ((int)source != mReportedSource) {
        CHAR16 description[96];
        *Append(description, source == SetupImage ? "BIOS image" : source == SetupNvram ?
            "UEFI" : "Invalid profile - review and save") = 0;
        if (SetupSetText(SetupSourceToken, description)) mReportedSource = (int)source;
    }
    SetupShowVccin(settings);
}

static EFI_STATUS EFIAPI SetupExtract(HII_ACCESS *access, const CHAR16 *request, const CHAR16 **progress, CHAR16 **results)
{
    (void)access;
    if (progress == NULL || results == NULL) return EFI_INVALID_PARAMETER;
    *progress = request;
    *results = NULL;
    CHAR16 whole[192];
    CHAR16 *end = SetupConfigHeader(whole);
    const CHAR16 *suffix = request == NULL ? NULL : SetupMatchHeader(request, whole, end);
    if (request != NULL && suffix == NULL) return EFI_NOT_FOUND;
    SETUP_SETTINGS values = mSetupDefaults;
    SetupReadMenu(&values);
    uint32_t vccin = UvEffectiveVccin(&values);
    if (SetupWord(values.Vccin) == 0 && UvVccinValid(vccin)) {
        values.Vccin[0] = (uint8_t)vccin;
        values.Vccin[1] = (uint8_t)(vccin >> 8);
    }
    /* Show the live package limits until the user enters explicit values. */
    uint64_t live = ReadMsr(MSR_PACKAGE_POWER_LIMIT);
    uint32_t unit = ReadMsr(MSR_RAPL_POWER_UNIT) & 0xF;
    uint32_t powerScale = unit < 32 ? 1U << unit : 0;
    if (powerScale != 0) {
        if (SetupWord(values.LongLimit) == 0) {
            uint16_t watts = (uint16_t)((live & POWER_PL1_MASK) / powerScale);
            values.LongLimit[0] = (uint8_t)watts;
            values.LongLimit[1] = (uint8_t)(watts >> 8);
        }
        if (SetupWord(values.ShortLimit) == 0) {
            uint16_t watts = (uint16_t)(((live >> 32) & 0x7FFF) / powerScale);
            values.ShortLimit[0] = (uint8_t)watts;
            values.ShortLimit[1] = (uint8_t)(watts >> 8);
        }
    }
    if (values.Tau == 0) values.Tau = (uint8_t)((live >> POWER_TAU_SHIFT) & 0x7F);
    if (suffix != NULL && *suffix != 0)
        return mRouting->BlockToConfig(mRouting, request, (const uint8_t *)&values, sizeof(values), results, progress);

    *SetupHex(Append(end, "&OFFSET=0&WIDTH="), sizeof(values), 4) = 0;
    const CHAR16 *unused;
    EFI_STATUS status = mRouting->BlockToConfig(mRouting, whole, (const uint8_t *)&values, sizeof(values), results, &unused);
    if (status == EFI_SUCCESS) *progress = suffix;
    return status;
}

static EFI_STATUS EFIAPI SetupRoute(HII_ACCESS *access, const CHAR16 *configuration, const CHAR16 **progress)
{
    (void)access;
    if (progress == NULL || configuration == NULL) return EFI_INVALID_PARAMETER;
    *progress = configuration;
    CHAR16 header[160];
    CHAR16 *end = SetupConfigHeader(header);
    const CHAR16 *suffix = SetupMatchHeader(configuration, header, end);
    if (suffix == NULL) return EFI_NOT_FOUND;
    if (*suffix == 0) return EFI_INVALID_PARAMETER;
    SETUP_SETTINGS settings = mSetupDefaults;
    SetupReadMenu(&settings);
    size_t size = sizeof(settings);
    EFI_STATUS status = mRouting->ConfigToBlock(mRouting, configuration, (uint8_t *)&settings, &size, progress);
    if (EFI_ERROR(status)) return status;
    if (*progress == NULL || **progress != 0 ||
        (settings.Values.Undervolt == UvPerSocket && (mSetupCount == 0 || mSetupCount > SETUP_SOCKET_LIMIT))) {
        *progress = suffix;
        return EFI_INVALID_PARAMETER;
    }
    if (settings.BugFivr) {
        uint32_t setpoint = UvEffectiveVccin(&settings);
        if (!UvVccinValid(setpoint)) {
            *progress = suffix;
            return EFI_INVALID_PARAMETER;
        }
        settings.Vccin[0] = (uint8_t)setpoint;
        settings.Vccin[1] = (uint8_t)(setpoint >> 8);
    }

    /* HII may update only the edited fields. Regenerate the metadata for the
       current layout and mode instead of persisting metadata from the old record. */
    settings.Version = mSetupDefaults.Version;
    settings.Count = settings.Values.Undervolt == UvPerSocket ? (uint8_t)mSetupCount : 0;
    for (size_t i = 0; i < sizeof(settings.Reserved); ++i) settings.Reserved[i] = 0;
    for (size_t i = 0; i < SETUP_SOCKET_LIMIT; ++i)
        settings.PackageIds[i] = i < settings.Count ? mSetupIds[i] : 0;
    if (!SetupSettingsValid(&settings, sizeof(settings), SETUP_ATTRIBUTES)) {
        *progress = suffix;
        return EFI_INVALID_PARAMETER;
    }

    SetupReadBoot(mSetupSystem);
    EFI_RUNTIME_SERVICES *runtime = mSetupSystem->RuntimeServices;
    status = runtime->SetVariable(mSetupName, &mSetupGuid, SETUP_ATTRIBUTES, sizeof(settings), &settings);
    if (EFI_ERROR(status)) *progress = configuration;
    else SetupReadMenu(&settings);
    return status;
}

static EFI_STATUS EFIAPI SetupCallback(HII_ACCESS *access, size_t action, uint16_t question,
    uint8_t type, void *value, size_t *request)
{
    (void)access;
    (void)action;
    (void)question;
    (void)type;
    (void)value;
    (void)request;
    return EFI_UNSUPPORTED;
}

static HII_ACCESS mSetupAccess = {SetupExtract, SetupRoute, SetupCallback};

static void SetupRegister(EFI_SYSTEM_TABLE *system)
{
    EFI_BOOT_SERVICES *boot = system->BootServices;
    EFI_RUNTIME_SERVICES *runtime = system->RuntimeServices;
    if (mSetupForm != NULL || runtime == NULL || runtime->SetVariable == NULL || runtime->GetVariable == NULL ||
        boot->InstallMultipleProtocolInterfaces == NULL || boot->UninstallMultipleProtocolInterfaces == NULL) return;
    void *database = NULL, *routing = NULL, *strings = NULL;
    if (boot->LocateProtocol(&mHiiDatabaseGuid, NULL, &database) != EFI_SUCCESS || database == NULL ||
        boot->LocateProtocol(&mHiiRoutingGuid, NULL, &routing) != EFI_SUCCESS || routing == NULL) return;
    HII_DATABASE *hii = database;
    mRouting = routing;
    mHiiDatabase = hii;
    if (hii->NewPackageList == NULL || mRouting->BlockToConfig == NULL || mRouting->ConfigToBlock == NULL) return;
    if (boot->LocateProtocol(&mHiiStringGuid, NULL, &strings) == EFI_SUCCESS) mHiiString = strings;

    mSetupSystem = system;
    mSetupCount = 0;
    TOPOLOGY topology;
    EFI_MP_SERVICES *mp;
    if (GetTopology(boot, &mp, &topology) == NULL && SetupPackageIds(mp, &topology, mSetupIds))
        mSetupCount = topology.Count;
    mSetupPackages[SetupPerSocketCondition] = mSetupCount != 0 ? 0x47 : 0x46;
    for (size_t i = 0; i < MAX_SOCKETS; ++i) {
        uint8_t suppress = i < mSetupCount ? 0x47 : 0x46;
        mSetupPackages[mSetupSlotConditions[i]] = suppress;
        mSetupPackages[mSetupCpuConditions[i]] = suppress;
    }
    mSetupPackages[mSetupCpuConditions[MAX_SOCKETS]] = mSetupCount ? 0x46 : 0x47;

    EFI_HANDLE handle = NULL;
    if (boot->InstallMultipleProtocolInterfaces(&handle, &mDevicePathGuid, &mSetupDevicePath, &mHiiAccessGuid,
        &mSetupAccess, &mSetupGuid, &mSetupForm, NULL) != EFI_SUCCESS) return;
    if (hii->NewPackageList(hii, mSetupPackages, handle, &mSetupForm) != EFI_SUCCESS || mSetupForm == NULL) {
        boot->UninstallMultipleProtocolInterfaces(handle, &mSetupGuid, &mSetupForm, &mHiiAccessGuid,
            &mSetupAccess, &mDevicePathGuid, &mSetupDevicePath, NULL);
        mSetupForm = NULL;
        return;
    }
    SETUP_SETTINGS values;
    SetupReadMenu(&values);
}

/* Applies the two AMI Setup policies through their own variable. The HII
 * package list is parsed at boot, so the driver works on any board layout.
 * The page never shows "Unchanged": a zero field is mirrored from the value
 * the platform actually holds. */
static const CHAR16 mIntelSetupName[] = {'I','n','t','e','l','S','e','t','u','p',0};
static const char *const mPolicyTStatesPrompts[] = {"ACPI T-States"};
static const char *const mPolicyPowerPrompts[] = {"Power Technology"};
static const char *const mPolicyPerfPrompts[] = {"PERF_P_LIMIT"};
static const char *const mPolicyFivrPrompts[] = {"FIVR Efficiency Management"};
static const char *const mPolicyFaultsPrompts[] = {"FIVR Faults"};
static const char *const mPolicyTStatesLabels[] = {"disable", "enable"};
static const char *const mPolicyPowerLabels[] = {"disable", "energy efficient", "custom"};
static const char *const mPolicyPerfLabels[] = {"disable"};
static const char *const mPolicyFivrLabels[] = {"disable"};
static const char *const mPolicyFaultsLabels[] = {"enable"};
static const char *const mTimingPrompts[] = {"CAS Latency", "tRCD", "tRP", "tRAS", "tRFC", "tWR",
    "Command Timing", "Refresh Rate"};
static const char *const mTimingLabels[] = {"CL", "tRCD", "tRP", "tRAS", "tRFC", "tWR", "CMD", "REF"};
enum { TimingCount = 8 };

static size_t SetupPolicyTargets(HII_POLICY_TARGET *targets)
{
    targets[0] = (HII_POLICY_TARGET){mPolicyTStatesPrompts, 1, "IntelSetup", mPolicyTStatesLabels, 2};
    targets[1] = (HII_POLICY_TARGET){mPolicyPowerPrompts, 1, "IntelSetup", mPolicyPowerLabels, 3};
    targets[2] = (HII_POLICY_TARGET){mPolicyPerfPrompts, 1, "IntelSetup", mPolicyPerfLabels, 1};
    targets[3] = (HII_POLICY_TARGET){mPolicyFivrPrompts, 1, "IntelSetup", mPolicyFivrLabels, 1};
    // Guard: the efficiency setting is only touched while the OVP/OCP protection is on.
    targets[4] = (HII_POLICY_TARGET){mPolicyFaultsPrompts, 1, "IntelSetup", mPolicyFaultsLabels, 1};
    // Read-only: the current memory timings for the boot diagnostics.
    for (size_t i = 0; i < TimingCount; ++i)
        targets[5 + i] = (HII_POLICY_TARGET){&mTimingPrompts[i], 1, "IntelSetup", NULL, 0};
    return 5 + TimingCount;
}

static char *AppendDecimal(char *out, uint32_t value)
{
    char digits[10];
    size_t count = 0;
    do {
        digits[count++] = (char)('0' + value % 10);
        value /= 10;
    } while (value != 0);
    while (count != 0) *out++ = digits[--count];
    return out;
}

/* Formats the live timing values into mMemoryTimings (declared by TurboUnlockDxe.c). */
static void SetupFormatMemoryTimings(EFI_BOOT_SERVICES *boot, EFI_RUNTIME_SERVICES *runtime,
    const HII_POLICY *policies, size_t first, size_t count)
{
    mMemoryTimings[0] = 0;
    mMemoryTimingMask = 0;
    for (size_t i = 0; i < TimingCount; ++i) mMemoryTimingValues[i] = 0;
    const HII_POLICY *location = NULL;
    for (size_t i = first; i < first + count; ++i)
        if (policies[i].Found) { location = &policies[i]; break; }
    if (location == NULL) return;
    size_t size = 0;
    uint32_t attributes = 0;
    if (runtime->GetVariable(mIntelSetupName, &location->Guid, &attributes, &size, NULL) != EFI_BUFFER_TOO_SMALL ||
        size == 0) return;
    uint8_t *data = NULL;
    if (boot->AllocatePool(4, size, (void **)&data) != EFI_SUCCESS || data == NULL) return;
    if (runtime->GetVariable(mIntelSetupName, &location->Guid, &attributes, &size, data) == EFI_SUCCESS) {
        char *out = mMemoryTimings;
        const char prefix[] = "RAM: ";
        for (size_t i = 0; i < sizeof(prefix) - 1; ++i) *out++ = prefix[i];
        for (size_t i = 0; i < count && out + 12 < mMemoryTimings + sizeof(mMemoryTimings); ++i) {
            const HII_POLICY *policy = &policies[first + i];
            if (!policy->Found || policy->Offset + policy->Width > size) continue;
            uint32_t value = 0;
            for (size_t b = 0; b < policy->Width; ++b)
                value |= (uint32_t)data[policy->Offset + b] << (8 * b);
            if (value == 0) continue;
            mMemoryTimingMask |= (uint8_t)(1U << i);
            mMemoryTimingValues[i] = value;
            if (out != mMemoryTimings + sizeof(prefix) - 1) *out++ = ' ';
            for (const char *label = mTimingLabels[i]; *label != 0; ++label) *out++ = *label;
            *out++ = '=';
            out = AppendDecimal(out, value);
        }
        *out = 0;
        if (out == mMemoryTimings + sizeof(prefix) - 1) mMemoryTimings[0] = 0;
    }
    boot->FreePool(data);
}

/* Reads, and optionally updates, one policy byte in the IntelSetup variable. */
static int SetupIntelSetupValue(EFI_BOOT_SERVICES *boot, EFI_RUNTIME_SERVICES *runtime,
    const HII_POLICY *policy, int write, uint8_t desired, uint8_t *current)
{
    size_t size = 0;
    uint32_t attributes = 0;
    if (runtime->GetVariable(mIntelSetupName, &policy->Guid, &attributes, &size, NULL) != EFI_BUFFER_TOO_SMALL ||
        size == 0 || policy->Offset + policy->Width > size) return 0;
    uint8_t *data = NULL;
    if (EFI_ERROR(boot->AllocatePool(4 /* EfiBootServicesData */, size, (void **)&data)) || data == NULL) return 0;
    int ok = 0;
    if (!EFI_ERROR(runtime->GetVariable(mIntelSetupName, &policy->Guid, &attributes, &size, data)) &&
        policy->Offset + policy->Width <= size) {
        *current = data[policy->Offset];
        ok = 1;
        if (write && *current != desired) {
            data[policy->Offset] = desired;
            ok = !EFI_ERROR(runtime->SetVariable(mIntelSetupName, &policy->Guid, attributes, size, data));
            if (ok) *current = desired;
        }
    }
    boot->FreePool(data);
    return ok;
}

/* Applies one policy and persists the effective choice into an unset field. */
static int SetupApplyPolicy(EFI_BOOT_SERVICES *boot, EFI_RUNTIME_SERVICES *runtime,
    const HII_POLICY *policy, uint8_t *field, uint8_t image, uint8_t fallback, size_t optionCount)
{
    uint8_t code = *field != 0 ? *field : image != 0 ? image : fallback;
    uint8_t desired = code <= optionCount ? policy->OptionValues[code - 1] : 0;
    uint8_t current = 0;
    if (!SetupIntelSetupValue(boot, runtime, policy, 1, desired, &current)) return 0;
    if (*field != 0) return 0;
    *field = code;
    return 1;
}

/* Applies the requested policy and mirrors concrete values into the settings.
 * Returns whether a previously unset field was filled from the platform. */
static int SetupPolicyFromHii(HII_DATABASE *hii, EFI_BOOT_SERVICES *boot, EFI_RUNTIME_SERVICES *runtime,
    SETUP_SETTINGS *settings)
{
    HII_POLICY_TARGET targets[5 + TimingCount];
    size_t targetCount = SetupPolicyTargets(targets);
    if (hii == NULL || boot == NULL || runtime == NULL ||
        hii->ListPackageLists == NULL || hii->ExportPackageLists == NULL) return 0;
    size_t count = 0;
    EFI_HANDLE *handles = NULL;
    if (EFI_ERROR(hii->ListPackageLists(hii, 0 /* all package lists */, NULL, &count, &handles)) || handles == NULL)
        return 0;
    int mirrored = 0;
    for (size_t i = 0; i < count && !mirrored; ++i) {
        size_t size = 0;
        EFI_STATUS status = hii->ExportPackageLists(hii, handles[i], &size, NULL);
        if (status != EFI_BUFFER_TOO_SMALL || size == 0) {
            // Some HII implementations reject the NULL-buffer size query.
            size = 0x1000;
        }
        void *buffer = NULL;
        if (EFI_ERROR(boot->AllocatePool(4, size, &buffer)) || buffer == NULL) break;
        status = hii->ExportPackageLists(hii, handles[i], &size, buffer);
        if (status == EFI_BUFFER_TOO_SMALL) {
            boot->FreePool(buffer);
            buffer = NULL;
            if (EFI_ERROR(boot->AllocatePool(4, size, &buffer)) || buffer == NULL) break;
            status = hii->ExportPackageLists(hii, handles[i], &size, buffer);
        }
        if (!EFI_ERROR(status)) {
            HII_POLICY policies[5 + TimingCount] = {0};
            if (HiiFindPolicy(buffer, size, targets, targetCount, policies)) {
                for (size_t p = 0; p < 3; ++p) {
                    if (!policies[p].Found) continue;
                    uint8_t *field = p == 0 ? &settings->TStates :
                        p == 1 ? &settings->PowerTechnology : &settings->PerfPLimit;
                    uint8_t image = p == 0 ? mTurboPolicy.TStates :
                        p == 1 ? mTurboPolicy.PowerTechnology : 0;
                    uint8_t fallback = p == 0 ? mSetupDefaults.TStates :
                        p == 1 ? mSetupDefaults.PowerTechnology : mSetupDefaults.PerfPLimit;
                    mirrored |= SetupApplyPolicy(boot, runtime, &policies[p], field, image, fallback,
                        targets[p].OptionCount);
                }
                // Only disable FIVR efficiency management while OVP/OCP is enabled.
                if (policies[3].Found && policies[4].Found) {
                    uint8_t faults = 0;
                    if (SetupIntelSetupValue(boot, runtime, &policies[4], 0, 0, &faults) &&
                        faults == policies[4].OptionValues[0])
                        mirrored |= SetupApplyPolicy(boot, runtime, &policies[3],
                            &settings->FivrEfficiency, 0, mSetupDefaults.FivrEfficiency,
                            targets[3].OptionCount);
                }
                SetupFormatMemoryTimings(boot, runtime, policies, 5, TimingCount);
            }
        }
        boot->FreePool(buffer);
    }
    boot->FreePool(handles);
    return mirrored;
}

static void SetupApplyIntelPolicies(EFI_SYSTEM_TABLE *system)
{
    if (mSetupBoot.Values.Enabled == 0 || mHiiDatabase == NULL ||
        system->BootServices == NULL || system->RuntimeServices == NULL) return;
    SETUP_SETTINGS updated = mSetupBoot;
    if (SetupPolicyFromHii(mHiiDatabase, system->BootServices, system->RuntimeServices, &updated)) {
        if (mSetupSource == SetupNvram &&
            !EFI_ERROR(system->RuntimeServices->SetVariable(mSetupName, &mSetupGuid, SETUP_ATTRIBUTES,
                sizeof(updated), &updated))) mSetupBoot = updated;
    }
    // Show the effective policy so the page reports what the driver actually uses.
    CHAR16 text[96];
    CHAR16 *out = Append(text, mSetupSource == SetupImage ? "BIOS image profile" :
        mSetupSource == SetupNvram ? "UEFI" : "Invalid profile - review and save");
    out = Append(out, " [T");
    out = AppendNumber(out, mSetupBoot.TStates);
    out = Append(out, " P");
    out = AppendNumber(out, mSetupBoot.PowerTechnology);
    out = Append(out, " F");
    out = AppendNumber(out, mSetupBoot.PerfPLimit);
    out = Append(out, " V");
    out = AppendNumber(out, mSetupBoot.FivrEfficiency);
    *Append(out, "]") = 0;
    SetupSetText(SetupSourceToken, text);
}

static void SetupBootStatus(const BOOT_RESULT *result)
{
    if (mSetupForm == NULL) return;
    CHAR16 text[160];
    const TOPOLOGY *topology = result->Topology;
    if (mSetupCount == 0) {
        *Append(text, result->Error != NULL ? result->Error : result->Applied ? "Applied" : "See full report") = 0;
        SetupSetText(mSetupCpuTokens[MAX_SOCKETS], text);
    }
    for (size_t i = 0; i < mSetupCount; ++i) {
        CHAR16 *out = text;
        if (result->Error != NULL) out = Append(out, result->Error);
        else if (topology == NULL || topology->Count != mSetupCount) out = Append(out, "Topology changed");
        else {
            const SOCKET *socket = &topology->Sockets[topology->Order[i]];
            if (socket->Stage == Applied) out = Append(out, "Applied  ");
            out = AppendActivation(out, socket, socket->Stage);
            if (socket->Stage == RestoreFailed && socket->Apply != NotRun)
                out = AppendActivation(Append(out, " after "), socket, socket->Apply);
        }
        *out = 0;
        SetupSetText(mSetupCpuTokens[i], text);
    }
    *Append(text, result->S3) = 0;
    SetupSetText(SetupS3Token, text);
}

#endif
