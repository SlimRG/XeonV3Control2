/*
 * XeonV3 NvUnlockDxe - resident configuration agent.
 *
 * Runs at ReadyToBoot, locates the FAT32 configuration partition pinned by
 * the Windows application through the Xv3CfgArm NVRAM variable, verifies the
 * exact config.bin digest and reports the configuration in a strict
 * fail-closed way. No code, scripts or assets are ever executed from the
 * volume; the loader only accepts a bounded binary record.
 */
#include "../TurboUnlockDxe/Uefi.h"

#define XV3_CFG_ATTRS (EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS | EFI_VARIABLE_RUNTIME_ACCESS)
#define XV3_ARM_SIZE 64u
#define XV3_STATUS_SIZE 48u
#define XV3_CFG_MAX 4096u
#define XV3_CFG_HEADER 32u
#define XV3_CFG_PAYLOAD 16u

/* Status codes shared with Core/ResidentConfigCodec.cs. */
enum {
    StatusApplied = 1,
    StatusBadArm = 3,
    StatusVolumeNotFound = 4,
    StatusFileMissing = 5,
    StatusDigestMismatch = 6,
    StatusInvalidConfig = 7,
    StatusBudgetExhausted = 8,
    StatusReadError = 9,
    StatusCounterInvalid = 10
};

typedef struct {
    uint8_t Type;
    uint8_t SubType;
    uint8_t Length[2];
} XV3_DEVICE_PATH;

struct XV3_FILE_PROTOCOL;
typedef struct XV3_FILE_PROTOCOL XV3_FILE_PROTOCOL;
struct XV3_FILE_PROTOCOL {
    uint64_t Revision;
    EFI_STATUS (EFIAPI *Open)(XV3_FILE_PROTOCOL *, XV3_FILE_PROTOCOL **, const CHAR16 *, uint64_t, uint64_t);
    EFI_STATUS (EFIAPI *Close)(XV3_FILE_PROTOCOL *);
    EFI_STATUS (EFIAPI *Delete)(XV3_FILE_PROTOCOL *);
    EFI_STATUS (EFIAPI *Read)(XV3_FILE_PROTOCOL *, size_t *, void *);
    void *Write;
    void *GetPosition;
    void *SetPosition;
    void *GetInfo;
    void *SetInfo;
    void *Flush;
};

typedef struct {
    uint64_t Revision;
    EFI_STATUS (EFIAPI *OpenVolume)(void *, XV3_FILE_PROTOCOL **);
} XV3_SIMPLE_FILE_SYSTEM;

static const EFI_GUID mGuid = {0x7e4c9b2a, 0x3f5d, 0x4c61,
    {0x9a, 0x8b, 0x1d, 0x2e, 0x3f, 0x40, 0x51, 0x62}};
static const EFI_GUID mReadyToBootGuid = {0x7ce88fb3, 0x4bd7, 0x4679,
    {0x87, 0xa8, 0xa8, 0xd8, 0xde, 0xe5, 0x0d, 0x2b}};
static const EFI_GUID mSimpleFsGuid = {0x964e5b22, 0x6459, 0x11d2,
    {0x8e, 0x39, 0x00, 0xa0, 0xc9, 0x69, 0x72, 0x3b}};
static const EFI_GUID mDevicePathGuid = {0x09576e91, 0x6d3f, 0x11d2,
    {0x8e, 0x39, 0x00, 0xa0, 0xc9, 0x69, 0x72, 0x3b}};

static const CHAR16 mArmName[] = {'X','v','3','C','f','g','A','r','m',0};
static const CHAR16 mFailName[] = {'X','v','3','C','f','g','F','a','i','l',0};
static const CHAR16 mStatusName[] = {'X','v','3','C','f','g','S','t','a','t','u','s',0};
static const CHAR16 mConfigFile[] = {'\\','X','e','o','n','V','3','\\','c','o','n','f','i','g','.','b','i','n',0};

static const void *volatile mRelocationAnchor = &mGuid;

static uint8_t mArm[XV3_ARM_SIZE];
static uint8_t mStatus[XV3_STATUS_SIZE];
static uint8_t mFile[XV3_CFG_MAX + 1u];
static uint8_t mCounter[24];
static uint8_t mVerify[24];

static uint32_t Le32(const uint8_t *p)
{
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static uint16_t Le16(const uint8_t *p)
{
    return (uint16_t)(p[0] | ((uint16_t)p[1] << 8));
}

static void PutLe32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8); p[2] = (uint8_t)(v >> 16); p[3] = (uint8_t)(v >> 24);
}

static void PutLe16(uint8_t *p, uint16_t v)
{
    p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8);
}

static uint32_t Crc32(const uint8_t *data, size_t size)
{
    uint32_t crc = 0xFFFFFFFFu;
    for (size_t i = 0; i < size; ++i) {
        crc ^= data[i];
        for (int bit = 0; bit < 8; ++bit)
            crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u)));
    }
    return ~crc;
}

static const uint32_t mShaK[64] = {
    0x428a2f98u,0x71374491u,0xb5c0fbcfu,0xe9b5dba5u,0x3956c25bu,0x59f111f1u,0x923f82a4u,0xab1c5ed5u,
    0xd807aa98u,0x12835b01u,0x243185beu,0x550c7dc3u,0x72be5d74u,0x80deb1feu,0x9bdc06a7u,0xc19bf174u,
    0xe49b69c1u,0xefbe4786u,0x0fc19dc6u,0x240ca1ccu,0x2de92c6fu,0x4a7484aau,0x5cb0a9dcu,0x76f988dau,
    0x983e5152u,0xa831c66du,0xb00327c8u,0xbf597fc7u,0xc6e00bf3u,0xd5a79147u,0x06ca6351u,0x14292967u,
    0x27b70a85u,0x2e1b2138u,0x4d2c6dfcu,0x53380d13u,0x650a7354u,0x766a0abbu,0x81c2c92eu,0x92722c85u,
    0xa2bfe8a1u,0xa81a664bu,0xc24b8b70u,0xc76c51a3u,0xd192e819u,0xd6990624u,0xf40e3585u,0x106aa070u,
    0x19a4c116u,0x1e376c08u,0x2748774cu,0x34b0bcb5u,0x391c0cb3u,0x4ed8aa4au,0x5b9cca4fu,0x682e6ff3u,
    0x748f82eeu,0x78a5636fu,0x84c87814u,0x8cc70208u,0x90befffau,0xa4506cebu,0xbef9a3f7u,0xc67178f2u
};

static uint32_t Rotr(uint32_t x, unsigned n) { return (x >> n) | (x << (32u - n)); }

static void Sha256Block(uint32_t h[8], const uint8_t block[64])
{
    uint32_t w[64];
    for (int i = 0; i < 16; ++i)
        w[i] = ((uint32_t)block[i * 4] << 24) | ((uint32_t)block[i * 4 + 1] << 16) |
               ((uint32_t)block[i * 4 + 2] << 8) | (uint32_t)block[i * 4 + 3];
    for (int i = 16; i < 64; ++i) {
        uint32_t s0 = Rotr(w[i - 15], 7) ^ Rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
        uint32_t s1 = Rotr(w[i - 2], 17) ^ Rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
        w[i] = w[i - 16] + s0 + w[i - 7] + s1;
    }
    uint32_t a=h[0],b=h[1],c=h[2],d=h[3],e=h[4],f=h[5],g=h[6],hh=h[7];
    for (int i = 0; i < 64; ++i) {
        uint32_t s1 = Rotr(e, 6) ^ Rotr(e, 11) ^ Rotr(e, 25);
        uint32_t ch = (e & f) ^ (~e & g);
        uint32_t t1 = hh + s1 + ch + mShaK[i] + w[i];
        uint32_t s0 = Rotr(a, 2) ^ Rotr(a, 13) ^ Rotr(a, 22);
        uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
        uint32_t t2 = s0 + maj;
        hh=g; g=f; f=e; e=d+t1; d=c; c=b; b=a; a=t1+t2;
    }
    h[0]+=a; h[1]+=b; h[2]+=c; h[3]+=d; h[4]+=e; h[5]+=f; h[6]+=g; h[7]+=hh;
}

static void Sha256(const uint8_t *data, size_t size, uint8_t out[32])
{
    uint32_t h[8] = {0x6a09e667u,0xbb67ae85u,0x3c6ef372u,0xa54ff53au,
                     0x510e527fu,0x9b05688cu,0x1f83d9abu,0x5be0cd19u};
    uint8_t block[64];
    size_t offset = 0;
    while (size - offset >= 64) {
        Sha256Block(h, data + offset);
        offset += 64;
    }
    size_t rem = size - offset;
    for (size_t i = 0; i < rem; ++i) block[i] = data[offset + i];
    for (size_t i = rem; i < 64; ++i) block[i] = 0;
    block[rem] = 0x80;
    if (rem >= 56) {
        Sha256Block(h, block);
        for (size_t i = 0; i < 64; ++i) block[i] = 0;
    }
    uint64_t bits = (uint64_t)size * 8u;
    for (int i = 0; i < 8; ++i) block[56 + i] = (uint8_t)(bits >> (56 - 8 * i));
    Sha256Block(h, block);
    for (int i = 0; i < 8; ++i) {
        out[i * 4] = (uint8_t)(h[i] >> 24);
        out[i * 4 + 1] = (uint8_t)(h[i] >> 16);
        out[i * 4 + 2] = (uint8_t)(h[i] >> 8);
        out[i * 4 + 3] = (uint8_t)h[i];
    }
}

static void WriteStatus(EFI_RUNTIME_SERVICES *rt, uint16_t code, const uint8_t *digest, uint32_t failCount)
{
    if (rt == NULL || rt->SetVariable == NULL) return;
    mStatus[0] = 'X'; mStatus[1] = 'V'; mStatus[2] = '3'; mStatus[3] = 'S';
    PutLe16(mStatus + 4, 1u);
    PutLe16(mStatus + 6, code);
    for (unsigned i = 0; i < 32; ++i) mStatus[8 + i] = digest ? digest[i] : 0;
    PutLe32(mStatus + 40, failCount);
    PutLe32(mStatus + 44, 0u);
    (void)rt->SetVariable(mStatusName, &mGuid, XV3_CFG_ATTRS, XV3_STATUS_SIZE, mStatus);
}

static int ParseCounter(const uint8_t *data, size_t size, uint32_t *value)
{
    if (size == 0 || size > 20) return 0;
    uint32_t n = 0;
    for (size_t i = 0; i < size; ++i) {
        if (data[i] < '0' || data[i] > '9') return 0;
        if (n > 100000000u) return 0;
        n = n * 10u + (uint32_t)(data[i] - '0');
    }
    *value = n;
    return 1;
}

static size_t FormatCounter(uint32_t value, uint8_t out[24])
{
    uint8_t tmp[12];
    size_t n = 0;
    do { tmp[n++] = (uint8_t)('0' + value % 10u); value /= 10u; } while (value != 0);
    for (size_t i = 0; i < n; ++i) out[i] = tmp[n - 1 - i];
    return n;
}

static EFI_STATUS ReadArm(EFI_RUNTIME_SERVICES *rt, uint8_t arm[XV3_ARM_SIZE])
{
    uint32_t attrs = 0;
    size_t size = XV3_ARM_SIZE;
    EFI_STATUS status = rt->GetVariable(mArmName, &mGuid, &attrs, &size, arm);
    if (EFI_ERROR(status) || size != XV3_ARM_SIZE) return EFI_NOT_FOUND;
    if (arm[0] != 'X' || arm[1] != 'V' || arm[2] != '3' || arm[3] != 'A' || Le16(arm + 4) != 1u)
        return EFI_INVALID_PARAMETER;
    return EFI_SUCCESS;
}

static int DevicePathMatches(const uint8_t *raw, const uint8_t *arm)
{
    size_t pos = 0;
    while (pos + 4 <= 4096) {
        if (raw[pos] == 0x7f && raw[pos + 1] == 0xff) return 0;
        size_t nodeLen = (size_t)raw[pos + 2] | ((size_t)raw[pos + 3] << 8);
        if (nodeLen < 4 || nodeLen > 512 || pos + nodeLen > 4096) return 0;
        if (raw[pos] == 0x04 && raw[pos + 1] == 0x01 && nodeLen >= 42) {
            uint8_t signatureType = raw[pos + 41];
            if (signatureType == 0x02) {
                /* GPT: the hard-drive node carries the raw 16-byte unique partition GUID. */
                int equal = 1;
                for (int i = 0; i < 16; ++i)
                    if (arm[8 + i] != raw[pos + 24 + i]) { equal = 0; break; }
                return equal;
            }
            if (signatureType == 0x01 && arm[8 + 12] == 0x01) {
                /* MBR: 4-byte disk signature + 64-bit starting LBA + type tag 0x01. */
                int equal = 1;
                for (int i = 0; i < 4; ++i)
                    if (arm[8 + i] != raw[pos + 24 + i]) { equal = 0; break; }
                for (int i = 0; i < 8; ++i)
                    if (arm[8 + 4 + i] != raw[pos + 8 + i]) { equal = 0; break; }
                return equal;
            }
            return 0;
        }
        pos += nodeLen;
    }
    return 0;
}

static uint16_t Run(EFI_BOOT_SERVICES *boot, EFI_RUNTIME_SERVICES *rt)
{
    if (rt == NULL || rt->GetVariable == NULL || rt->SetVariable == NULL) return 0;
    if (ReadArm(rt, mArm) != EFI_SUCCESS) return 0; /* inert without authorization */
    if (boot == NULL || boot->LocateHandleBuffer == NULL || boot->HandleProtocol == NULL ||
        boot->FreePool == NULL)
        return StatusVolumeNotFound;

    /* Strict attempt budget: increment before any disk I/O, fail closed. */
    uint32_t failCount = 0;
    uint32_t attrs = 0;
    size_t counterSize = sizeof(mCounter);
    EFI_STATUS status = rt->GetVariable(mFailName, &mGuid, &attrs, &counterSize, mCounter);
    if (status == EFI_SUCCESS) {
        if (!ParseCounter(mCounter, counterSize, &failCount)) {
            WriteStatus(rt, StatusCounterInvalid, NULL, 0);
            return StatusCounterInvalid;
        }
    } else if (status != EFI_NOT_FOUND) {
        WriteStatus(rt, StatusCounterInvalid, NULL, 0);
        return StatusCounterInvalid;
    }
    if (failCount >= 2u) {
        WriteStatus(rt, StatusBudgetExhausted, NULL, failCount);
        return StatusBudgetExhausted;
    }
    failCount++;
    uint8_t counter[24];
    size_t counterLen = FormatCounter(failCount, counter);
    if (EFI_ERROR(rt->SetVariable(mFailName, &mGuid, XV3_CFG_ATTRS, counterLen, counter))) {
        WriteStatus(rt, StatusCounterInvalid, NULL, failCount);
        return StatusCounterInvalid;
    }
    size_t verifySize = sizeof(mVerify);
    if (EFI_ERROR(rt->GetVariable(mFailName, &mGuid, &attrs, &verifySize, mVerify)) ||
        verifySize != counterLen) {
        return StatusCounterInvalid;
    }
    for (size_t i = 0; i < counterLen; ++i) {
        if (mVerify[i] != counter[i]) return StatusCounterInvalid;
    }

    size_t handleCount = 0;
    EFI_HANDLE *handles = NULL;
    status = boot->LocateHandleBuffer(2u, &mSimpleFsGuid, NULL, &handleCount, &handles);
    if (EFI_ERROR(status) || handles == NULL) return StatusVolumeNotFound;

    XV3_FILE_PROTOCOL *file = NULL;
    for (size_t h = 0; h < handleCount && file == NULL; ++h) {
        void *dpInterface = NULL;
        if (EFI_ERROR(boot->HandleProtocol(handles[h], &mDevicePathGuid, &dpInterface)) ||
            dpInterface == NULL || !DevicePathMatches((const uint8_t *)dpInterface, mArm))
            continue;
        void *fsInterface = NULL;
        if (EFI_ERROR(boot->HandleProtocol(handles[h], &mSimpleFsGuid, &fsInterface)) ||
            fsInterface == NULL)
            continue;
        XV3_SIMPLE_FILE_SYSTEM *fs = (XV3_SIMPLE_FILE_SYSTEM *)fsInterface;
        XV3_FILE_PROTOCOL *root = NULL;
        if (fs->OpenVolume == NULL || EFI_ERROR(fs->OpenVolume(fsInterface, &root)) || root == NULL)
            continue;
        XV3_FILE_PROTOCOL *opened = NULL;
        if (!EFI_ERROR(root->Open(root, &opened, mConfigFile, 1u, 0u)) && opened != NULL)
            file = opened;
        (void)root->Close(root);
    }
    boot->FreePool(handles);

    if (file == NULL) {
        WriteStatus(rt, StatusFileMissing, NULL, failCount);
        return StatusFileMissing;
    }

    size_t total = 0;
    int readError = 0;
    for (;;) {
        size_t want = 512u;
        if (total + want > sizeof(mFile)) want = sizeof(mFile) - total;
        if (want == 0) { readError = 1; break; }
        size_t got = want;
        status = file->Read(file, &got, mFile + total);
        if (EFI_ERROR(status)) { readError = 1; break; }
        total += got;
        if (got == 0) break;
        if (total > XV3_CFG_MAX) { readError = 1; break; }
    }
    (void)file->Close(file);
    if (readError) {
        WriteStatus(rt, StatusReadError, NULL, failCount);
        return StatusReadError;
    }
    if (total < XV3_CFG_HEADER + XV3_CFG_PAYLOAD || total > XV3_CFG_MAX ||
        mFile[0] != 'X' || mFile[1] != 'V' || mFile[2] != '3' || mFile[3] != 'C' ||
        Le16(mFile + 4) != 1u || Le16(mFile + 6) != XV3_CFG_HEADER ||
        Le32(mFile + 8) != (uint32_t)total || Le32(mFile + 12) != 0u) {
        WriteStatus(rt, StatusInvalidConfig, NULL, failCount);
        return StatusInvalidConfig;
    }
    uint32_t payloadSize = Le32(mFile + 20);
    if (payloadSize != XV3_CFG_PAYLOAD || total != XV3_CFG_HEADER + payloadSize ||
        Crc32(mFile + XV3_CFG_HEADER, payloadSize) != Le32(mFile + 16)) {
        WriteStatus(rt, StatusInvalidConfig, NULL, failCount);
        return StatusInvalidConfig;
    }

    uint8_t digest[32];
    Sha256(mFile, total, digest);
    for (int i = 0; i < 32; ++i) {
        if (digest[i] != mArm[24 + i]) {
            WriteStatus(rt, StatusDigestMismatch, digest, failCount);
            return StatusDigestMismatch;
        }
    }

    uint32_t featureMask = Le32(mFile + XV3_CFG_HEADER);
    uint32_t mode = Le32(mFile + XV3_CFG_HEADER + 4);
    uint32_t reserved0 = Le32(mFile + XV3_CFG_HEADER + 8);
    uint32_t reserved1 = Le32(mFile + XV3_CFG_HEADER + 12);
    if ((featureMask & ~1u) != 0u || mode > 1u || reserved0 != 0u || reserved1 != 0u) {
        WriteStatus(rt, StatusInvalidConfig, digest, failCount);
        return StatusInvalidConfig;
    }

    WriteStatus(rt, StatusApplied, digest, failCount);
    return StatusApplied;
}

static void EFIAPI ReadyToBoot(EFI_EVENT event, void *context)
{
    EFI_SYSTEM_TABLE *system = context;
    if (system == NULL || system->BootServices == NULL) return;
    if (EFI_ERROR(system->BootServices->CloseEvent(event))) return;
    (void)Run(system->BootServices, system->RuntimeServices);
}

EFI_STATUS EFIAPI NvUnlockEntry(EFI_HANDLE image, EFI_SYSTEM_TABLE *system)
{
    (void)image;
    (void)mRelocationAnchor;
    if (system == NULL || system->BootServices == NULL) return EFI_INVALID_PARAMETER;
    EFI_BOOT_SERVICES *boot = system->BootServices;
    if (boot->CreateEventEx == NULL || boot->CloseEvent == NULL) return EFI_UNSUPPORTED;
    EFI_EVENT event = NULL;
    return boot->CreateEventEx(EVT_NOTIFY_SIGNAL, TPL_CALLBACK, ReadyToBoot, system,
        &mReadyToBootGuid, &event);
}
