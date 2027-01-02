/*
 * Host test harness for Raid0Dxe.c. Simulates UEFI Boot Services, BlockIo
 * member disks, the NVRAM variable store and S3 power cycles. No hardware or
 * firmware is touched. Compile with:
 *   clang -std=c11 -Wall -Wextra -Werror Raid0Dxe.test.c -o raid0-test.exe
 */
#include <assert.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "Raid0Dxe.c"

#define SIM_MAX_HANDLES 32
#define SIM_MAX_MEMBERS 10
#define SIM_MAX_LOG 4096
#define SIM_VAR_CAPACITY 4096
#define SIM_MAX_ALLOCS 32

enum { LOG_READ = 1, LOG_WRITE = 2, LOG_FLUSH = 3, LOG_RESET = 4 };

typedef struct {
    uint8_t Kind;
    uint8_t Member;
    uint16_t Reserved;
    uint64_t Lba;
    uint32_t Blocks;
} SIM_LOG_ENTRY;

typedef struct SIM_MEMBER SIM_MEMBER;
struct SIM_MEMBER {
    EFI_BLOCK_IO_PROTOCOL BlockIo;
    EFI_BLOCK_IO_MEDIA Media;
    uint8_t *Data;
    size_t DataSize;
    uint8_t DevicePath[RAID0_MAX_MEMBER_PATH];
    size_t DevicePathSize;
    uint8_t PathTag;
    EFI_HANDLE Handle;
    int LogMember;
    uint32_t ReadCalls, WriteCalls, FlushCalls, ResetCalls;
    uint32_t OutOfBoundsCalls, MisalignedCalls;
    uint32_t FailReadAt, FailWriteAt, FailFlushAt, FailResetAt;
    EFI_STATUS FailStatus;
    EFI_BLOCK_IO_PROTOCOL *ReenterTarget;
    uint32_t ReenterKind;
    uint32_t ReenterAt;
};

typedef struct {
    int Used;
    void *BlockIo;
    void *DevicePath;
} SIM_HANDLE;

typedef struct {
    int Present;
    uint32_t Attributes;
    size_t Size;
    uint8_t Data[SIM_VAR_CAPACITY];
} SIM_VARIABLE;

typedef struct {
    int AllocCalls, FreeCalls, OutstandingAllocs, FailAllocAtCall;
    int InstallCalls, UninstallCalls, FailInstall;
    int CreateEventCalls, CloseEventCalls, FailCreateEvent, FailCloseEvent;
    int LocateHandleCalls, HandleProtocolCalls;
    int GetVarSizeProbes, GetVarReads, SetVarCalls, FailDataGet;
    int ReadyEventActive, RuntimeFailGet;
    EFI_EVENT_NOTIFY ReadyCallback;
    void *ReadyContext;
    EFI_EVENT EventToken;
    EFI_HANDLE InstalledHandle;
    void *InstalledBlockIo;
    void *InstalledDevicePath;
    EFI_STATUS ReenterStatus;
    int LogCount;
    SIM_LOG_ENTRY Log[SIM_MAX_LOG];
} SIM_STATE;

static SIM_STATE gSim;
static SIM_HANDLE gHandles[SIM_MAX_HANDLES];
static SIM_MEMBER *gMembers[SIM_MAX_MEMBERS];
static int gMemberCount;
static SIM_VARIABLE gConfigVar;
static SIM_VARIABLE gStatusVar;
static void *gAllocations[SIM_MAX_ALLOCS];
static EFI_BOOT_SERVICES gBoot;
static EFI_RUNTIME_SERVICES gRuntime;
static EFI_SYSTEM_TABLE gSystem;
static uint8_t gCfgScratch[RAID0_MAX_CONFIG_SIZE];

static uint32_t TestCrc32(const uint8_t *data, size_t size)
{
    uint32_t crc = 0xFFFFFFFFU;
    for (size_t i = 0; i < size; ++i) {
        crc ^= data[i];
        for (uint32_t bit = 0; bit < 8U; ++bit) {
            uint32_t mask = (uint32_t)(-(int32_t)(crc & 1U));
            crc = (crc >> 1) ^ (0xEDB88320U & mask);
        }
    }
    return ~crc;
}

static void Put16(uint8_t *p, uint16_t value)
{
    p[0] = (uint8_t)value;
    p[1] = (uint8_t)(value >> 8);
}

static void Put32(uint8_t *p, uint32_t value)
{
    p[0] = (uint8_t)value;
    p[1] = (uint8_t)(value >> 8);
    p[2] = (uint8_t)(value >> 16);
    p[3] = (uint8_t)(value >> 24);
}

static size_t MakePath(uint8_t *out, uint8_t tag)
{
    /* Hardware vendor-defined node (type 1, subtype 4, length 20) + End. */
    out[0] = 0x01;
    out[1] = 0x04;
    Put16(out + 2, 20U);
    for (size_t i = 0; i < 16U; ++i) out[4 + i] = (uint8_t)(i == 0U ? tag : (0x40U + i));
    out[20] = 0x7F;
    out[21] = 0xFF;
    Put16(out + 22, 4U);
    return 24U;
}

static size_t MakeSelfPath(uint8_t *out)
{
    /* Media vendor-defined node with our virtual-disk GUID + 8 payload bytes + End. */
    out[0] = 0x04;
    out[1] = 0x03;
    Put16(out + 2, RAID0_VENDOR_DP_LENGTH);
    memcpy(out + 4, &mRaidDevicePathGuid, 16U);
    Put32(out + 20, 0);
    Put32(out + 24, 0);
    out[28] = 0x7F;
    out[29] = 0xFF;
    Put16(out + 30, 4U);
    return RAID0_DEVICE_PATH_SIZE;
}

static size_t BuildConfig(uint8_t *out, size_t capacity, uint32_t flags, uint32_t stripeBlocks,
    size_t count, const uint8_t *const *paths, const size_t *pathLengths)
{
    assert(count <= RAID0_MAX_MEMBERS);
    assert(capacity >= RAID0_CONFIG_HEADER_SIZE + RAID0_CONFIG_TRAILER_SIZE);
    memcpy(out, RAID0_CONFIG_MAGIC, RAID0_CONFIG_MAGIC_SIZE);
    Put16(out + 8, RAID0_CONFIG_VERSION);
    Put16(out + 10, RAID0_CONFIG_HEADER_SIZE);
    Put32(out + 12, flags);
    Put32(out + 16, stripeBlocks);
    Put16(out + 20, (uint16_t)count);
    Put16(out + 22, 0);
    size_t offset = RAID0_CONFIG_HEADER_SIZE;
    for (size_t i = 0; i < count; ++i) {
        assert(offset + 4U + pathLengths[i] + RAID0_CONFIG_TRAILER_SIZE <= capacity);
        Put16(out + offset, (uint16_t)pathLengths[i]);
        Put16(out + offset + 2, 0);
        memcpy(out + offset + 4, paths[i], pathLengths[i]);
        offset += 4U + pathLengths[i];
    }
    Put32(out + 24, (uint32_t)(offset + RAID0_CONFIG_TRAILER_SIZE));
    Put32(out + offset, TestCrc32(out, offset));
    return offset + RAID0_CONFIG_TRAILER_SIZE;
}

static void SetConfigBytes(const uint8_t *data, size_t length, uint32_t attributes)
{
    memset(&gConfigVar, 0, sizeof(gConfigVar));
    assert(length <= sizeof(gConfigVar.Data));
    memcpy(gConfigVar.Data, data, length);
    gConfigVar.Size = length;
    gConfigVar.Attributes = attributes;
    gConfigVar.Present = 1;
}

static void SetConfigTags(uint32_t flags, uint32_t stripeBlocks, size_t count, const uint8_t *tags)
{
    uint8_t paths[RAID0_MAX_MEMBERS][RAID0_MAX_MEMBER_PATH];
    size_t lengths[RAID0_MAX_MEMBERS];
    const uint8_t *pointers[RAID0_MAX_MEMBERS];
    assert(count <= RAID0_MAX_MEMBERS);
    for (size_t i = 0; i < count; ++i) {
        lengths[i] = MakePath(paths[i], tags[i]);
        pointers[i] = paths[i];
    }
    size_t length = BuildConfig(gCfgScratch, sizeof(gCfgScratch), flags, stripeBlocks, count,
        pointers, lengths);
    SetConfigBytes(gCfgScratch, length, RAID0_VARIABLE_ATTRIBUTES);
}

static void SetConfigDefault(uint32_t flags, uint32_t stripeBlocks, size_t count)
{
    uint8_t tags[RAID0_MAX_MEMBERS];
    for (size_t i = 0; i < count; ++i) tags[i] = (uint8_t)(i + 1U);
    SetConfigTags(flags, stripeBlocks, count, tags);
}

static int GuidEqual(const EFI_GUID *a, const EFI_GUID *b)
{
    return memcmp(a, b, sizeof(EFI_GUID)) == 0;
}

static int NameEquals(const CHAR16 *a, const CHAR16 *b)
{
    for (size_t i = 0;; ++i) {
        if (a[i] != b[i]) return 0;
        if (a[i] == 0) return 1;
    }
}

static void ClearLog(void)
{
    gSim.LogCount = 0;
}

static void LogEvent(uint8_t kind, int member, uint64_t lba, uint32_t blocks)
{
    assert(gSim.LogCount < SIM_MAX_LOG);
    SIM_LOG_ENTRY *entry = &gSim.Log[gSim.LogCount++];
    entry->Kind = kind;
    entry->Member = (uint8_t)member;
    entry->Reserved = 0;
    entry->Lba = lba;
    entry->Blocks = blocks;
}

static EFI_HANDLE AddHandle(void *blockIo, void *devicePath)
{
    for (int i = 0; i < SIM_MAX_HANDLES; ++i) {
        if (!gHandles[i].Used) {
            gHandles[i].Used = 1;
            gHandles[i].BlockIo = blockIo;
            gHandles[i].DevicePath = devicePath;
            return &gHandles[i];
        }
    }
    assert(0);
    return NULL;
}

static EFI_HANDLE FindHandleForBlockIo(void *blockIo)
{
    for (int i = 0; i < SIM_MAX_HANDLES; ++i) {
        if (gHandles[i].Used && gHandles[i].BlockIo == blockIo) return &gHandles[i];
    }
    return NULL;
}

static void RemoveHandle(EFI_HANDLE handle)
{
    assert(handle != NULL);
    SIM_HANDLE *slot = handle;
    assert(slot->Used);
    slot->Used = 0;
    slot->BlockIo = NULL;
    slot->DevicePath = NULL;
}

static EFI_STATUS EFIAPI SimRead(EFI_BLOCK_IO_PROTOCOL *This, uint32_t mediaId, uint64_t lba,
    size_t bufferSize, void *buffer);
static EFI_STATUS EFIAPI SimWrite(EFI_BLOCK_IO_PROTOCOL *This, uint32_t mediaId, uint64_t lba,
    size_t bufferSize, void *buffer);
static EFI_STATUS EFIAPI SimFlush(EFI_BLOCK_IO_PROTOCOL *This);
static EFI_STATUS EFIAPI SimReset(EFI_BLOCK_IO_PROTOCOL *This, uint8_t extendedVerification);

static SIM_MEMBER *AddMember(uint32_t blockSize, uint64_t lastBlock, uint8_t tag)
{
    assert(gMemberCount < SIM_MAX_MEMBERS);
    SIM_MEMBER *member = calloc(1, sizeof(*member));
    assert(member != NULL);
    member->Media.MediaId = 0x1000U + (uint32_t)gMemberCount;
    member->Media.RemovableMedia = 0;
    member->Media.MediaPresent = 1;
    member->Media.LogicalPartition = 0;
    member->Media.ReadOnly = 0;
    member->Media.WriteCaching = 0;
    member->Media.BlockSize = blockSize;
    member->Media.IoAlign = 0;
    member->Media.LastBlock = lastBlock;
    member->Media.LowestAlignedLba = 0;
    member->Media.LogicalBlocksPerPhysicalBlock = 1;
    member->Media.OptimalTransferLengthGranularity = 0;
    member->BlockIo.Revision = RAID0_BLOCK_IO_REVISION2;
    member->BlockIo.Media = &member->Media;
    member->BlockIo.Reset = SimReset;
    member->BlockIo.ReadBlocks = SimRead;
    member->BlockIo.WriteBlocks = SimWrite;
    member->BlockIo.FlushBlocks = SimFlush;
    member->DataSize = (size_t)(lastBlock + 1U) * blockSize;
    member->Data = malloc(member->DataSize);
    assert(member->Data != NULL);
    memset(member->Data, 0xEE, member->DataSize);
    member->DevicePathSize = MakePath(member->DevicePath, tag);
    member->PathTag = tag;
    member->LogMember = gMemberCount;
    member->Handle = AddHandle(&member->BlockIo, member->DevicePath);
    gMembers[gMemberCount++] = member;
    return member;
}

static SIM_MEMBER *FindMember(EFI_BLOCK_IO_PROTOCOL *This)
{
    for (int i = 0; i < gMemberCount; ++i) {
        if (&gMembers[i]->BlockIo == This) return gMembers[i];
    }
    assert(0);
    return NULL;
}

static void MaybeReenter(SIM_MEMBER *member)
{
    if (member->ReenterTarget == NULL ||
        member->ReenterAt != (member->ReenterKind == 1U ? member->ReadCalls :
            member->ReenterKind == 2U ? member->WriteCalls :
            member->ReenterKind == 3U ? member->FlushCalls : member->ResetCalls)) return;
    _Alignas(64) uint8_t scratch[4096];
    EFI_BLOCK_IO_PROTOCOL *virtualDisk = member->ReenterTarget;
    size_t length = virtualDisk->Media->BlockSize;
    memset(scratch, 0x5A, length);
    if (member->ReenterKind == 1U) {
        gSim.ReenterStatus = virtualDisk->ReadBlocks(virtualDisk, virtualDisk->Media->MediaId, 0, length, scratch);
    } else if (member->ReenterKind == 2U) {
        gSim.ReenterStatus = virtualDisk->WriteBlocks(virtualDisk, virtualDisk->Media->MediaId, 0, length, scratch);
    } else if (member->ReenterKind == 3U) {
        gSim.ReenterStatus = virtualDisk->FlushBlocks(virtualDisk);
    } else {
        gSim.ReenterStatus = virtualDisk->Reset(virtualDisk, 0);
    }
}

static EFI_STATUS SimCheckTransfer(SIM_MEMBER *member, uint32_t mediaId, uint64_t lba,
    size_t bufferSize, const void *buffer, int write, uint32_t *blocks)
{
    *blocks = 0;
    if (mediaId != member->Media.MediaId) return RAID0_EFI_MEDIA_CHANGED;
    if (!member->Media.MediaPresent) return RAID0_EFI_NO_MEDIA;
    if (write && member->Media.ReadOnly) return RAID0_EFI_WRITE_PROTECTED;
    if (bufferSize == 0U) return EFI_SUCCESS;
    if (buffer == NULL) return EFI_INVALID_PARAMETER;
    if (member->Media.BlockSize == 0U || bufferSize % member->Media.BlockSize != 0U) {
        return RAID0_EFI_BAD_BUFFER_SIZE;
    }
    if (member->Media.IoAlign != 0U &&
        (((uintptr_t)buffer) & (uintptr_t)(member->Media.IoAlign - 1U)) != 0U) {
        member->MisalignedCalls++;
        return EFI_INVALID_PARAMETER;
    }
    uint64_t count = bufferSize / member->Media.BlockSize;
    if (lba > member->Media.LastBlock || count - 1U > member->Media.LastBlock - lba) {
        member->OutOfBoundsCalls++;
        return EFI_INVALID_PARAMETER;
    }
    *blocks = (uint32_t)count;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimRead(EFI_BLOCK_IO_PROTOCOL *This, uint32_t mediaId, uint64_t lba,
    size_t bufferSize, void *buffer)
{
    SIM_MEMBER *member = FindMember(This);
    member->ReadCalls++;
    LogEvent(LOG_READ, member->LogMember, lba, (uint32_t)(bufferSize / (member->Media.BlockSize ? member->Media.BlockSize : 1U)));
    uint32_t blocks = 0;
    EFI_STATUS status = SimCheckTransfer(member, mediaId, lba, bufferSize, buffer, 0, &blocks);
    if (EFI_ERROR(status)) return status;
    MaybeReenter(member);
    if (member->FailReadAt == member->ReadCalls) return member->FailStatus ? member->FailStatus : EFI_DEVICE_ERROR;
    if (blocks == 0U) return EFI_SUCCESS;
    memcpy(buffer, member->Data + (size_t)lba * member->Media.BlockSize, bufferSize);
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimWrite(EFI_BLOCK_IO_PROTOCOL *This, uint32_t mediaId, uint64_t lba,
    size_t bufferSize, void *buffer)
{
    SIM_MEMBER *member = FindMember(This);
    member->WriteCalls++;
    LogEvent(LOG_WRITE, member->LogMember, lba, (uint32_t)(bufferSize / (member->Media.BlockSize ? member->Media.BlockSize : 1U)));
    uint32_t blocks = 0;
    EFI_STATUS status = SimCheckTransfer(member, mediaId, lba, bufferSize, buffer, 1, &blocks);
    if (EFI_ERROR(status)) return status;
    MaybeReenter(member);
    if (member->FailWriteAt == member->WriteCalls) return member->FailStatus ? member->FailStatus : EFI_DEVICE_ERROR;
    if (blocks == 0U) return EFI_SUCCESS;
    memcpy(member->Data + (size_t)lba * member->Media.BlockSize, buffer, bufferSize);
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimFlush(EFI_BLOCK_IO_PROTOCOL *This)
{
    SIM_MEMBER *member = FindMember(This);
    member->FlushCalls++;
    LogEvent(LOG_FLUSH, member->LogMember, 0, 0);
    MaybeReenter(member);
    if (member->FailFlushAt == member->FlushCalls) return member->FailStatus ? member->FailStatus : EFI_DEVICE_ERROR;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimReset(EFI_BLOCK_IO_PROTOCOL *This, uint8_t extendedVerification)
{
    (void)extendedVerification;
    SIM_MEMBER *member = FindMember(This);
    member->ResetCalls++;
    LogEvent(LOG_RESET, member->LogMember, 0, 0);
    MaybeReenter(member);
    if (member->FailResetAt == member->ResetCalls) return member->FailStatus ? member->FailStatus : EFI_DEVICE_ERROR;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimAllocatePool(uint32_t type, size_t size, void **buffer)
{
    assert(type == RAID0_EFI_BOOT_SERVICES_DATA);
    assert(buffer != NULL);
    gSim.AllocCalls++;
    if (gSim.FailAllocAtCall == gSim.AllocCalls) return EFI_OUT_OF_RESOURCES;
    void *memory = malloc(size ? size : 1U);
    if (memory == NULL) return EFI_OUT_OF_RESOURCES;
    int slot = -1;
    for (int i = 0; i < SIM_MAX_ALLOCS; ++i) {
        if (gAllocations[i] == NULL) { slot = i; break; }
    }
    assert(slot >= 0);
    gAllocations[slot] = memory;
    gSim.OutstandingAllocs++;
    *buffer = memory;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimFreePool(void *buffer)
{
    assert(buffer != NULL);
    int found = 0;
    for (int i = 0; i < SIM_MAX_ALLOCS; ++i) {
        if (gAllocations[i] == buffer) {
            gAllocations[i] = NULL;
            found = 1;
            break;
        }
    }
    assert(found);
    gSim.OutstandingAllocs--;
    gSim.FreeCalls++;
    free(buffer);
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimHandleProtocol(EFI_HANDLE handle, const EFI_GUID *guid, void **out)
{
    gSim.HandleProtocolCalls++;
    assert(handle != NULL && guid != NULL && out != NULL);
    *out = NULL;
    SIM_HANDLE *slot = handle;
    for (int i = 0; i < SIM_MAX_HANDLES; ++i) {
        if (&gHandles[i] == slot && slot->Used) {
            if (GuidEqual(guid, &mBlockIoGuid)) {
                *out = slot->BlockIo;
                return EFI_SUCCESS;
            }
            if (GuidEqual(guid, &mDevicePathGuid)) {
                if (slot->DevicePath == NULL) return EFI_UNSUPPORTED;
                *out = slot->DevicePath;
                return EFI_SUCCESS;
            }
            return EFI_UNSUPPORTED;
        }
    }
    return EFI_UNSUPPORTED;
}

static EFI_STATUS EFIAPI SimLocateHandleBuffer(uint32_t searchType, const EFI_GUID *protocol,
    void *searchKey, size_t *count, EFI_HANDLE **buffer)
{
    gSim.LocateHandleCalls++;
    assert(searchType == RAID0_EFI_LOCATE_BY_PROTOCOL);
    assert(protocol != NULL && GuidEqual(protocol, &mBlockIoGuid));
    assert(searchKey == NULL && count != NULL && buffer != NULL);
    size_t total = 0;
    for (int i = 0; i < SIM_MAX_HANDLES; ++i) {
        if (gHandles[i].Used && gHandles[i].BlockIo != NULL) total++;
    }
    if (total == 0U) {
        *count = 0;
        *buffer = NULL;
        return EFI_NOT_FOUND;
    }
    void *memory = NULL;
    EFI_STATUS status = SimAllocatePool(RAID0_EFI_BOOT_SERVICES_DATA, total * sizeof(EFI_HANDLE), &memory);
    if (EFI_ERROR(status)) return status;
    EFI_HANDLE *handles = memory;
    size_t index = 0;
    for (int i = 0; i < SIM_MAX_HANDLES; ++i) {
        if (gHandles[i].Used && gHandles[i].BlockIo != NULL) handles[index++] = &gHandles[i];
    }
    *count = total;
    *buffer = handles;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimInstallMultiple(EFI_HANDLE *handle, ...)
{
    assert(handle != NULL);
    gSim.InstallCalls++;
    if (gSim.FailInstall) return EFI_OUT_OF_RESOURCES;
    void *blockIo = NULL;
    void *devicePath = NULL;
    va_list args;
    va_start(args, handle);
    for (;;) {
        const EFI_GUID *guid = va_arg(args, const EFI_GUID *);
        if (guid == NULL) break;
        void *interface = va_arg(args, void *);
        if (GuidEqual(guid, &mBlockIoGuid)) blockIo = interface;
        else if (GuidEqual(guid, &mDevicePathGuid)) devicePath = interface;
        else assert(0);
    }
    va_end(args);
    assert(blockIo != NULL && devicePath != NULL);
    EFI_HANDLE created = AddHandle(blockIo, devicePath);
    gSim.InstalledHandle = created;
    gSim.InstalledBlockIo = blockIo;
    gSim.InstalledDevicePath = devicePath;
    *handle = created;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimUninstallMultiple(EFI_HANDLE handle, ...)
{
    gSim.UninstallCalls++;
    assert(handle != NULL && handle == gSim.InstalledHandle);
    RemoveHandle(handle);
    gSim.InstalledHandle = NULL;
    gSim.InstalledBlockIo = NULL;
    gSim.InstalledDevicePath = NULL;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimCreateEventEx(uint32_t type, size_t tpl, EFI_EVENT_NOTIFY notify,
    const void *context, const EFI_GUID *group, EFI_EVENT *event)
{
    gSim.CreateEventCalls++;
    if (gSim.FailCreateEvent) return EFI_OUT_OF_RESOURCES;
    assert(type == EVT_NOTIFY_SIGNAL && tpl == TPL_CALLBACK && notify != NULL);
    assert(group != NULL && GuidEqual(group, &mReadyToBootGuid));
    assert(event != NULL && !gSim.ReadyEventActive);
    gSim.ReadyCallback = notify;
    gSim.ReadyContext = (void *)context;
    gSim.ReadyEventActive = 1;
    *event = &gSim.EventToken;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimCloseEvent(EFI_EVENT event)
{
    gSim.CloseEventCalls++;
    if (gSim.FailCloseEvent) return EFI_DEVICE_ERROR;
    assert(event == &gSim.EventToken && gSim.ReadyEventActive);
    gSim.ReadyEventActive = 0;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimGetVariable(const CHAR16 *name, const EFI_GUID *guid,
    uint32_t *attributes, size_t *size, void *data)
{
    assert(name != NULL && guid != NULL && attributes != NULL && size != NULL);
    if (!GuidEqual(guid, &mRaidVariableGuid)) return EFI_NOT_FOUND;
    SIM_VARIABLE *variable = NULL;
    if (NameEquals(name, mConfigName)) variable = &gConfigVar;
    else if (NameEquals(name, mStatusName)) variable = &gStatusVar;
    else return EFI_NOT_FOUND;
    if (gSim.RuntimeFailGet) return EFI_DEVICE_ERROR;
    if (!variable->Present) return EFI_NOT_FOUND;
    if (data == NULL) {
        assert(*size == 0U);
        gSim.GetVarSizeProbes++;
        *size = variable->Size;
        *attributes = variable->Attributes;
        return EFI_BUFFER_TOO_SMALL;
    }
    if (gSim.FailDataGet) return EFI_DEVICE_ERROR;
    gSim.GetVarReads++;
    if (*size < variable->Size) {
        *size = variable->Size;
        *attributes = variable->Attributes;
        return EFI_BUFFER_TOO_SMALL;
    }
    memcpy(data, variable->Data, variable->Size);
    *size = variable->Size;
    *attributes = variable->Attributes;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI SimSetVariable(const CHAR16 *name, const EFI_GUID *guid,
    uint32_t attributes, size_t size, const void *data)
{
    gSim.SetVarCalls++;
    assert(name != NULL && guid != NULL);
    if (!GuidEqual(guid, &mRaidVariableGuid)) return EFI_INVALID_PARAMETER;
    SIM_VARIABLE *variable = NULL;
    if (NameEquals(name, mStatusName)) variable = &gStatusVar;
    else if (NameEquals(name, mConfigName)) variable = &gConfigVar;
    else return EFI_INVALID_PARAMETER;
    if (data == NULL || size == 0U) {
        memset(variable, 0, sizeof(*variable));
        return EFI_SUCCESS;
    }
    if (size > sizeof(variable->Data)) return EFI_OUT_OF_RESOURCES;
    memcpy(variable->Data, data, size);
    variable->Size = size;
    variable->Attributes = attributes;
    variable->Present = 1;
    return EFI_SUCCESS;
}

static void WireSystem(void)
{
    memset(&gBoot, 0, sizeof(gBoot));
    memset(&gRuntime, 0, sizeof(gRuntime));
    memset(&gSystem, 0, sizeof(gSystem));
    gBoot.AllocatePool = SimAllocatePool;
    gBoot.FreePool = SimFreePool;
    gBoot.HandleProtocol = SimHandleProtocol;
    gBoot.LocateHandleBuffer = SimLocateHandleBuffer;
    gBoot.InstallMultipleProtocolInterfaces = SimInstallMultiple;
    gBoot.UninstallMultipleProtocolInterfaces = SimUninstallMultiple;
    gBoot.CreateEventEx = SimCreateEventEx;
    gBoot.CloseEvent = SimCloseEvent;
    gRuntime.GetVariable = SimGetVariable;
    gRuntime.SetVariable = SimSetVariable;
    gSystem.BootServices = &gBoot;
    gSystem.RuntimeServices = &gRuntime;
}

static void ResetAll(void)
{
    Raid0ResetState();
    mRuntime = NULL;
    for (int i = 0; i < gMemberCount; ++i) {
        free(gMembers[i]->Data);
        free(gMembers[i]);
    }
    gMemberCount = 0;
    memset(gMembers, 0, sizeof(gMembers));
    memset(gHandles, 0, sizeof(gHandles));
    memset(&gConfigVar, 0, sizeof(gConfigVar));
    memset(&gStatusVar, 0, sizeof(gStatusVar));
    memset(&gSim, 0, sizeof(gSim));
    memset(gAllocations, 0, sizeof(gAllocations));
    WireSystem();
}

static RAID0_STATUS ReadStatus(void)
{
    RAID0_STATUS status;
    assert(gStatusVar.Present);
    assert(gStatusVar.Size == RAID0_STATUS_SIZE);
    assert(gStatusVar.Attributes == RAID0_VARIABLE_ATTRIBUTES);
    memcpy(&status, gStatusVar.Data, sizeof(status));
    assert(memcmp(status.Magic, RAID0_STATUS_MAGIC, RAID0_STATUS_MAGIC_SIZE) == 0);
    assert(status.Version == RAID0_STATUS_VERSION && status.Size == RAID0_STATUS_SIZE);
    assert(status.Crc32 == TestCrc32(gStatusVar.Data, RAID0_STATUS_SIZE - 4U));
    return status;
}

static void CheckRejected(uint32_t reason, uint32_t detail)
{
    assert(!mArray.Active);
    assert(gSim.InstalledHandle == NULL);
    assert(gSim.OutstandingAllocs == 0);
    RAID0_STATUS status = ReadStatus();
    assert(status.State == RAID0_STATE_REJECTED);
    assert(status.Reason == reason);
    assert(status.Detail == detail);
    assert(status.FlushResult == 0U && status.FlushDetail == RAID0_STATUS_DETAIL_NONE);
}

static EFI_STATUS RunRejected(uint32_t reason, uint32_t detail)
{
    EFI_STATUS status = Raid0Entry(NULL, &gSystem);
    assert(status == EFI_SUCCESS);
    CheckRejected(reason, detail);
    return status;
}

static void RemoveVirtualHandle(void)
{
    if (gSim.InstalledHandle != NULL) {
        RemoveHandle(gSim.InstalledHandle);
        gSim.InstalledHandle = NULL;
        gSim.InstalledBlockIo = NULL;
        gSim.InstalledDevicePath = NULL;
    }
    gSim.ReadyEventActive = 0;
    gSim.ReadyCallback = NULL;
    gSim.ReadyContext = NULL;
}

static void FireReadyToBoot(void)
{
    assert(gSim.ReadyEventActive && gSim.ReadyCallback != NULL);
    gSim.ReadyCallback(&gSim.EventToken, gSim.ReadyContext);
    assert(!gSim.ReadyEventActive);
}

static void SimulateSleepResume(void)
{
    Raid0ResetState();
    mRuntime = NULL;
    RemoveVirtualHandle();
    gSim.AllocCalls = gSim.FreeCalls = gSim.InstallCalls = gSim.UninstallCalls = 0;
    gSim.CreateEventCalls = gSim.CloseEventCalls = gSim.LocateHandleCalls = gSim.HandleProtocolCalls = 0;
    gSim.SetVarCalls = gSim.GetVarSizeProbes = gSim.GetVarReads = 0;
    for (int i = 0; i < gMemberCount; ++i) {
        SIM_MEMBER *member = gMembers[i];
        member->ReadCalls = member->WriteCalls = member->FlushCalls = member->ResetCalls = 0;
        member->OutOfBoundsCalls = member->MisalignedCalls = 0;
        member->FailReadAt = member->FailWriteAt = member->FailFlushAt = member->FailResetAt = 0;
        member->FailStatus = EFI_SUCCESS;
        member->ReenterTarget = NULL;
        member->ReenterKind = 0;
        member->ReenterAt = 0;
    }
    ClearLog();
}

static void TestCrcAndDevicePathValidation(void)
{
    assert(Raid0Crc32("123456789", 9) == 0xCBF43926U);
    assert(TestCrc32((const uint8_t *)"123456789", 9) == 0xCBF43926U);

    uint8_t path[64];
    size_t length = MakePath(path, 1);
    assert(length == 24U);
    assert(Raid0ValidateDevicePath(path, length) == 1);
    assert(Raid0DevicePathLength(path) == length);

    uint8_t bad[64];
    memcpy(bad, path, length);
    bad[length - 4U] = 0x00;
    assert(Raid0ValidateDevicePath(bad, length) == 0);
    memcpy(bad, path, length);
    assert(Raid0ValidateDevicePath(bad, length - 1U) == 0);
    assert(Raid0ValidateDevicePath(bad, 3U) == 0);
    assert(Raid0ValidateDevicePath(NULL, length) == 0);
    memcpy(bad, path, length);
    Put16(bad + 2, 3U);
    assert(Raid0ValidateDevicePath(bad, length) == 0);
    memcpy(bad, path, length);
    Put16(bad + 2, 30U);
    assert(Raid0ValidateDevicePath(bad, length) == 0);
    memcpy(bad, path, length);
    bad[length] = 0x7F;
    bad[length + 1U] = 0xFF;
    Put16(bad + length + 2U, 4U);
    assert(Raid0ValidateDevicePath(bad, length + 4U) == 0);
    assert(Raid0ValidateDevicePath(path, RAID0_MAX_MEMBER_PATH + 1U) == 0);
    assert(Raid0DevicePathLength(NULL) == 0);

    /* A node that carries our virtual-disk vendor GUID is a self reference. */
    uint8_t self[RAID0_DEVICE_PATH_SIZE];
    assert(MakeSelfPath(self) == sizeof(self));
    assert(Raid0ValidateDevicePath(self, sizeof(self)) == 2);
    /* The same node with a different GUID is an ordinary opaque path. */
    self[4] ^= 0x01;
    assert(Raid0ValidateDevicePath(self, sizeof(self)) == 1);
}

static void TestFixedWireVectors(void)
{
    /* Shared with Raid0ConfigTests.cs: pins the C and C# wire formats together. */
    static const uint8_t configVector[] = {
        0x58, 0x56, 0x33, 0x52, 0x41, 0x49, 0x44, 0x30, 0x01, 0x00, 0x1C, 0x00,
        0x03, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00,
        0x58, 0x00, 0x00, 0x00, 0x18, 0x00, 0x00, 0x00, 0x01, 0x04, 0x14, 0x00,
        0x01, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x4B,
        0x4C, 0x4D, 0x4E, 0x4F, 0x7F, 0xFF, 0x04, 0x00, 0x18, 0x00, 0x00, 0x00,
        0x01, 0x04, 0x14, 0x00, 0x02, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47,
        0x48, 0x49, 0x4A, 0x4B, 0x4C, 0x4D, 0x4E, 0x4F, 0x7F, 0xFF, 0x04, 0x00,
        0x99, 0x70, 0x22, 0x9B
    };
    static const uint8_t statusVector[] = {
        0x58, 0x56, 0x33, 0x52, 0x41, 0x49, 0x44, 0x53, 0x01, 0x00, 0x50, 0x00,
        0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF,
        0x78, 0x56, 0x34, 0x12, 0x01, 0x00, 0x00, 0x00, 0xF0, 0xDE, 0xBC, 0x9A,
        0x10, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x40, 0x00, 0x00, 0x00,
        0x03, 0x00, 0x00, 0x00, 0x5F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x20, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0xFF, 0xFF, 0xFF, 0xFF, 0x02, 0x2E, 0x82, 0x7B
    };
    RAID0_CONFIG_VIEW view;
    memset(&view, 0, sizeof(view));
    assert(Raid0ParseConfig(configVector, sizeof(configVector), &view) == RAID0_REASON_NONE);
    assert(view.Flags == (RAID0_CONFIG_FLAG_ENABLED | RAID0_CONFIG_FLAG_READ_ONLY));
    assert(view.StripeBlocks == 16U && view.MemberCount == 2U && view.ConfigSize == 88U);
    assert(view.ConfigCrc32 == 0x9B227099U);

    uint8_t paths[2][24];
    size_t lengths[2];
    const uint8_t *pointers[2];
    for (size_t i = 0; i < 2U; ++i) {
        lengths[i] = MakePath(paths[i], (uint8_t)(i + 1U));
        pointers[i] = paths[i];
    }
    uint8_t built[128];
    size_t builtLength = BuildConfig(built, sizeof(built), 3U, 16U, 2U, pointers, lengths);
    assert(builtLength == sizeof(configVector));
    assert(memcmp(built, configVector, sizeof(configVector)) == 0);

    RAID0_STATUS status;
    ZeroBytes(&status, sizeof(status));
    CopyBytes(status.Magic, RAID0_STATUS_MAGIC, RAID0_STATUS_MAGIC_SIZE);
    status.Version = RAID0_STATUS_VERSION;
    status.Size = RAID0_STATUS_SIZE;
    status.State = RAID0_STATE_ACTIVE;
    status.Reason = RAID0_REASON_NONE;
    status.Detail = RAID0_STATUS_DETAIL_NONE;
    status.ConfigCrc32 = 0x12345678U;
    status.Flags = RAID0_CONFIG_FLAG_ENABLED;
    status.MediaId = 0x9ABCDEF0U;
    status.StripeBlocks = 16U;
    status.BlockSize = 512U;
    status.IoAlign = 64U;
    status.MemberCount = 3U;
    status.Reserved = 0U;
    status.LastBlock = 95U;
    status.UsableBlocksPerMember = 32U;
    status.FlushResult = 0U;
    status.FlushDetail = RAID0_STATUS_DETAIL_NONE;
    status.Crc32 = Raid0Crc32(&status, sizeof(status) - sizeof(uint32_t));
    assert(sizeof(status) == sizeof(statusVector));
    assert(memcmp(&status, statusVector, sizeof(statusVector)) == 0);
}

static void TestParserRejections(void)
{
    ResetAll();
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    uint8_t valid[160];
    size_t validLength = gConfigVar.Size;
    assert(validLength == 88U);
    memcpy(valid, gConfigVar.Data, validLength);

    RAID0_CONFIG_VIEW view;
    memset(&view, 0, sizeof(view));
    assert(Raid0ParseConfig(valid, validLength, &view) == RAID0_REASON_NONE);
    assert(view.Flags == RAID0_CONFIG_FLAG_ENABLED);
    assert(view.StripeBlocks == 8U && view.MemberCount == 2U);
    assert(view.ConfigSize == validLength);
    assert(view.ConfigCrc32 == TestCrc32(valid, validLength - 4U));
    assert(view.PathLength[0] == 24U && view.PathLength[1] == 24U);

    uint8_t buffer[256];

#define EXPECT_PARSER_ERROR(bytes, length, expected) do { \
        memset(&view, 0, sizeof(view)); \
        assert(Raid0ParseConfig((bytes), (length), &view) == (expected)); \
    } while (0)
#define COPY_VALID() memcpy(buffer, valid, validLength)
#define FIX_CRC() Put32(buffer + validLength - 4U, TestCrc32(buffer, validLength - 4U))

    EXPECT_PARSER_ERROR(valid, 31U, RAID0_REASON_CONFIG_TOO_SHORT);
    EXPECT_PARSER_ERROR(valid, RAID0_MAX_CONFIG_SIZE + 1U, RAID0_REASON_CONFIG_TOO_LARGE);
    EXPECT_PARSER_ERROR(NULL, 0U, RAID0_REASON_CONFIG_READ);

    COPY_VALID(); buffer[0] ^= 0x01;
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_MAGIC);

    COPY_VALID(); Put16(buffer + 8, 2U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_VERSION);

    COPY_VALID(); Put16(buffer + 10, 27U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_HEADER_SIZE);

    COPY_VALID(); Put16(buffer + 22, 1U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_RESERVED);

    COPY_VALID(); Put32(buffer + 12, 0x4U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_FLAGS);

    const uint32_t badStripes[] = {0U, 4U, 7U, 12U, 4096U};
    for (size_t i = 0; i < sizeof(badStripes) / sizeof(badStripes[0]); ++i) {
        COPY_VALID(); Put32(buffer + 16, badStripes[i]); FIX_CRC();
        EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_STRIPE);
    }

    COPY_VALID(); Put16(buffer + 20, 1U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_MEMBER_COUNT);
    COPY_VALID(); Put16(buffer + 20, 9U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_MEMBER_COUNT);

    COPY_VALID(); Put32(buffer + 24, (uint32_t)(validLength - 4U)); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_TOTAL_SIZE);

    COPY_VALID(); buffer[validLength - 1U] ^= 0x01;
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_CRC);

    /* Member entry header defects. */
    COPY_VALID(); Put16(buffer + 28 + 2, 1U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_ENTRY);
    COPY_VALID(); Put16(buffer + 28, 3U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_ENTRY);
    COPY_VALID(); Put16(buffer + 28, 257U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_ENTRY);
    COPY_VALID(); Put16(buffer + 28, 200U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_ENTRY);
    /* Truncated stream: second entry header does not fit. */
    COPY_VALID(); Put16(buffer + 28, 80U); FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_ENTRY);

    /* Broken device path inside member 0. */
    COPY_VALID(); buffer[28 + 4 + 20] = 0x00; FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_DEVICE_PATH);

    /* Duplicate member path. */
    uint8_t dupPath[24];
    MakePath(dupPath, 1);
    COPY_VALID();
    memcpy(buffer + 28 + 4 + 24 + 4, dupPath, 24U);
    FIX_CRC();
    EXPECT_PARSER_ERROR(buffer, validLength, RAID0_REASON_CONFIG_DUPLICATE_MEMBER);

    /* Trailing bytes between the last member entry and the CRC. */
    uint8_t trailing[256];
    memcpy(trailing, valid, validLength - 4U);
    memset(trailing + validLength - 4U, 0, 4U);
    Put32(trailing + 24, (uint32_t)(validLength + 4U));
    Put32(trailing + validLength, TestCrc32(trailing, validLength));
    EXPECT_PARSER_ERROR(trailing, validLength + 4U, RAID0_REASON_CONFIG_TRAILING_DATA);

    /* Self-reference device path. */
    uint8_t selfPath[RAID0_DEVICE_PATH_SIZE];
    assert(MakeSelfPath(selfPath) == sizeof(selfPath));
    uint8_t normalPath[24];
    size_t normalLength = MakePath(normalPath, 1);
    const uint8_t *selfPaths[2] = {normalPath, selfPath};
    const size_t selfLengths[2] = {normalLength, sizeof(selfPath)};
    size_t selfConfigLength = BuildConfig(buffer, sizeof(buffer), RAID0_CONFIG_FLAG_ENABLED, 8U, 2U,
        selfPaths, selfLengths);
    EXPECT_PARSER_ERROR(buffer, selfConfigLength, RAID0_REASON_CONFIG_SELF_REFERENCE);

    /* A disabled flag combination is still a structurally valid config. */
    COPY_VALID(); Put32(buffer + 12, 0U); FIX_CRC();
    memset(&view, 0, sizeof(view));
    assert(Raid0ParseConfig(buffer, validLength, &view) == RAID0_REASON_NONE);
    assert((view.Flags & RAID0_CONFIG_FLAG_ENABLED) == 0U);

#undef EXPECT_PARSER_ERROR
#undef COPY_VALID
#undef FIX_CRC
}

static void TestNoConfigDisabledAndSelfReference(void)
{
    /* Without the variable the driver is completely silent. */
    ResetAll();
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    assert(!mArray.Active && gSim.InstalledHandle == NULL);
    assert(gSim.LocateHandleCalls == 0 && gSim.InstallCalls == 0 && gSim.SetVarCalls == 0);
    assert(gSim.CreateEventCalls == 0 && gSim.AllocCalls == 0);

    /* Variable present with flags=0: valid, deliberately disabled. */
    ResetAll();
    AddMember(512, 31, 1);
    AddMember(512, 31, 2);
    SetConfigDefault(0U, 8, 2);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    assert(!mArray.Active && gSim.InstalledHandle == NULL && gSim.InstallCalls == 0);
    assert(gSim.LocateHandleCalls == 0 && gSim.CreateEventCalls == 0);
    assert(gSim.OutstandingAllocs == 0);
    RAID0_STATUS status = ReadStatus();
    assert(status.State == RAID0_STATE_DISABLED && status.Reason == RAID0_REASON_NONE);
    assert(status.MediaId == 0U && status.FlushDetail == RAID0_STATUS_DETAIL_NONE);
    assert(gSim.SetVarCalls == 1);

    /* A config that names our own virtual device path is rejected before any handle lookup. */
    ResetAll();
    AddMember(512, 31, 1);
    AddMember(512, 31, 2);
    uint8_t selfPath[RAID0_DEVICE_PATH_SIZE];
    assert(MakeSelfPath(selfPath) == sizeof(selfPath));
    uint8_t normalPath[24];
    size_t normalLength = MakePath(normalPath, 1);
    const uint8_t *paths[2] = {normalPath, selfPath};
    const size_t lengths[2] = {normalLength, sizeof(selfPath)};
    size_t length = BuildConfig(gCfgScratch, sizeof(gCfgScratch), RAID0_CONFIG_FLAG_ENABLED, 8U, 2U,
        paths, lengths);
    SetConfigBytes(gCfgScratch, length, RAID0_VARIABLE_ATTRIBUTES);
    RunRejected(RAID0_REASON_CONFIG_SELF_REFERENCE, RAID0_STATUS_DETAIL_NONE);
    assert(gSim.LocateHandleCalls == 0 && gSim.InstallCalls == 0);
}

static void TestTwoMemberStriping(void)
{
    ResetAll();
    SIM_MEMBER *m0 = AddMember(512, 31, 1);
    SIM_MEMBER *m1 = AddMember(512, 31, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    assert(mArray.Active && gSim.InstalledHandle != NULL);
    assert(gSim.OutstandingAllocs == 0);
    assert(gSim.AllocCalls == 2 && gSim.FreeCalls == 2); /* config + handle array */
    assert(gSim.ReadyEventActive && gSim.CreateEventCalls == 1);

    EFI_BLOCK_IO_PROTOCOL *v = gSim.InstalledBlockIo;
    assert(v == &mArray.Instance && gSim.InstalledDevicePath == &mArray.DevicePath);
    assert(v->Revision == RAID0_BLOCK_IO_REVISION2);
    assert(v->Media == &mArray.Media);
    assert(v->Reset == Raid0Reset && v->ReadBlocks == Raid0ReadBlocks);
    assert(v->WriteBlocks == Raid0WriteBlocks && v->FlushBlocks == Raid0FlushBlocks);
    EFI_BLOCK_IO_MEDIA *media = v->Media;
    assert(media->MediaId != 0U && media->MediaId == TestCrc32(gConfigVar.Data, gConfigVar.Size - 4U));
    assert(media->RemovableMedia == 0 && media->MediaPresent == 1 && media->LogicalPartition == 0);
    assert(media->ReadOnly == 0 && media->WriteCaching == 0);
    assert(media->BlockSize == 512U && media->IoAlign == 0U && media->LastBlock == 63U);
    assert(media->LowestAlignedLba == 0U && media->LogicalBlocksPerPhysicalBlock == 1U);
    assert(media->OptimalTransferLengthGranularity == 0U);
    assert(mArray.MemberCount == 2U && mArray.StripeBlocks == 8U && mArray.UsableBlocksPerMember == 32U);
    assert(mArray.DevicePath.Type == RAID0_DP_MEDIA_TYPE && mArray.DevicePath.SubType == RAID0_DP_MEDIA_VENDOR_SUBTYPE);
    assert(mArray.DevicePath.Length == RAID0_VENDOR_DP_LENGTH && mArray.DevicePath.EndLength == 4U);
    assert(Raid0ValidateDevicePath((const uint8_t *)&mArray.DevicePath, RAID0_DEVICE_PATH_SIZE) == 2);
    assert(Raid0DevicePathLength((const uint8_t *)&mArray.DevicePath) == RAID0_DEVICE_PATH_SIZE);

    RAID0_SLICE slice;
    Raid0MapSlice(17, 100, &slice);
    assert(slice.Member == 0U && slice.MemberLba == 9U && slice.Blocks == 7U);
    Raid0MapSlice(63, 1, &slice);
    assert(slice.Member == 1U && slice.MemberLba == 31U && slice.Blocks == 1U);

    _Alignas(64) uint8_t input[16 * 512];
    _Alignas(64) uint8_t readback[16 * 512];
    _Alignas(64) uint8_t full[64 * 512];
    _Alignas(64) uint8_t fullRead[64 * 512];
    for (size_t i = 0; i < sizeof(input); ++i) input[i] = (uint8_t)(i * 37U + 11U);

    ClearLog();
    assert(v->WriteBlocks(v, media->MediaId, 3, sizeof(input), input) == EFI_SUCCESS);
    assert(gSim.LogCount == 5);
    assert(gSim.Log[0].Kind == LOG_WRITE && gSim.Log[0].Member == 0 && gSim.Log[0].Lba == 3 && gSim.Log[0].Blocks == 5);
    assert(gSim.Log[1].Kind == LOG_WRITE && gSim.Log[1].Member == 1 && gSim.Log[1].Lba == 0 && gSim.Log[1].Blocks == 8);
    assert(gSim.Log[2].Kind == LOG_WRITE && gSim.Log[2].Member == 0 && gSim.Log[2].Lba == 8 && gSim.Log[2].Blocks == 3);
    assert(gSim.Log[3].Kind == LOG_FLUSH && gSim.Log[3].Member == 0);
    assert(gSim.Log[4].Kind == LOG_FLUSH && gSim.Log[4].Member == 1);
    assert(m0->WriteCalls == 2 && m1->WriteCalls == 1);
    assert(m0->FlushCalls == 1 && m1->FlushCalls == 1);
    assert(memcmp(m0->Data + 3 * 512, input, 5 * 512) == 0);
    assert(memcmp(m1->Data, input + 5 * 512, 8 * 512) == 0);
    assert(memcmp(m0->Data + 8 * 512, input + 13 * 512, 3 * 512) == 0);
    assert(m0->Data[2 * 512] == 0xEE && m0->Data[11 * 512] == 0xEE && m1->Data[8 * 512] == 0xEE);

    memset(readback, 0, sizeof(readback));
    ClearLog();
    assert(v->ReadBlocks(v, media->MediaId, 3, sizeof(readback), readback) == EFI_SUCCESS);
    assert(memcmp(readback, input, sizeof(input)) == 0);
    assert(gSim.LogCount == 3);
    assert(gSim.Log[0].Kind == LOG_READ && gSim.Log[0].Member == 0 && gSim.Log[0].Lba == 3 && gSim.Log[0].Blocks == 5);
    assert(gSim.Log[1].Kind == LOG_READ && gSim.Log[1].Member == 1 && gSim.Log[1].Lba == 0 && gSim.Log[1].Blocks == 8);
    assert(gSim.Log[2].Kind == LOG_READ && gSim.Log[2].Member == 0 && gSim.Log[2].Lba == 8 && gSim.Log[2].Blocks == 3);

    /* Last virtual block maps onto the last usable block of the last member. */
    ClearLog();
    memset(readback, 0, sizeof(readback));
    assert(v->ReadBlocks(v, media->MediaId, 63, 512, readback) == EFI_SUCCESS);
    assert(gSim.LogCount == 1 && gSim.Log[0].Kind == LOG_READ && gSim.Log[0].Member == 1 && gSim.Log[0].Lba == 31U);
    for (size_t i = 0; i < 512U; ++i) assert(readback[i] == 0xEE);

    /* Whole-disk read walks all eight stripes alternately. */
    ClearLog();
    assert(v->ReadBlocks(v, media->MediaId, 0, sizeof(fullRead), fullRead) == EFI_SUCCESS);
    assert(gSim.LogCount == 8);
    for (uint32_t stripe = 0; stripe < 8U; ++stripe) {
        assert(gSim.Log[stripe].Kind == LOG_READ);
        assert(gSim.Log[stripe].Member == (stripe % 2U));
        assert(gSim.Log[stripe].Lba == (uint64_t)(stripe / 2U) * 8U);
        assert(gSim.Log[stripe].Blocks == 8U);
    }
    assert(memcmp(fullRead + 3 * 512, input, sizeof(input)) == 0);
    assert(fullRead[0] == 0xEE && fullRead[63 * 512] == 0xEE);

    /* Whole-disk write across every stripe and readback. */
    for (size_t i = 0; i < sizeof(full); ++i) full[i] = (uint8_t)(i * 13U + 5U);
    ClearLog();
    assert(v->WriteBlocks(v, media->MediaId, 0, sizeof(full), full) == EFI_SUCCESS);
    assert(gSim.LogCount == 10);
    for (uint32_t stripe = 0; stripe < 8U; ++stripe) {
        assert(gSim.Log[stripe].Kind == LOG_WRITE);
        assert(gSim.Log[stripe].Member == (stripe % 2U));
        assert(gSim.Log[stripe].Lba == (uint64_t)(stripe / 2U) * 8U);
        assert(gSim.Log[stripe].Blocks == 8U);
    }
    assert(gSim.Log[8].Kind == LOG_FLUSH && gSim.Log[8].Member == 0);
    assert(gSim.Log[9].Kind == LOG_FLUSH && gSim.Log[9].Member == 1);
    /* virtual block 17 -> member 0 block 9; virtual block 40 -> member 1 block 16. */
    assert(memcmp(m0->Data + 9 * 512, full + 17 * 512, 512) == 0);
    assert(memcmp(m1->Data + 16 * 512, full + 40 * 512, 512) == 0);
    assert(memcmp(m0->Data + 31 * 512, full + 63 * 512, 512) == 0);
    memset(fullRead, 0, sizeof(fullRead));
    assert(v->ReadBlocks(v, media->MediaId, 0, sizeof(fullRead), fullRead) == EFI_SUCCESS);
    assert(memcmp(fullRead, full, sizeof(full)) == 0);
    assert(m0->OutOfBoundsCalls == 0 && m1->OutOfBoundsCalls == 0);
    assert(m0->MisalignedCalls == 0 && m1->MisalignedCalls == 0);
}

static void TestThreeMembersAndTailBlocks(void)
{
    ResetAll();
    SIM_MEMBER *members[3];
    members[0] = AddMember(512, 20, 1);
    members[1] = AddMember(512, 20, 2);
    members[2] = AddMember(512, 20, 3);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 3);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    EFI_BLOCK_IO_PROTOCOL *v = gSim.InstalledBlockIo;
    assert(v->Media->LastBlock == 47U);
    assert(mArray.UsableBlocksPerMember == 16U && mArray.MemberCount == 3U);

    RAID0_SLICE slice;
    Raid0MapSlice(20, 10, &slice);
    assert(slice.Member == 2U && slice.MemberLba == 4U && slice.Blocks == 4U);
    Raid0MapSlice(47, 1, &slice);
    assert(slice.Member == 2U && slice.MemberLba == 15U && slice.Blocks == 1U);

    _Alignas(64) uint8_t input[48 * 512];
    _Alignas(64) uint8_t readback[48 * 512];
    for (size_t i = 0; i < sizeof(input); ++i) input[i] = (uint8_t)(i * 29U + 7U);
    ClearLog();
    assert(v->WriteBlocks(v, v->Media->MediaId, 0, sizeof(input), input) == EFI_SUCCESS);
    assert(gSim.LogCount == 9);
    for (uint32_t stripe = 0; stripe < 6U; ++stripe) {
        assert(gSim.Log[stripe].Kind == LOG_WRITE);
        assert(gSim.Log[stripe].Member == (stripe % 3U));
        assert(gSim.Log[stripe].Lba == (uint64_t)(stripe / 3U) * 8U);
        assert(gSim.Log[stripe].Blocks == 8U);
    }
    for (uint32_t i = 0; i < 3U; ++i) {
        assert(gSim.Log[6 + i].Kind == LOG_FLUSH && gSim.Log[6 + i].Member == i);
    }
    for (uint32_t i = 0; i < 3U; ++i) {
        SIM_MEMBER *m = members[i];
        assert(memcmp(m->Data, input + i * 8U * 512U, 8U * 512U) == 0);
        assert(memcmp(m->Data + 8U * 512U, input + (24U + i * 8U) * 512U, 8U * 512U) == 0);
        for (size_t block = 16U; block <= 20U; ++block) {
            for (size_t byte = 0; byte < 512U; ++byte) {
                assert(m->Data[block * 512U + byte] == 0xEE);
            }
        }
        assert(m->OutOfBoundsCalls == 0 && m->FlushCalls == 1);
    }
    memset(readback, 0, sizeof(readback));
    assert(v->ReadBlocks(v, v->Media->MediaId, 0, sizeof(readback), readback) == EFI_SUCCESS);
    assert(memcmp(readback, input, sizeof(input)) == 0);
    assert(v->WriteBlocks(v, v->Media->MediaId, 48, 512, input) == EFI_INVALID_PARAMETER);
}

static void TestTransferValidationAndAlignment(void)
{
    ResetAll();
    SIM_MEMBER *m0 = AddMember(512, 31, 1);
    SIM_MEMBER *m1 = AddMember(512, 31, 2);
    m0->Media.IoAlign = 64U;
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    EFI_BLOCK_IO_PROTOCOL *v = gSim.InstalledBlockIo;
    assert(v->Media->IoAlign == 64U);

    static _Alignas(64) uint8_t aligned[64 * 512];
    static _Alignas(64) uint8_t unaligned[64 * 512];
    static _Alignas(64) uint8_t readback[64 * 512];
    uint32_t mediaId = v->Media->MediaId;

    ClearLog();
    assert(v->ReadBlocks(v, mediaId, 0, 0, NULL) == EFI_SUCCESS);
    assert(v->WriteBlocks(v, mediaId, 0, 0, NULL) == EFI_SUCCESS);
    assert(v->ReadBlocks(v, mediaId, 0, 0, unaligned + 1) == EFI_SUCCESS);
    assert(gSim.LogCount == 0);

    assert(v->ReadBlocks(v, mediaId, 0, 512, NULL) == EFI_INVALID_PARAMETER);
    assert(v->WriteBlocks(v, mediaId, 0, 512, NULL) == EFI_INVALID_PARAMETER);
    assert(v->ReadBlocks(v, mediaId, 0, 513, aligned) == RAID0_EFI_BAD_BUFFER_SIZE);
    assert(v->WriteBlocks(v, mediaId, 0, 513, aligned) == RAID0_EFI_BAD_BUFFER_SIZE);
    assert(v->ReadBlocks(v, mediaId + 1, 0, 512, aligned) == RAID0_EFI_MEDIA_CHANGED);
    assert(v->WriteBlocks(v, mediaId + 1, 0, 512, aligned) == RAID0_EFI_MEDIA_CHANGED);
    assert(v->ReadBlocks(v, mediaId, 64, 512, aligned) == EFI_INVALID_PARAMETER);
    assert(v->ReadBlocks(v, mediaId, 63, 1024, aligned) == EFI_INVALID_PARAMETER);
    assert(v->ReadBlocks(v, mediaId, UINT64_MAX, 512, aligned) == EFI_INVALID_PARAMETER);
    assert(v->WriteBlocks(v, mediaId, 63, 1024, aligned) == EFI_INVALID_PARAMETER);
    assert(v->ReadBlocks(v, mediaId, 0, 512, unaligned + 1) == EFI_INVALID_PARAMETER);
    assert(v->WriteBlocks(v, mediaId, 0, 512, unaligned + 1) == EFI_INVALID_PARAMETER);
    assert(v->ReadBlocks(v, mediaId, 0, 512, aligned + 8) == EFI_INVALID_PARAMETER);
    assert(gSim.LogCount == 0);

    EFI_BLOCK_IO_PROTOCOL fake = *v;
    assert(Raid0ReadBlocks(&fake, mediaId, 0, 512, aligned) == EFI_INVALID_PARAMETER);
    assert(Raid0WriteBlocks(&fake, mediaId, 0, 512, aligned) == EFI_INVALID_PARAMETER);
    assert(Raid0FlushBlocks(&fake) == EFI_INVALID_PARAMETER);
    assert(Raid0Reset(&fake, 0) == EFI_INVALID_PARAMETER);
    assert(gSim.LogCount == 0);

    for (size_t i = 0; i < 12U * 512U; ++i) aligned[i] = (uint8_t)(i * 17U + 3U);
    /* Starting at LBA 4 keeps every member slice aligned to 512 bytes. */
    assert(v->WriteBlocks(v, mediaId, 4, 12 * 512, aligned) == EFI_SUCCESS);
    memset(readback, 0, 12 * 512);
    assert(v->ReadBlocks(v, mediaId, 4, 12 * 512, readback) == EFI_SUCCESS);
    assert(memcmp(readback, aligned, 12 * 512) == 0);
    memset(readback, 0, 512);
    assert(v->ReadBlocks(v, mediaId, 63, 512, readback) == EFI_SUCCESS);
    assert(m0->MisalignedCalls == 0 && m1->MisalignedCalls == 0);
    assert(m0->OutOfBoundsCalls == 0 && m1->OutOfBoundsCalls == 0);
}

static void TestWriteThroughAndErrors(void)
{
    ResetAll();
    SIM_MEMBER *m0 = AddMember(512, 31, 1);
    SIM_MEMBER *m1 = AddMember(512, 31, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    EFI_BLOCK_IO_PROTOCOL *v = gSim.InstalledBlockIo;
    uint32_t mediaId = v->Media->MediaId;

    _Alignas(64) uint8_t input[16 * 512];
    _Alignas(64) uint8_t readback[16 * 512];
    for (size_t i = 0; i < sizeof(input); ++i) input[i] = (uint8_t)(i * 19U + 1U);

    /* A failing member write stops the request, keeps completed slices and flushes only touched members. */
    ClearLog();
    m1->FailWriteAt = m1->WriteCalls + 1;
    m1->FailStatus = EFI_DEVICE_ERROR;
    assert(v->WriteBlocks(v, mediaId, 3, sizeof(input), input) == EFI_DEVICE_ERROR);
    assert(gSim.LogCount == 3);
    assert(gSim.Log[0].Kind == LOG_WRITE && gSim.Log[0].Member == 0 && gSim.Log[0].Lba == 3 && gSim.Log[0].Blocks == 5);
    assert(gSim.Log[1].Kind == LOG_WRITE && gSim.Log[1].Member == 1 && gSim.Log[1].Lba == 0 && gSim.Log[1].Blocks == 8);
    assert(gSim.Log[2].Kind == LOG_FLUSH && gSim.Log[2].Member == 0);
    assert(memcmp(m0->Data + 3 * 512, input, 5 * 512) == 0);
    for (size_t i = 0; i < 8U * 512U; ++i) assert(m1->Data[i] == 0xEE);
    assert(m0->FlushCalls == 1 && m1->FlushCalls == 0);
    m1->FailWriteAt = 0;
    m1->FailStatus = EFI_SUCCESS;

    /* A failing flush after all writes is reported and still flushes remaining members in order. */
    ClearLog();
    m1->FailFlushAt = m1->FlushCalls + 1;
    m1->FailStatus = EFI_DEVICE_ERROR;
    assert(v->WriteBlocks(v, mediaId, 3, sizeof(input), input) == EFI_DEVICE_ERROR);
    assert(gSim.LogCount == 5);
    assert(gSim.Log[3].Kind == LOG_FLUSH && gSim.Log[3].Member == 0);
    assert(gSim.Log[4].Kind == LOG_FLUSH && gSim.Log[4].Member == 1);
    assert(m1->FlushCalls == 1);
    m1->FailFlushAt = 0;
    m1->FailStatus = EFI_SUCCESS;

    /* FlushBlocks visits every member and returns the first error. */
    ClearLog();
    m0->FailFlushAt = m0->FlushCalls + 1;
    m0->FailStatus = EFI_DEVICE_ERROR;
    assert(v->FlushBlocks(v) == EFI_DEVICE_ERROR);
    assert(gSim.LogCount == 2);
    assert(gSim.Log[0].Kind == LOG_FLUSH && gSim.Log[0].Member == 0);
    assert(gSim.Log[1].Kind == LOG_FLUSH && gSim.Log[1].Member == 1);
    m0->FailFlushAt = 0;
    m0->FailStatus = EFI_SUCCESS;
    assert(v->FlushBlocks(v) == EFI_SUCCESS);

    /* Read error propagation from a later member. */
    ClearLog();
    m1->FailReadAt = m1->ReadCalls + 1;
    m1->FailStatus = EFI_DEVICE_ERROR;
    assert(v->ReadBlocks(v, mediaId, 3, sizeof(readback), readback) == EFI_DEVICE_ERROR);
    assert(gSim.LogCount == 2);
    assert(gSim.Log[0].Kind == LOG_READ && gSim.Log[0].Member == 0);
    assert(gSim.Log[1].Kind == LOG_READ && gSim.Log[1].Member == 1);
    m1->FailReadAt = 0;
    m1->FailStatus = EFI_SUCCESS;

    /* Runtime geometry change: fail before issuing an out-of-range request. */
    uint32_t m0Writes = m0->WriteCalls;
    uint32_t m1Writes = m1->WriteCalls;
    m1->Media.LastBlock = 4;
    ClearLog();
    assert(v->WriteBlocks(v, mediaId, 8, 8 * 512, input) == EFI_DEVICE_ERROR);
    assert(m1->WriteCalls == m1Writes && m0->WriteCalls == m0Writes);
    assert(m1->OutOfBoundsCalls == 0);
    assert(gSim.LogCount == 0);
    uint32_t m0Reads = m0->ReadCalls;
    uint32_t m1Reads = m1->ReadCalls;
    assert(v->ReadBlocks(v, mediaId, 8, 8 * 512, readback) == EFI_DEVICE_ERROR);
    assert(m0->ReadCalls == m0Reads && m1->ReadCalls == m1Reads && m1->OutOfBoundsCalls == 0);
    m1->Media.LastBlock = 31;

    m1->Media.BlockSize = 1024;
    assert(v->ReadBlocks(v, mediaId, 8, 8 * 512, readback) == EFI_DEVICE_ERROR);
    assert(m1->ReadCalls == m1Reads);
    m1->Media.BlockSize = 512;

    m1->Media.MediaPresent = 0;
    assert(v->ReadBlocks(v, mediaId, 8, 8 * 512, readback) == EFI_DEVICE_ERROR);
    assert(m1->ReadCalls == m1Reads);
    m1->Media.MediaPresent = 1;

    m1->Media.ReadOnly = 1;
    uint32_t m1WritesBefore = m1->WriteCalls;
    assert(v->WriteBlocks(v, mediaId, 8, 8 * 512, input) == RAID0_EFI_WRITE_PROTECTED);
    assert(m1->WriteCalls == m1WritesBefore);
    m1->Media.ReadOnly = 0;

    ClearLog();
    m0->Media.MediaPresent = 0;
    assert(v->FlushBlocks(v) == EFI_DEVICE_ERROR);
    assert(gSim.LogCount == 1 && gSim.Log[0].Kind == LOG_FLUSH && gSim.Log[0].Member == 1);
    m0->Media.MediaPresent = 1;

    /* Reset is forwarded to every member and returns the first failure. */
    ClearLog();
    m1->FailResetAt = m1->ResetCalls + 1;
    m1->FailStatus = EFI_DEVICE_ERROR;
    assert(v->Reset(v, 1) == EFI_DEVICE_ERROR);
    assert(gSim.LogCount == 2);
    assert(gSim.Log[0].Kind == LOG_RESET && gSim.Log[0].Member == 0);
    assert(gSim.Log[1].Kind == LOG_RESET && gSim.Log[1].Member == 1);
    m1->FailResetAt = 0;
    m1->FailStatus = EFI_SUCCESS;
    assert(v->Reset(v, 0) == EFI_SUCCESS);
    assert(m0->ResetCalls == 2 && m1->ResetCalls == 2);
    assert(m0->OutOfBoundsCalls == 0 && m1->OutOfBoundsCalls == 0);
    assert(m0->MisalignedCalls == 0 && m1->MisalignedCalls == 0);
}

static void TestReadOnlyMode(void)
{
    ResetAll();
    SIM_MEMBER *m0 = AddMember(512, 31, 1);
    SIM_MEMBER *m1 = AddMember(512, 31, 2);
    for (size_t i = 0; i < m0->DataSize; ++i) m0->Data[i] = (uint8_t)(i * 3U + 9U);
    for (size_t i = 0; i < m1->DataSize; ++i) m1->Data[i] = (uint8_t)(i * 5U + 2U);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED | RAID0_CONFIG_FLAG_READ_ONLY, 8, 2);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    EFI_BLOCK_IO_PROTOCOL *v = gSim.InstalledBlockIo;
    assert(v->Media->ReadOnly == 1U && v->Media->WriteCaching == 0U);

    _Alignas(64) uint8_t buffer[8 * 512];
    ClearLog();
    assert(v->WriteBlocks(v, v->Media->MediaId, 0, sizeof(buffer), buffer) == RAID0_EFI_WRITE_PROTECTED);
    assert(gSim.LogCount == 0 && m0->WriteCalls == 0 && m1->WriteCalls == 0);
    assert(v->ReadBlocks(v, v->Media->MediaId, 0, sizeof(buffer), buffer) == EFI_SUCCESS);
    assert(memcmp(buffer, m0->Data, sizeof(buffer)) == 0);
    assert(v->FlushBlocks(v) == EFI_SUCCESS);
    assert(m0->FlushCalls == 1 && m1->FlushCalls == 1);

    /* Read-only member accepted when the array itself is declared read-only. */
    ResetAll();
    AddMember(512, 31, 1);
    m1 = AddMember(512, 31, 2);
    m1->Media.ReadOnly = 1;
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED | RAID0_CONFIG_FLAG_READ_ONLY, 8, 2);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    assert(mArray.Active && gSim.InstalledBlockIo != NULL);
    assert(((EFI_BLOCK_IO_PROTOCOL *)gSim.InstalledBlockIo)->Media->ReadOnly == 1U);
}

static void TestGeometryRejections(void)
{
    /* No matching handles at all. */
    ResetAll();
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    RunRejected(RAID0_REASON_MEMBER_NOT_FOUND, 0U);

    /* Only the first of two members exists. */
    ResetAll();
    AddMember(512, 31, 1);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    RunRejected(RAID0_REASON_MEMBER_NOT_FOUND, 1U);

    /* Two handles expose the same device path: ambiguous, not a guess. */
    ResetAll();
    AddMember(512, 31, 1);
    SIM_MEMBER *m1 = AddMember(512, 31, 2);
    AddHandle(&m1->BlockIo, m1->DevicePath);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    RunRejected(RAID0_REASON_MEMBER_AMBIGUOUS, 1U);

    /* Missing callbacks/media protocol fields. */
    ResetAll();
    AddMember(512, 31, 1);
    m1 = AddMember(512, 31, 2);
    m1->BlockIo.FlushBlocks = NULL;
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    RunRejected(RAID0_REASON_MEMBER_CALLBACKS, 1U);

    ResetAll();
    AddMember(512, 31, 1);
    m1 = AddMember(512, 31, 2);
    m1->BlockIo.Media = NULL;
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    RunRejected(RAID0_REASON_MEMBER_NO_MEDIA, 1U);

    /* Media flag rejections. */
    struct { size_t Field; uint32_t Reason; } flagCases[] = {
        {offsetof(EFI_BLOCK_IO_MEDIA, MediaPresent), RAID0_REASON_MEMBER_NO_MEDIA},
        {offsetof(EFI_BLOCK_IO_MEDIA, LogicalPartition), RAID0_REASON_MEMBER_NOT_WHOLE_DISK},
        {offsetof(EFI_BLOCK_IO_MEDIA, RemovableMedia), RAID0_REASON_MEMBER_REMOVABLE},
        {offsetof(EFI_BLOCK_IO_MEDIA, ReadOnly), RAID0_REASON_MEMBER_READ_ONLY}
    };
    for (size_t i = 0; i < sizeof(flagCases) / sizeof(flagCases[0]); ++i) {
        ResetAll();
        AddMember(512, 31, 1);
        m1 = AddMember(512, 31, 2);
        uint8_t *field = (uint8_t *)&m1->Media + flagCases[i].Field;
        *field = (uint8_t)!(*field);
        SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
        RunRejected(flagCases[i].Reason, 1U);
    }

    /* Invalid block sizes. */
    const uint32_t badBlockSizes[] = {0U, 256U, 777U, 8192U};
    for (size_t i = 0; i < sizeof(badBlockSizes) / sizeof(badBlockSizes[0]); ++i) {
        ResetAll();
        AddMember(512, 31, 1);
        m1 = AddMember(512, 31, 2);
        m1->Media.BlockSize = badBlockSizes[i];
        SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
        RunRejected(RAID0_REASON_MEMBER_BLOCK_SIZE, 1U);
    }

    /* Invalid IoAlign values: not a power of two, or above the block size. */
    const uint32_t badIoAlign[] = {3U, 1024U, 131072U};
    for (size_t i = 0; i < sizeof(badIoAlign) / sizeof(badIoAlign[0]); ++i) {
        ResetAll();
        AddMember(512, 31, 1);
        m1 = AddMember(512, 31, 2);
        m1->Media.IoAlign = badIoAlign[i];
        SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
        RunRejected(RAID0_REASON_MEMBER_IO_ALIGN, 1U);
    }

    /* Stripe larger than 4 MiB (2048 blocks * 4096 bytes = 8 MiB). */
    ResetAll();
    AddMember(4096, 7, 1);
    AddMember(4096, 7, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 2048, 2);
    RunRejected(RAID0_REASON_STRIPE_TOO_LARGE, 0U);

    /* Member smaller than one stripe. */
    ResetAll();
    AddMember(512, 6, 1);
    AddMember(512, 6, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    RunRejected(RAID0_REASON_MEMBER_CAPACITY, 0U);

    /* Overflowing member capacity. */
    ResetAll();
    SIM_MEMBER *m0 = AddMember(512, 31, 1);
    AddMember(512, 31, 2);
    m0->Media.LastBlock = UINT64_MAX;
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    RunRejected(RAID0_REASON_MEMBER_CAPACITY, 0U);

    /* Different LastBlock / BlockSize between members. */
    ResetAll();
    AddMember(512, 31, 1);
    AddMember(512, 30, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    RunRejected(RAID0_REASON_GEOMETRY_MISMATCH, 1U);

    ResetAll();
    AddMember(512, 31, 1);
    AddMember(1024, 31, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    RunRejected(RAID0_REASON_GEOMETRY_MISMATCH, 1U);

    /* 4Kn members with a partial trailing stripe: tail blocks stay untouched. */
    ResetAll();
    m0 = AddMember(4096, 8, 1);
    m1 = AddMember(4096, 8, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    EFI_BLOCK_IO_PROTOCOL *v = gSim.InstalledBlockIo;
    assert(v->Media->BlockSize == 4096U && v->Media->LastBlock == 15U);
    static _Alignas(64) uint8_t large[16 * 4096];
    static _Alignas(64) uint8_t largeRead[16 * 4096];
    for (size_t i = 0; i < sizeof(large); ++i) large[i] = (uint8_t)(i * 7U + 21U);
    assert(v->WriteBlocks(v, v->Media->MediaId, 0, sizeof(large), large) == EFI_SUCCESS);
    assert(memcmp(m0->Data, large, 8 * 4096) == 0);
    assert(memcmp(m1->Data, large + 8 * 4096, 8 * 4096) == 0);
    assert(m0->Data[8 * 4096] == 0xEE && m1->Data[8 * 4096] == 0xEE);
    assert(v->ReadBlocks(v, v->Media->MediaId, 0, sizeof(largeRead), largeRead) == EFI_SUCCESS);
    assert(memcmp(largeRead, large, sizeof(large)) == 0);
    assert(m0->OutOfBoundsCalls == 0 && m1->OutOfBoundsCalls == 0);
}

static void TestNvramBehavior(void)
{
    /* Low-level variable read error. */
    ResetAll();
    AddMember(512, 31, 1);
    AddMember(512, 31, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    gSim.RuntimeFailGet = 1;
    RunRejected(RAID0_REASON_CONFIG_READ, RAID0_STATUS_DETAIL_NONE);
    assert(gSim.AllocCalls == 0 && gSim.InstallCalls == 0);

    /* Wrong variable attributes (volatile decoy). */
    ResetAll();
    AddMember(512, 31, 1);
    AddMember(512, 31, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    gConfigVar.Attributes = 3U;
    RunRejected(RAID0_REASON_CONFIG_ATTRIBUTES, RAID0_STATUS_DETAIL_NONE);
    assert(gSim.AllocCalls == 1 && gSim.FreeCalls == 1 && gSim.OutstandingAllocs == 0);
    assert(gSim.GetVarSizeProbes == 1 && gSim.GetVarReads == 1);

    /* Oversized variable is rejected before allocating a pool buffer. */
    ResetAll();
    memset(&gConfigVar, 0, sizeof(gConfigVar));
    gConfigVar.Present = 1;
    gConfigVar.Attributes = RAID0_VARIABLE_ATTRIBUTES;
    gConfigVar.Size = RAID0_MAX_CONFIG_SIZE + 1U;
    RunRejected(RAID0_REASON_CONFIG_TOO_LARGE, RAID0_STATUS_DETAIL_NONE);
    assert(gSim.AllocCalls == 0);

    /* Second GetVariable fails: allocated buffer is released. */
    ResetAll();
    AddMember(512, 31, 1);
    AddMember(512, 31, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    gSim.FailDataGet = 1;
    RunRejected(RAID0_REASON_CONFIG_READ, RAID0_STATUS_DETAIL_NONE);
    assert(gSim.AllocCalls == 1 && gSim.FreeCalls == 1 && gSim.OutstandingAllocs == 0);

    /* Pool allocation failure is an entry error and still publishes status. */
    ResetAll();
    AddMember(512, 31, 1);
    AddMember(512, 31, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    gSim.FailAllocAtCall = 1;
    assert(Raid0Entry(NULL, &gSystem) == EFI_OUT_OF_RESOURCES);
    CheckRejected(RAID0_REASON_ALLOC_FAILED, RAID0_STATUS_DETAIL_NONE);
    assert(gSim.AllocCalls == 1 && gSim.InstallCalls == 0);

    /* Active status pin: geometry, CRC, MediaId and flush checkpoint fields. */
    ResetAll();
    SIM_MEMBER *m0 = AddMember(512, 31, 1);
    AddMember(512, 31, 2);
    m0->Media.IoAlign = 32U;
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    RAID0_CONFIG_VIEW view;
    memset(&view, 0, sizeof(view));
    assert(Raid0ParseConfig(gConfigVar.Data, gConfigVar.Size, &view) == RAID0_REASON_NONE);
    RAID0_STATUS status = ReadStatus();
    assert(status.State == RAID0_STATE_ACTIVE && status.Reason == RAID0_REASON_NONE);
    assert(status.Detail == RAID0_STATUS_DETAIL_NONE);
    assert(status.ConfigCrc32 == view.ConfigCrc32 && status.ConfigCrc32 != 0U);
    assert(status.Flags == RAID0_CONFIG_FLAG_ENABLED);
    assert(status.MediaId == view.ConfigCrc32);
    assert(status.StripeBlocks == 8U && status.BlockSize == 512U && status.IoAlign == 32U);
    assert(status.MemberCount == 2U && status.LastBlock == 63U && status.UsableBlocksPerMember == 32U);
    assert(status.FlushResult == 0U && status.FlushDetail == RAID0_STATUS_DETAIL_NONE);
    assert(gSim.SetVarCalls == 1 && gSim.GetVarSizeProbes == 1 && gSim.GetVarReads == 1);
}

static void TestEntryFailureCleanup(void)
{
    /* Handle installation failure closes the event, rolls back state and reports. */
    ResetAll();
    AddMember(512, 31, 1);
    AddMember(512, 31, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    gSim.FailInstall = 1;
    assert(Raid0Entry(NULL, &gSystem) == EFI_OUT_OF_RESOURCES);
    assert(gSim.InstallCalls == 1 && gSim.UninstallCalls == 0);
    assert(gSim.CreateEventCalls == 1 && gSim.CloseEventCalls == 1 && !gSim.ReadyEventActive);
    assert(gSim.InstalledHandle == NULL);
    CheckRejected(RAID0_REASON_INSTALL_FAILED, RAID0_STATUS_DETAIL_NONE);
    assert(gSim.OutstandingAllocs == 0);

    /* Event creation failure installs nothing and leaks nothing. */
    ResetAll();
    AddMember(512, 31, 1);
    AddMember(512, 31, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    gSim.FailCreateEvent = 1;
    assert(Raid0Entry(NULL, &gSystem) == EFI_OUT_OF_RESOURCES);
    assert(gSim.CreateEventCalls == 1 && gSim.CloseEventCalls == 0 && gSim.InstallCalls == 0);
    CheckRejected(RAID0_REASON_EVENT_FAILED, RAID0_STATUS_DETAIL_NONE);

    /* Missing mandatory arguments and services. */
    ResetAll();
    assert(Raid0Entry(NULL, NULL) == EFI_INVALID_PARAMETER);
    EFI_SYSTEM_TABLE broken = gSystem;
    broken.BootServices = NULL;
    assert(Raid0Entry(NULL, &broken) == EFI_INVALID_PARAMETER);
    broken = gSystem;
    broken.RuntimeServices = NULL;
    assert(Raid0Entry(NULL, &broken) == EFI_INVALID_PARAMETER);
    WireSystem();
    gRuntime.GetVariable = NULL;
    assert(Raid0Entry(NULL, &gSystem) == EFI_INVALID_PARAMETER);

#define MISSING_SERVICE(field) do { \
        ResetAll(); \
        AddMember(512, 31, 1); \
        AddMember(512, 31, 2); \
        SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2); \
        gBoot.field = NULL; \
        assert(Raid0Entry(NULL, &gSystem) == EFI_UNSUPPORTED); \
        CheckRejected(RAID0_REASON_SERVICES_UNSUPPORTED, RAID0_STATUS_DETAIL_NONE); \
        assert(gSim.InstallCalls == 0 && gSim.CreateEventCalls == 0); \
        assert(gSim.OutstandingAllocs == 0); \
    } while (0)

    MISSING_SERVICE(LocateHandleBuffer);
    MISSING_SERVICE(HandleProtocol);
    MISSING_SERVICE(InstallMultipleProtocolInterfaces);
    MISSING_SERVICE(UninstallMultipleProtocolInterfaces);
    MISSING_SERVICE(AllocatePool);
    MISSING_SERVICE(FreePool);
    MISSING_SERVICE(CreateEventEx);
    MISSING_SERVICE(CloseEvent);

#undef MISSING_SERVICE
}

static void TestRecursionGuard(void)
{
    ResetAll();
    SIM_MEMBER *m0 = AddMember(512, 31, 1);
    SIM_MEMBER *m1 = AddMember(512, 31, 2);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 2);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    EFI_BLOCK_IO_PROTOCOL *v = gSim.InstalledBlockIo;
    uint32_t mediaId = v->Media->MediaId;

    /* A second dispatch while active must not create another virtual handle. */
    assert(Raid0Entry(NULL, &gSystem) == RAID0_EFI_ALREADY_STARTED);
    assert(gSim.InstallCalls == 1 && gSim.CreateEventCalls == 1);

    _Alignas(64) uint8_t buffer[8 * 512];
    memset(buffer, 0x33, sizeof(buffer));

    /* Member calls that re-enter the virtual disk are denied by the busy guard. */
    m0->ReenterTarget = v;
    m0->ReenterKind = 1U;
    m0->ReenterAt = m0->ReadCalls + 1;
    gSim.ReenterStatus = EFI_SUCCESS;
    ClearLog();
    assert(v->ReadBlocks(v, mediaId, 0, sizeof(buffer), buffer) == EFI_SUCCESS);
    assert(gSim.ReenterStatus == RAID0_EFI_ACCESS_DENIED);
    assert(gSim.LogCount == 1 && gSim.Log[0].Kind == LOG_READ && gSim.Log[0].Member == 0);
    assert(m0->ReadCalls == 1 && m1->ReadCalls == 0);
    m0->ReenterKind = 0;

    m0->ReenterKind = 2U;
    m0->ReenterAt = m0->WriteCalls + 1;
    gSim.ReenterStatus = EFI_SUCCESS;
    ClearLog();
    assert(v->WriteBlocks(v, mediaId, 0, sizeof(buffer), buffer) == EFI_SUCCESS);
    assert(gSim.ReenterStatus == RAID0_EFI_ACCESS_DENIED);
    assert(gSim.LogCount == 2);
    assert(gSim.Log[0].Kind == LOG_WRITE && gSim.Log[0].Member == 0);
    assert(gSim.Log[1].Kind == LOG_FLUSH && gSim.Log[1].Member == 0);
    assert(m0->WriteCalls == 1 && m1->WriteCalls == 0 && m0->FlushCalls == 1);
    m0->ReenterKind = 0;

    m0->ReenterKind = 3U;
    m0->ReenterAt = m0->FlushCalls + 1;
    gSim.ReenterStatus = EFI_SUCCESS;
    ClearLog();
    assert(v->FlushBlocks(v) == EFI_SUCCESS);
    assert(gSim.ReenterStatus == RAID0_EFI_ACCESS_DENIED);
    assert(gSim.LogCount == 2);
    assert(m0->FlushCalls == 2 && m1->FlushCalls == 1);
    m0->ReenterKind = 0;

    m0->ReenterKind = 4U;
    m0->ReenterAt = m0->ResetCalls + 1;
    gSim.ReenterStatus = EFI_SUCCESS;
    ClearLog();
    assert(v->Reset(v, 0) == EFI_SUCCESS);
    assert(gSim.ReenterStatus == RAID0_EFI_ACCESS_DENIED);
    assert(gSim.LogCount == 2 && m0->ResetCalls == 1 && m1->ResetCalls == 1);
    m0->ReenterKind = 0;
    m0->ReenterTarget = NULL;

    /* A handle that exposes this driver's own BlockIo instance is never accepted as a member. */
    ResetAll();
    AddMember(512, 31, 1);
    uint8_t secondPath[24];
    MakePath(secondPath, 2);
    AddHandle(&mArray.Instance, secondPath);
    uint8_t tags[2] = {1, 2};
    SetConfigTags(RAID0_CONFIG_FLAG_ENABLED, 8, 2, tags);
    RunRejected(RAID0_REASON_MEMBER_NOT_FOUND, 1U);
}

static void TestS3ResumePersistence(void)
{
    static _Alignas(64) uint8_t original[96 * 512];
    static _Alignas(64) uint8_t readback[96 * 512];

    ResetAll();
    AddMember(512, 37, 1);
    AddMember(512, 37, 2);
    AddMember(512, 37, 3);
    SetConfigDefault(RAID0_CONFIG_FLAG_ENABLED, 8, 3);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    EFI_BLOCK_IO_PROTOCOL *v = gSim.InstalledBlockIo;
    uint32_t mediaId = v->Media->MediaId;
    uint64_t lastBlock = v->Media->LastBlock;
    RAID0_STATUS activeStatus = ReadStatus();
    assert(lastBlock == 95U && activeStatus.LastBlock == 95U);
    assert(mArray.UsableBlocksPerMember == 32U);

    for (size_t i = 0; i < sizeof(original); ++i) original[i] = (uint8_t)(i * 41U + 23U);
    ClearLog();
    assert(v->WriteBlocks(v, mediaId, 0, sizeof(original), original) == EFI_SUCCESS);
    /* Write-through: all 12 slice writes precede the three member flushes. */
    assert(gSim.LogCount == 15);
    for (uint32_t i = 0; i < 12U; ++i) assert(gSim.Log[i].Kind == LOG_WRITE);
    for (uint32_t i = 0; i < 12U; ++i) assert(gSim.Log[i].Member == (i % 3U));
    assert(gSim.Log[12].Kind == LOG_FLUSH && gSim.Log[12].Member == 0);
    assert(gSim.Log[13].Kind == LOG_FLUSH && gSim.Log[13].Member == 1);
    assert(gSim.Log[14].Kind == LOG_FLUSH && gSim.Log[14].Member == 2);
    for (int i = 0; i < 3; ++i) assert(gMembers[i]->FlushCalls == 1);

    /* ReadyToBoot checkpoint flushes every member again and records success. */
    ClearLog();
    FireReadyToBoot();
    assert(gSim.LogCount == 3);
    assert(gSim.Log[0].Kind == LOG_FLUSH && gSim.Log[0].Member == 0);
    assert(gSim.Log[1].Kind == LOG_FLUSH && gSim.Log[1].Member == 1);
    assert(gSim.Log[2].Kind == LOG_FLUSH && gSim.Log[2].Member == 2);
    for (int i = 0; i < 3; ++i) assert(gMembers[i]->FlushCalls == 2);
    RAID0_STATUS checkpoint = ReadStatus();
    assert(checkpoint.State == RAID0_STATE_ACTIVE && checkpoint.Reason == RAID0_REASON_NONE);
    assert(checkpoint.FlushResult == 0U && checkpoint.FlushDetail == RAID0_STATUS_DETAIL_NONE);
    assert(checkpoint.MediaId == mediaId && checkpoint.ConfigCrc32 == activeStatus.ConfigCrc32);
    assert(checkpoint.LastBlock == lastBlock && checkpoint.MemberCount == 3U);

    /* Sleep/resume: RAM state is gone, NVRAM and member data survive, handle order changes. */
    SimulateSleepResume();
    for (int i = 0; i < SIM_MAX_HANDLES; ++i) {
        for (int j = i + 1; j < SIM_MAX_HANDLES; ++j) {
            if (gHandles[i].Used && gHandles[j].Used &&
                gHandles[i].BlockIo == &gMembers[0]->BlockIo && gHandles[j].BlockIo == &gMembers[2]->BlockIo) {
                SIM_HANDLE swap = gHandles[i];
                gHandles[i].BlockIo = gHandles[j].BlockIo;
                gHandles[i].DevicePath = gHandles[j].DevicePath;
                gHandles[j].BlockIo = swap.BlockIo;
                gHandles[j].DevicePath = swap.DevicePath;
            }
        }
    }
    for (int i = 0; i < 3; ++i) gMembers[i]->Handle = FindHandleForBlockIo(&gMembers[i]->BlockIo);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    assert(mArray.Active && gSim.InstalledHandle != NULL && gSim.OutstandingAllocs == 0);
    v = gSim.InstalledBlockIo;
    assert(v->Media->MediaId == mediaId && v->Media->LastBlock == lastBlock);
    memset(readback, 0, sizeof(readback));
    assert(v->ReadBlocks(v, v->Media->MediaId, 0, sizeof(readback), readback) == EFI_SUCCESS);
    assert(memcmp(readback, original, sizeof(original)) == 0);
    /* Config order, not handle enumeration order, defines member 0..2. */
    assert(memcmp(gMembers[0]->Data, original, 8 * 512) == 0);
    assert(memcmp(gMembers[2]->Data, original + 16 * 512, 8 * 512) == 0);
    assert(ReadStatus().State == RAID0_STATE_ACTIVE);

    /* ReadyToBoot flush failure is recorded with the failing member index. */
    gMembers[1]->FailFlushAt = gMembers[1]->FlushCalls + 1;
    gMembers[1]->FailStatus = EFI_DEVICE_ERROR;
    FireReadyToBoot();
    RAID0_STATUS failed = ReadStatus();
    assert(failed.State == RAID0_STATE_ACTIVE && failed.FlushResult == 1U && failed.FlushDetail == 1U);
    assert(gMembers[0]->FlushCalls == 1 && gMembers[1]->FlushCalls == 1 && gMembers[2]->FlushCalls == 1);
    gMembers[1]->FailFlushAt = 0;
    gMembers[1]->FailStatus = EFI_SUCCESS;

    /* Resume with a missing member fails closed without touching member data. */
    SimulateSleepResume();
    EFI_HANDLE missingHandle = FindHandleForBlockIo(&gMembers[2]->BlockIo);
    assert(missingHandle != NULL);
    RemoveHandle(missingHandle);
    gMembers[2]->Handle = NULL;
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    CheckRejected(RAID0_REASON_MEMBER_NOT_FOUND, 2U);
    for (int i = 0; i < 3; ++i) assert(gMembers[i]->WriteCalls == 0 && gMembers[i]->ReadCalls == 0);
    gMembers[2]->Handle = AddHandle(&gMembers[2]->BlockIo, gMembers[2]->DevicePath);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    v = gSim.InstalledBlockIo;
    assert(v->Media->MediaId == mediaId);
    memset(readback, 0, sizeof(readback));
    assert(v->ReadBlocks(v, v->Media->MediaId, 0, sizeof(readback), readback) == EFI_SUCCESS);
    assert(memcmp(readback, original, sizeof(original)) == 0);

    /* Resume with changed member geometry fails closed. */
    SimulateSleepResume();
    gMembers[1]->Media.LastBlock = 36;
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    CheckRejected(RAID0_REASON_GEOMETRY_MISMATCH, 1U);
    gMembers[1]->Media.LastBlock = 37;
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);

    /* Clearing NVRAM (CMOS reset) disables the array without writing status. */
    SimulateSleepResume();
    memset(&gConfigVar, 0, sizeof(gConfigVar));
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    assert(!mArray.Active && gSim.InstalledHandle == NULL);
    assert(gSim.SetVarCalls == 0 && gSim.InstallCalls == 0);
    for (int i = 0; i < 3; ++i) assert(gMembers[i]->WriteCalls == 0);

    /* Disabling the array through config preserves data and reports Disabled. */
    SetConfigDefault(0U, 8, 3);
    assert(Raid0Entry(NULL, &gSystem) == EFI_SUCCESS);
    assert(!mArray.Active && gSim.InstalledHandle == NULL);
    assert(ReadStatus().State == RAID0_STATE_DISABLED);
    for (int i = 0; i < 3; ++i) assert(gMembers[i]->WriteCalls == 0);
}

int main(void)
{
#ifdef _WIN32
    _set_abort_behavior(0, _WRITE_ABORT_MSG | _CALL_REPORTFAULT);
#endif
    TestCrcAndDevicePathValidation();
    TestFixedWireVectors();
    TestParserRejections();
    TestNoConfigDisabledAndSelfReference();
    TestTwoMemberStriping();
    TestThreeMembersAndTailBlocks();
    TestTransferValidationAndAlignment();
    TestWriteThroughAndErrors();
    TestReadOnlyMode();
    TestGeometryRejections();
    TestNvramBehavior();
    TestEntryFailureCleanup();
    TestRecursionGuard();
    TestS3ResumePersistence();
    ResetAll();
    printf("Raid0Dxe native tests: PASS\n");
    return 0;
}
