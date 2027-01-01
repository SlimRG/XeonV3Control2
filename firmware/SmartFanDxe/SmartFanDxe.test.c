// Host test for the NCT5532D S3 restore script. Models the Super I/O register
// file and records the pairs appended to the boot script.
#include <assert.h>
#include <stdarg.h>
#include <stdint.h>
#include <string.h>

static uint8_t mSioIndex, mSio[256];
static int mSioConfig, mMonitorAccess, mSensorReads;
static uint8_t mIndex, mBank, mHbacs;
static uint8_t mRegisters[2][8][256];

static uint8_t ReadPort(uint16_t port)
{
    if (port == 0x2f) { assert(mSioConfig == 2); return mSio[mSioIndex]; }
    assert(port == 0xa25 || port == 0xa26);
    ++mMonitorAccess;
    if (port == 0xa26 && mIndex == 0x4e) return mBank | (mHbacs << 7);
    if (port == 0xa26 && mBank != 0) ++mSensorReads;
    return port == 0xa25 ? mIndex : mRegisters[mHbacs][mBank][mIndex];
}

static void WritePort(uint16_t port, uint8_t value)
{
    if (port == 0x2e) {
        if (value == 0x87) { ++mSioConfig; return; }
        assert(mSioConfig == 2);
        if (value == 0xaa) { mSioConfig = 0; return; }
        mSioIndex = value;
        return;
    }
    if (port == 0x2f) {
        assert(mSioConfig == 2 && mSioIndex == 7);
        mSio[mSioIndex] = value;
        return;
    }
    assert(port == 0xa25 || port == 0xa26);
    ++mMonitorAccess;
    if (port == 0xa25) { mIndex = value; return; }
    // The live monitor is read-only except for selecting a register bank.
    assert(mIndex == 0x4e);
    mBank = value & 7;
    mHbacs = value >> 7;
}

#define SMART_FAN_TEST
#include "SmartFanDxe.c"

typedef struct {
    uint8_t Records[64][2];
    size_t Attempts, Count, Fail;
    int TplRaised, TplRestored, RestoredBeforeWrite;
} SCRIPT;

static SCRIPT mScript;
static int mTplHigh;
static int mSensorWrites, mSensorWritesWhileHigh;
static FAN_SENSORS mPublishedSensors;

static EFI_STATUS EFIAPI SetSensorVariable(const CHAR16 *name, const EFI_GUID *guid, uint32_t attributes,
    size_t size, const void *data)
{
    assert(name == mSensorsName && guid == &mSensorsGuid && size == sizeof(FAN_SENSORS));
    assert(attributes == (EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS |
        EFI_VARIABLE_RUNTIME_ACCESS));
    if (mTplHigh) ++mSensorWritesWhileHigh;
    ++mSensorWrites;
    assert(data != NULL);
    memcpy(&mPublishedSensors, data, sizeof(mPublishedSensors));
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SaveWrite(const S3_SAVE_STATE *self, size_t opcode, ...)
{
    (void)self;
    va_list args;
    va_start(args, opcode);
    int width = va_arg(args, int);
    uint64_t address = va_arg(args, uint64_t);
    size_t length = va_arg(args, size_t);
    const uint8_t *pair = va_arg(args, uint8_t *);
    va_end(args);
    assert(opcode == 0 && width == 0 && address == 0xa25 && length == 2);
    if (mScript.Attempts++ == mScript.Fail) return EFI_DEVICE_ERROR;
    assert(mScript.Count < sizeof(mScript.Records) / sizeof(mScript.Records[0]));
    mScript.Records[mScript.Count][0] = pair[0];
    mScript.Records[mScript.Count][1] = pair[1];
    ++mScript.Count;
    return EFI_SUCCESS;
}

static EFI_TPL EFIAPI Raise(EFI_TPL tpl)
{
    assert(tpl == TPL_HIGH_LEVEL);
    ++mScript.TplRaised;
    mTplHigh = 1;
    return 8; // TPL_CALLBACK
}

static void EFIAPI Restore(EFI_TPL tpl)
{
    assert(tpl == 8);
    ++mScript.TplRestored;
    mScript.RestoredBeforeWrite = mScript.Count == 0;
    mTplHigh = 0;
}

static void Init(void)
{
    memset(mSio, 0, sizeof(mSio));
    memset(mRegisters, 0, sizeof(mRegisters));
    memset(&mScript, 0, sizeof(mScript));
    memset(&mPublishedSensors, 0, sizeof(mPublishedSensors));
    mSioConfig = mMonitorAccess = mSensorReads = 0;
    mIndex = 0x14;
    mBank = 3;
    mHbacs = 1;
    mScript.Fail = SIZE_MAX;
    mTplHigh = 0;
    mSensorWrites = mSensorWritesWhileHigh = 0;
    // Logical device B at 0xA20 with the monitor enabled.
    mSio[0x20] = 0xc5; mSio[0x21] = 0x62; mSio[0x07] = 0x04;
    mSio[0x30] = 1; mSio[0x60] = 0x0a; mSio[0x61] = 0x20;
    mRegisters[0][0][0x4f] = 0xa3;
    mRegisters[0][0][0x58] = 0xc1;
    mRegisters[0][0][0xae] = 3;
    mRegisters[0][0][0x40] = 0x01;
    mRegisters[1][0][0x4f] = 0x5c; // bank select 0x80
    mRegisters[0][6][0x00] = 0;    // RPM close loop disabled
    mRegisters[0][7][0x1f] = 0x03;
    mRegisters[0][7][0x01] = 0x81;
    mRegisters[0][7][0x03] = 0x30;
    mRegisters[0][7][0x09] = 90;
    mRegisters[0][7][0x0a] = 95;
    for (int bank = 1; bank <= 2; ++bank) {
        uint8_t *r = mRegisters[0][bank];
        r[0x00] = bank == 1 ? 0x11 : 0x10;
        r[0x02] = 0x40; // SMART FAN IV mode bits
        r[0x20] = 1; r[0x21] = 20; r[0x22] = 30; r[0x23] = 40; r[0x24] = 50;
        r[0x27] = 100; r[0x28] = 140; r[0x29] = 180; r[0x2a] = 220;
        r[0x35] = 60;
    }
}

static void Prepare(void)
{
    EFI_BOOT_SERVICES boot = {.RaiseTPL = Raise, .RestoreTPL = Restore};
    S3_SAVE_STATE script = {.Write = SaveWrite};
    PrepareResume(&boot, &script);
    assert(!mSioConfig && mSio[7] == 4);
    assert(mIndex == 0x14 && mBank == 3 && mHbacs == 1);
    assert(mScript.TplRaised == 1 && mScript.TplRestored == 1 && mScript.RestoredBeforeWrite);
}

static size_t Find(uint8_t index, uint8_t value)
{
    for (size_t i = 0; i < mScript.Count; ++i)
        if (mScript.Records[i][0] == index && mScript.Records[i][1] == value) return i;
    return SIZE_MAX;
}

static void CheckResumeEnableOrder(void)
{
    uint8_t bank = 0;
    uint64_t restored[3] = {0};
    uint64_t required = 0;
    for (size_t i = 0; i < sizeof(FanRegisters); ++i)
        if (FanRegisters[i] != 0x02) required |= UINT64_C(1) << FanRegisters[i];

    int peciPolling = 0, peciReading = 0;
    for (size_t i = 0; i < mScript.Count; ++i) {
        uint8_t index = mScript.Records[i][0], value = mScript.Records[i][1];
        if (index == BankSelect) {
            bank = value;
        } else if (bank == Peci && index == 0x01) {
            peciPolling = 1;
        } else if (bank == 0 && index == PeciReading) {
            assert(peciPolling);
            peciReading = 1;
        } else if (bank == SysFan || bank == CpuFan) {
            assert(index < 64);
            if (index == 0x02)
                assert(peciReading && (restored[bank] & required) == required);
            restored[bank] |= UINT64_C(1) << index;
        } else if (bank == 0 && index == 0x04) {
            assert((restored[SysFan] & (UINT64_C(1) << 0x02)) != 0);
        }
    }
}

static void TestBothFans(void)
{
    Init();
    Prepare();
    // PECI config and reading enable, CPU and SYS curves, then SYS output type.
    assert(mScript.Count == 44);
    assert(mScript.Records[0][0] == 0x4e && mScript.Records[0][1] == 7);
    size_t cpu = Find(0x4e, 2);
    assert(cpu == 9 && Find(0xae, 3) == cpu - 1);
    assert(mScript.Records[cpu + 15][0] == 0x02);
    size_t sys = Find(0x4e, 1);
    assert(sys == cpu + 16 && mScript.Records[sys + 15][0] == 0x02);
    assert(mScript.Records[sys + 17][0] == 0x04);

    uint8_t bank = 0;
    for (size_t i = 0; i < mScript.Count; ++i) {
        uint8_t index = mScript.Records[i][0], value = mScript.Records[i][1];
        if (index == BankSelect) {
            assert(value == 0 || value == 1 || value == 2 || value == 7);
            bank = value;
        } else {
            // No synthetic thresholds, forced duty, manual speed or critical-duty overrides.
            assert(value == mRegisters[0][bank][index]);
            if (bank == 0) assert(index == 0xae || index == 4);
            if (bank == 1 || bank == 2) assert(index != 0x36 && index != 0x37 && index != 0x09);
        }
    }
    assert(bank == 0);
    CheckResumeEnableOrder();

    // A failed write at any position must terminate the script.
    size_t total = mScript.Count;
    for (size_t failed = 0; failed < total; ++failed) {
        Init();
        mScript.Fail = failed;
        Prepare();
        assert(mScript.Count == failed && mScript.Attempts == failed + 1);
        CheckResumeEnableOrder();
    }
}

static void TestRejectedHardware(void)
{
    const uint8_t sio[][2] = {{0x20, 0}, {0x21, 0x6f}, {0x30, 0}, {0x60, 0}, {0x61, 0x30}};
    for (size_t i = 0; i < sizeof(sio) / sizeof(sio[0]); ++i) {
        Init();
        mSio[sio[i][0]] = sio[i][1];
        Prepare();
        assert(!mMonitorAccess && !mScript.Attempts);
    }
    const uint8_t monitor[][2] = {{0, 0x4f}, {1, 0x4f}, {0, 0x58}, {0, 0x40}, {0, 0xae}};
    for (size_t i = 0; i < sizeof(monitor) / sizeof(monitor[0]); ++i) {
        Init();
        mRegisters[monitor[i][0]][0][monitor[i][1]] = 0;
        Prepare();
        assert(!mSensorReads && !mScript.Attempts);
    }
}

static void TestRejectedChannels(void)
{
    const uint8_t invalid[][3] = {
        {7, 1, 0x83}, {7, 3, 0x20}, {7, 4, 0x80}, {7, 0x1f, 0}, {6, 0, 3}
    };
    for (size_t i = 0; i < sizeof(invalid) / sizeof(invalid[0]); ++i) {
        Init();
        mRegisters[0][invalid[i][0]][invalid[i][1]] = invalid[i][2];
        Prepare();
        assert(!mScript.Attempts);
    }
    // Reject only the affected channel, keeping the other curve intact.
    const uint8_t cpu[][3] = {
        {2, 2, 0}, {2, 0, 1}, {2, 0x36, 1}, {2, 0x39, 0x80}, {2, 0x35, 45},
        {2, 0x22, 20}, {2, 0x29, 110}, {7, 9, 0}, {6, 0, 2}
    };
    for (size_t i = 0; i < sizeof(cpu) / sizeof(cpu[0]); ++i) {
        Init();
        mRegisters[0][cpu[i][0]][cpu[i][1]] = cpu[i][2];
        Prepare();
        assert(Find(BankSelect, CpuFan) == SIZE_MAX && Find(BankSelect, SysFan) != SIZE_MAX);
    }
    Init();
    mRegisters[0][0][0xae] = 1;
    mRegisters[0][7][0x03] = 0x10;
    Prepare();
    assert(Find(BankSelect, SysFan) == SIZE_MAX && Find(BankSelect, CpuFan) != SIZE_MAX);
    assert(Find(0xae, 1) < Find(BankSelect, CpuFan));
}

static void TestSensorsPublishedOutsideTplHigh(void)
{
    Init();
    EFI_RUNTIME_SERVICES runtime = {.SetVariable = SetSensorVariable};
    mRuntime = &runtime;
    Prepare();
    assert(mSensorWrites == 1 && mSensorWritesWhileHigh == 0 && mTplHigh == 0);
    assert(mPublishedSensors.Magic == FAN_SENSORS_MAGIC && mPublishedSensors.Version == FanSensorsVersion);
    assert(mPublishedSensors.Valid == 1);
    mRuntime = NULL;
}

int main(void)
{
    TestBothFans();
    TestRejectedHardware();
    TestRejectedChannels();
    TestSensorsPublishedOutsideTplHigh();
    return 0;
}
