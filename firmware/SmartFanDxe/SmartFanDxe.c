/*
 * Restore the firmware's own NCT5532D Smart Fan IV settings after ACPI S3.
 * References: Nuvoton NCT5532D rev. 0.7 sections 9 and 19.10, PI spec V.8.
 * AMI GenericSio already saves logical device B and its I/O decode. We only
 * append the missing banked monitor settings, without interpreting Setup.
 */
#include "../TurboUnlockDxe/Uefi.h"

enum {
    Sio = 0x2e, MonitorBase = 0xa20, Monitor = MonitorBase + 5,
    BankSelect = 0x4e, PeciReading = 0xae, SysFan = 1, CpuFan = 2, Peci = 7,
    IoWriteOpcode = 0, WidthUint8 = 0
};

typedef struct S3_SAVE_STATE S3_SAVE_STATE;
struct S3_SAVE_STATE {
    EFI_STATUS (EFIAPI *Write)(const S3_SAVE_STATE *, size_t, ...);
};

static const EFI_GUID SaveStateGuid =
    {0xe857caf6, 0xc046, 0x45dc, {0xbe, 0x3f, 0xee, 0x07, 0x65, 0xfb, 0xa8, 0x87}};
static const EFI_GUID ReadyToBootGuid =
    {0x7ce88fb3, 0x4bd7, 0x4679, {0x87, 0xa8, 0xa8, 0xd8, 0xde, 0xe5, 0x0d, 0x2b}};

#ifndef SMART_FAN_TEST
static uint8_t ReadPort(uint16_t port)
{
    uint8_t value;
    __asm__ volatile("inb %w1, %0" : "=a"(value) : "Nd"(port));
    return value;
}

static void WritePort(uint16_t port, uint8_t value)
{
    __asm__ volatile("outb %0, %w1" : : "a"(value), "Nd"(port));
}
#endif

static uint8_t ReadRegister(uint16_t port, uint8_t index)
{
    WritePort(port, index);
    return ReadPort(port + 1);
}

static void SelectBank(uint8_t bank)
{
    WritePort(Monitor, BankSelect);
    WritePort(Monitor + 1, bank);
}

static int HasActiveMonitor(void)
{
    WritePort(Sio, 0x87);
    WritePort(Sio, 0x87);
    int valid = 0;
    uint8_t revision = ReadRegister(Sio, 0x20) == 0xc5 ? ReadRegister(Sio, 0x21) : 0;
    if (revision >= 0x61 && revision <= 0x63) {
        uint8_t previous = ReadRegister(Sio, 0x07);
        WritePort(Sio + 1, 0x0b);
        valid = (ReadRegister(Sio, 0x30) & 1) &&
            ReadRegister(Sio, 0x60) == (MonitorBase >> 8) &&
            ReadRegister(Sio, 0x61) == (MonitorBase & 0xff);
        WritePort(Sio, 0x07);
        WritePort(Sio + 1, previous);
    }
    WritePort(Sio, 0xaa);
    return valid;
}

static int SelectMonitor(void)
{
    SelectBank(0);
    if (ReadRegister(Monitor, 0x4f) != 0xa3) return 0;
    SelectBank(0x80);
    if (ReadRegister(Monitor, 0x4f) != 0x5c) return 0;
    SelectBank(0);
    return ReadRegister(Monitor, 0x58) == 0xc1 && (ReadRegister(Monitor, 0x40) & 0x89) == 1;
}

/* Keep sensor enable and each fan mode last. A short script must never
 * enable automatic fan control with a partially restored curve. */
// Curve configured by the application. Flags 0 means "keep the live values";
// the block layout matches FanProfileCodec in XeonV3Control.Core.
enum { FanProfileConfigured = 1 };
typedef struct {
    char Magic[16];
    uint8_t Temperatures[4], Duties[4], Critical, Flags;
} FAN_PROFILE;
static const volatile FAN_PROFILE mFanProfile = {.Magic = "SLIMRG_FAN_CFG1"};

// Boot-time monitor snapshot published for the Windows app (no port I/O
// there). Bank/register map: NCT5532D rev 0.7; values are raw readings.
typedef struct {
    uint32_t Magic, Version;
    int8_t Cpu, System, Peci;
    uint8_t Valid;
    uint16_t CpuRpm, SysRpm;
    uint16_t CpuTach, SysTach;
} FAN_SENSORS;
enum { FanSensorsVersion = 2 };
#define FAN_SENSORS_MAGIC UINT32_C(0x53335856) /* "XV3S" little endian */
static const EFI_GUID mSensorsGuid =
    {0x2F6A1D83, 0x4C57, 0x4E8B, {0xA9, 0x14, 0x7E, 0x62, 0x35, 0xD8, 0xB1, 0x90}};
static const CHAR16 mSensorsName[] = {'X','V','3','F','a','n','S','e','n','s','o','r','s',0};
static EFI_RUNTIME_SERVICES *mRuntime;

static const uint8_t PeciRegisters[] = {0x02, 0x09, 0x0a, 0x04, 0x03, 0x01};static const uint8_t FanRegisters[] = {
    0x00, 0x03, 0x20, 0x21, 0x22, 0x23, 0x24,
    0x27, 0x28, 0x29, 0x2a, 0x35, 0x38, 0x04, 0x02
};

typedef struct { uint8_t Value[0x40]; } BANK;

static void Snapshot(BANK *bank, uint8_t number, const uint8_t *indices, size_t count)
{
    SelectBank(number);
    for (size_t i = 0; i < count; ++i)
        bank->Value[indices[i]] = ReadRegister(Monitor, indices[i]);
}

static uint8_t ReadAgents(BANK *peci, uint8_t reading)
{
    // Section 9.52 gates PECI inputs to Smart Fan independently of polling.
    if (!reading || reading > 3) return 0;
    Snapshot(peci, Peci, PeciRegisters, sizeof(PeciRegisters));
    const uint8_t *v = peci->Value;
    // Routine polling, a valid agent selection (01b or 11b), no virtual temperatures.
    if ((v[1] & 0x83) != 0x81 || (v[3] & 0xdc) != 0x10 || (v[4] & 0xe8)) return 0;
    uint8_t agents = ReadRegister(Monitor, 0x1f) & (v[3] >> 4) & reading;
    for (int i = 0; i < 2; ++i)
        if (v[9 + i] == 0 || v[9 + i] > 0x7f) agents &= ~(1u << i);
    return agents;
}

static int ReadFan(BANK *bank, uint8_t number, uint8_t agents)
{
    Snapshot(bank, number, FanRegisters, sizeof(FanRegisters));
    const uint8_t *v = bank->Value;
    uint8_t source = v[0] & 0x1f;
    if ((v[2] >> 4) != 4 || (source != 0x10 && source != 0x11) ||
        !(agents & (1u << (source - 0x10))) ||
        (ReadRegister(Monitor, 0x36) & 1) || (ReadRegister(Monitor, 0x39) & 0x80)) return 0;

    // Reject non-monotonic curves and custom overrides of full duty at critical temperature.
    for (int i = 1; i < 4; ++i)
        if (v[0x21 + i] <= v[0x20 + i] || v[0x27 + i] < v[0x26 + i]) return 0;
    return v[0x35] >= v[0x24] && v[0x35] < 0x80 && v[0x2a] != 0;
}

static int SaveRegister(const S3_SAVE_STATE *script, uint8_t index, uint8_t value)
{
    // Two adjacent 8-bit writes in one script record keep index and data together.
    uint8_t pair[] = {index, value};
    return !EFI_ERROR(script->Write(script, IoWriteOpcode, WidthUint8,
                                   (uint64_t)Monitor, (size_t)2, pair));
}

static int SaveBank(const S3_SAVE_STATE *script, uint8_t number, const BANK *bank,
                    const uint8_t *indices, size_t count)
{
    if (!SaveRegister(script, BankSelect, number)) return 0;
    for (size_t i = 0; i < count; ++i)
        if (!SaveRegister(script, indices[i], bank->Value[indices[i]])) return 0;
    return 1;
}

static FAN_SENSORS ReadSensors(void)
{
    FAN_SENSORS sensors = {.Magic = FAN_SENSORS_MAGIC, .Version = FanSensorsVersion};
    SelectBank(0);
    sensors.System = (int8_t)ReadRegister(Monitor, 0x27);
    SelectBank(1);
    sensors.Cpu = (int8_t)ReadRegister(Monitor, 0x50);
    SelectBank(7);
    sensors.Peci = (int8_t)ReadRegister(Monitor, 0x20);
    SelectBank(4);
    uint8_t sysHigh = ReadRegister(Monitor, 0xC0), sysLow = ReadRegister(Monitor, 0xC1);
    uint8_t cpuHigh = ReadRegister(Monitor, 0xC2), cpuLow = ReadRegister(Monitor, 0xC3);
    sensors.SysRpm = (uint16_t)(sysHigh << 8 | sysLow);
    sensors.CpuRpm = (uint16_t)(cpuHigh << 8 | cpuLow);
    // 13-bit tach counters: high byte then the low 5 bits.
    uint8_t sysTachHigh = ReadRegister(Monitor, 0xB0), sysTachLow = ReadRegister(Monitor, 0xB1);
    uint8_t cpuTachHigh = ReadRegister(Monitor, 0xB2), cpuTachLow = ReadRegister(Monitor, 0xB3);
    sensors.SysTach = (uint16_t)(sysTachHigh << 5 | (sysTachLow & 0x1F));
    sensors.CpuTach = (uint16_t)(cpuTachHigh << 5 | (cpuTachLow & 0x1F));
    sensors.Valid = 1;
    return sensors;
}

static void PublishSensors(const FAN_SENSORS *sensors)
{
    if (mRuntime == NULL || mRuntime->SetVariable == NULL || sensors == NULL) return;
    mRuntime->SetVariable(mSensorsName, &mSensorsGuid,
        EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS | EFI_VARIABLE_RUNTIME_ACCESS,
        sizeof(*sensors), sensors);
}

static void PrepareResume(EFI_BOOT_SERVICES *boot, const S3_SAVE_STATE *script)
{
    // Index and data are separate port accesses, so serialize the whole read
    // phase. Platform SMIs can still interleave; the TPL only stops boot events.
    EFI_TPL tpl = boot->RaiseTPL(TPL_HIGH_LEVEL);
    int cpuActive = 0, sysActive = 0, haveSensors = 0;
    int wantSensors = mRuntime != NULL && mRuntime->SetVariable != NULL;
    uint8_t sysMode = 0, reading = 0;
    FAN_SENSORS sensors;
    BANK peci, cpu, sys;
    if (HasActiveMonitor()) {
        uint8_t index = ReadPort(Monitor);
        uint8_t bank = ReadRegister(Monitor, BankSelect);
        if (SelectMonitor()) {
            sysMode = ReadRegister(Monitor, 0x04);
            reading = ReadRegister(Monitor, PeciReading);
            uint8_t agents = ReadAgents(&peci, reading);
            if (agents) {
                SelectBank(6);
                uint8_t rpm = ReadRegister(Monitor, 0);
                cpuActive = !(rpm & 2) && ReadFan(&cpu, CpuFan, agents);
                sysActive = !(rpm & 1) && sysMode <= 1 && ReadFan(&sys, SysFan, agents);
            }
            if (wantSensors) {
                sensors = ReadSensors();
                haveSensors = 1;
            }
        }
        // Restore the live bank/index selection; this is unrelated to the script below.
        SelectBank(bank);
        WritePort(Monitor, index);
    }
    boot->RestoreTPL(tpl);
    // Runtime variable services must not be called at TPL_HIGH_LEVEL.
    if (haveSensors) PublishSensors(&sensors);
    if (!cpuActive && !sysActive) return;

    // A configured curve replaces the recorded bank values for the S3 restore.
    if ((mFanProfile.Flags & FanProfileConfigured) != 0) {
        for (int i = 0; i < 4; ++i) {
            if (cpuActive) { cpu.Value[0x21 + i] = mFanProfile.Temperatures[i]; cpu.Value[0x27 + i] = mFanProfile.Duties[i]; }
            if (sysActive) { sys.Value[0x21 + i] = mFanProfile.Temperatures[i]; sys.Value[0x27 + i] = mFanProfile.Duties[i]; }
        }
        if (cpuActive) cpu.Value[0x35] = mFanProfile.Critical;
        if (sysActive) sys.Value[0x35] = mFanProfile.Critical;
    }

    // Stop appending as soon as one record fails: a partial bank is useless.
    int saved = SaveBank(script, Peci, &peci, PeciRegisters, sizeof(PeciRegisters))
        && SaveRegister(script, BankSelect, 0) && SaveRegister(script, PeciReading, reading);
    if (saved && cpuActive)
        saved = SaveBank(script, CpuFan, &cpu, FanRegisters, sizeof(FanRegisters));
    if (saved && sysActive)
        saved = SaveBank(script, SysFan, &sys, FanRegisters, sizeof(FanRegisters));
    // Bank 0 index 04h selects the SYS fan output type (PWM/DC).
    if (saved && sysActive)
        saved = SaveRegister(script, BankSelect, 0) && SaveRegister(script, 0x04, sysMode);
    if (saved) SaveRegister(script, BankSelect, 0);
}

static void EFIAPI OnReadyToBoot(EFI_EVENT event, void *context)
{
    EFI_BOOT_SERVICES *boot = context;
    S3_SAVE_STATE *script = NULL;
    if (EFI_ERROR(boot->CloseEvent(event))) return;
    if (!EFI_ERROR(boot->LocateProtocol(&SaveStateGuid, NULL, (void **)&script)) && script && script->Write)
        PrepareResume(boot, script);
}

static EFI_EVENT_NOTIFY volatile ResumeCallback = OnReadyToBoot;

EFI_STATUS EFIAPI SmartFanEntry(EFI_HANDLE image, EFI_SYSTEM_TABLE *system)
{
    (void)image;
    if (!system || !system->BootServices) return EFI_INVALID_PARAMETER;
    EFI_BOOT_SERVICES *boot = system->BootServices;
    if (!boot->CreateEventEx || !boot->CloseEvent || !boot->LocateProtocol ||
        !boot->RaiseTPL || !boot->RestoreTPL) return EFI_UNSUPPORTED;
    mRuntime = system->RuntimeServices;
    EFI_EVENT event;
    return boot->CreateEventEx(EVT_NOTIFY_SIGNAL, TPL_CALLBACK, ResumeCallback, boot, &ReadyToBootGuid, &event);
}
