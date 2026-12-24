#ifndef AMI_CPU_S3_H
#define AMI_CPU_S3_H

/* AMI CPU S3 ABI. The installer selects this build only for matched native modules. */
enum {
    AllocateMaxAddress = 1, AllocateAddress = 2, BootServicesData = 4, RuntimeServicesData = 6,
    AcpiNvs = 10, PageSize = 4096,
    MaxThreads = MAX_SOCKETS * MAX_CORES * 2, NoRecord = UINT16_MAX
};

typedef struct {
    uint32_t Type, Index;
    uint8_t Bit, Width, Reserved[6];
    uint64_t Value;
} S3_MSR_ENTRY;

typedef struct {
    uint32_t Length, BeforeReset, AllocatedSize, ApicId;
    S3_MSR_ENTRY *Entries;
} S3_REGISTER_TABLE;

typedef struct {
    uint8_t Reserved[0x2C];
    uint32_t CpuCount;
    uint64_t MtrrTable;
    S3_REGISTER_TABLE *PreSmm;
    S3_REGISTER_TABLE *PostSmm;
} S3_CPU_DATA;

typedef struct {
    void *BeforeGet64[4];
    uint64_t (EFIAPI *Get64)(size_t);
    void *BeforeGetSize[2];
    size_t (EFIAPI *GetSize)(size_t);
    void *BeforeGetNextToken[21];
    EFI_STATUS (EFIAPI *GetNextToken)(const EFI_GUID *, size_t *);
} AMI_PCD_PROTOCOL;

_Static_assert(offsetof(AMI_PCD_PROTOCOL, GetSize) == 0x38 &&
               offsetof(AMI_PCD_PROTOCOL, GetNextToken) == 0xE8, "Native DXE PCD protocol ABI");

typedef struct {
    uint16_t Triplet, Selector, SelectorCount;
    uint8_t Socket;
} S3_RATIO_RECORDS;

typedef struct {
    S3_REGISTER_TABLE *Tables;
    size_t Count, Owners[MAX_SOCKETS];
    uint64_t NewPages[MAX_SOCKETS];
    uint8_t NeedsPage[MAX_SOCKETS];
    uint8_t AppendRapl[MAX_SOCKETS];
    S3_RATIO_RECORDS Records[MaxThreads];
} S3_RESUME_PLAN;

typedef struct {
    void *Data;
    size_t Size, Stride;
} S3_MEMORY_MAP;

typedef enum {
    S3Waiting, S3Event, S3Topology, S3Pcd, S3Map, S3DataRange, S3CpuCount,
    S3TableRange, S3Apic, S3RowFormat, S3Capacity, S3Allocation, S3SocketSetup,
    S3Validated, S3Ambiguous, S3Configured, S3Variable
} S3_STATUS;

_Static_assert(offsetof(S3_CPU_DATA, PostSmm) == 0x40, "AMI ACPI CPU data ABI");
_Static_assert(sizeof(S3_REGISTER_TABLE) == 24, "AMI register table ABI");
_Static_assert(sizeof(S3_MSR_ENTRY) == 24 && offsetof(S3_MSR_ENTRY, Value) == 16, "AMI MSR record ABI");

static const EFI_GUID mEndOfDxeGuid = {0x02CE967A, 0xDD7E, 0x4FFC, {0x9E, 0xE7, 0x81, 0x0C, 0xF0, 0x47, 0x08, 0x80}};
static const EFI_GUID mPcdGuid = {0x11B34006, 0xD85B, 0x4D0A, {0xA2, 0x90, 0xD5, 0xA5, 0x71, 0x31, 0x0E, 0xF7}};
static TOPOLOGY mS3Topology;
static S3_STATUS mS3Status;
static int mS3DiagArmed;
typedef struct { uint32_t Count, Reserved; S3_MSR_ENTRY Rows[32];
    uint32_t SetupMode, SetupSa, ProfileSa[MAX_SOCKETS]; } S3_TABLE_DUMP;
static S3_TABLE_DUMP mS3TableDump;

static int ReadMemoryMap(EFI_BOOT_SERVICES *boot, S3_MEMORY_MAP *map)
{
    size_t key, capacity = 0;
    uint32_t version;
    if (boot->GetMemoryMap == NULL || boot->AllocatePool == NULL || boot->FreePool == NULL ||
        boot->GetMemoryMap(&capacity, NULL, &key, &map->Stride, &version) != EFI_BUFFER_TOO_SMALL ||
        capacity == 0 || capacity > 1024 * 1024) return 0;

    capacity += 4096; /* Allocation may add descriptors. */
    if (boot->AllocatePool(BootServicesData, capacity, &map->Data) != EFI_SUCCESS || map->Data == NULL) return 0;
    map->Size = capacity;
    return boot->GetMemoryMap(&map->Size, map->Data, &key, &map->Stride, &version) == EFI_SUCCESS &&
        version == 1 && map->Stride >= sizeof(EFI_MEMORY_DESCRIPTOR) && map->Stride % 8 == 0 &&
        map->Size <= capacity && map->Size % map->Stride == 0;
}

static int IsNvsRange(const S3_MEMORY_MAP *map, const void *address, size_t length)
{
    uint64_t start = (uintptr_t)address;
    if (start == 0 || start % 8 != 0 || length == 0 || start >= (UINT64_C(1) << 32) ||
        length > (UINT64_C(1) << 32) - start) return 0;

    for (size_t offset = 0; offset < map->Size; offset += map->Stride) {
        const EFI_MEMORY_DESCRIPTOR *entry = (const void *)((const uint8_t *)map->Data + offset);
        if (entry->Type != AcpiNvs || start < entry->PhysicalStart || entry->NumberOfPages > (UINT64_MAX >> 12)) continue;
        uint64_t displacement = start - entry->PhysicalStart;
        uint64_t bytes = entry->NumberOfPages << 12;
        if (displacement < bytes && length <= bytes - displacement) return 1;
    }
    return 0;
}

static int Overlap(uintptr_t first, size_t firstSize, uintptr_t second, size_t secondSize)
{
    if (firstSize == 0 || secondSize == 0) return 0;
    return first <= second ? second - first < firstSize : first - second < secondSize;
}

static int InspectS3Table(const S3_REGISTER_TABLE *table, S3_RATIO_RECORDS *records)
{
    const S3_MSR_ENTRY *entry = table->Entries;
    for (size_t row = 0; row < table->Length; ++row) {
        if (entry[row].Type != 0 || entry[row].Index < MSR_TURBO_RATIO_LIMIT ||
            entry[row].Index > MSR_TURBO_RATIO_LIMIT + 2) continue;
        if (row < table->BeforeReset || entry[row].Bit != 0 || entry[row].Width != 64) return 0;

        if (entry[row].Index == MSR_TURBO_RATIO_LIMIT + 2) {
            /* A shared PpmInitialize context can append a run to one CPU's table. */
            if ((entry[row].Value & USE_RATIO_OVERRIDE) == 0) return 0;
            if (records->SelectorCount == 0) records->Selector = (uint16_t)row;
            if (row != (size_t)records->Selector + records->SelectorCount) return 0;
            ++records->SelectorCount;
            continue;
        }
        if (entry[row].Index != MSR_TURBO_RATIO_LIMIT || records->Triplet != NoRecord ||
            records->Selector != NoRecord || table->Length - row < 3) return 0;
        for (size_t n = 1; n < 3; ++n) {
            if (entry[row + n].Type != 0 || entry[row + n].Index != MSR_TURBO_RATIO_LIMIT + n ||
                entry[row + n].Bit != 0 || entry[row + n].Width != 64) return 0;
        }
        records->Triplet = (uint16_t)row;
        row += 2;
    }
    return 1;
}

/* Existing package-limit writes may run on any sibling. A later row in the same
   table wins, so keep our row when the platform row carries a different value;
   skip it only when the platform already restores the exact value. */
static int CheckRaplRows(const S3_REGISTER_TABLE *table, uint64_t limit, uint8_t *append)
{
    if (limit == 0 || (limit & MSR_LOCK) != 0) {
        *append = 0;
        return 1;
    }
    for (size_t i = 0; i < table->Length; ++i) {
        const S3_MSR_ENTRY *row = &table->Entries[i];
        if (row->Type != 0 || row->Index != MSR_PACKAGE_POWER_LIMIT) continue;
        /* Pre-SMM rows run on the BSP only; our post-SMM row supplements them. */
        if (i < table->BeforeReset) continue;
        if (row->Value == limit) *append = 0;
        break;
    }
    return 1;
}

static S3_STATUS FindS3Records(EFI_MP_SERVICES *mp, const TOPOLOGY *topology, const S3_MEMORY_MAP *map,
                               S3_CPU_DATA *data, S3_RESUME_PLAN *plan)
{
    size_t total, enabled;
    if (!IsNvsRange(map, data, sizeof(*data))) return S3DataRange;
    if (mp->GetNumberOfProcessors(mp, &total, &enabled) != EFI_SUCCESS ||
        data->CpuCount != total || total != enabled || total == 0 || total > MaxThreads) return S3CpuCount;

    const S3_REGISTER_TABLE *preTables = data->PreSmm;
    S3_REGISTER_TABLE *tables = data->PostSmm;
    size_t tableBytes = total * sizeof(*tables);
    if (!IsNvsRange(map, tables, tableBytes) || !IsNvsRange(map, preTables, tableBytes) ||
        Overlap((uintptr_t)tables, tableBytes, (uintptr_t)preTables, tableBytes) ||
        Overlap((uintptr_t)tables, tableBytes, (uintptr_t)data, sizeof(*data))) return S3TableRange;

    /* Post-SMM length and entry edits must leave the pre-SMM entries intact. */
    for (size_t i = 0; i < total; ++i) {
        const S3_REGISTER_TABLE *pre = &preTables[i];
        if (Overlap((uintptr_t)tables, tableBytes, (uintptr_t)pre->Entries, pre->AllocatedSize) ||
            pre->Length > pre->AllocatedSize / sizeof(*pre->Entries) ||
            (pre->Length && (pre->AllocatedSize > 64 * 1024 ||
                !IsNvsRange(map, pre->Entries, pre->AllocatedSize)))) return S3TableRange;
        /* A pre-SMM 0x610 row is the platform's BSP restore; our post-SMM row
           is appended on top of it (a lock there would be seen by the readback). */
    }

    uint16_t matched[MaxThreads];
    uint8_t ratioRows[MAX_SOCKETS] = {0};
    uint8_t fallbackNeedsPage[MAX_SOCKETS] = {0};
    size_t fallback[MAX_SOCKETS];
    for (size_t slot = 0; slot < topology->Count; ++slot) {
        plan->Owners[slot] = total;
        plan->NewPages[slot] = 0;
        plan->NeedsPage[slot] = 0;
        uint64_t limit = topology->Sockets[slot].RaplLimit;
        plan->AppendRapl[slot] = limit != 0 && (limit & MSR_LOCK) == 0;
        fallback[slot] = total;
    }
    for (size_t i = 0; i < total; ++i) matched[i] = NoRecord;
    for (size_t i = 0; i < total; ++i) {
        EFI_PROCESSOR_INFORMATION info;
        if (mp->GetProcessorInfo(mp, i, &info) != EFI_SUCCESS) return S3Apic;

        size_t index = 0;
        while (index < total && tables[index].ApicId != info.ProcessorId) ++index;
        if (index == total || matched[index] != NoRecord) return S3Apic;
        matched[index] = (uint16_t)i;
        size_t slot = 0;
        while (slot < topology->Count && topology->Sockets[slot].Package != info.Package) ++slot;
        if (slot == topology->Count) return S3Apic;

        S3_REGISTER_TABLE *table = &tables[index];
        const S3_MSR_ENTRY *entry = table->Entries;
        size_t capacity = table->AllocatedSize / sizeof(*entry);
        S3_RATIO_RECORDS *records = &plan->Records[index];
        *records = (S3_RATIO_RECORDS){NoRecord, NoRecord, 0, (uint8_t)slot};
        if (table->BeforeReset > table->Length || table->Length > capacity) return S3TableRange;
        if (table->AllocatedSize == 0 && entry != NULL) return S3TableRange;
        if (table->AllocatedSize != 0 && (table->AllocatedSize > 64 * 1024 ||
            !IsNvsRange(map, entry, table->AllocatedSize) ||
            Overlap((uintptr_t)entry, table->AllocatedSize, (uintptr_t)tables, tableBytes) ||
            Overlap((uintptr_t)entry, table->AllocatedSize, (uintptr_t)preTables, tableBytes) ||
            Overlap((uintptr_t)entry, table->AllocatedSize, (uintptr_t)data, sizeof(*data)))) return S3TableRange;

        for (size_t other = 0; other < total; ++other) {
            if (Overlap((uintptr_t)entry, table->AllocatedSize,
                (uintptr_t)preTables[other].Entries, preTables[other].AllocatedSize)) return S3TableRange;
            if (other != index && Overlap((uintptr_t)entry, table->AllocatedSize,
                (uintptr_t)tables[other].Entries, tables[other].AllocatedSize)) return S3TableRange;
        }

        if (!InspectS3Table(table, records) ||
            !CheckRaplRows(table, topology->Sockets[slot].RaplLimit, &plan->AppendRapl[slot])) return S3RowFormat;
    }

    /* Finish counting native rows on all siblings before selecting an owner.
       Reserve one ring row even if the apply-time ceiling later reads zero. */
    for (size_t index = 0; index < total; ++index) {
        size_t i = matched[index];
        const S3_RATIO_RECORDS *records = &plan->Records[index];
        const S3_REGISTER_TABLE *table = &tables[index];
        const S3_MSR_ENTRY *entry = table->Entries;
        size_t capacity = table->AllocatedSize / sizeof(*entry);
        size_t slot = records->Socket;
        const SOCKET *socket = &topology->Sockets[slot];
        /* Selector, the optional rows, and the final OC Lock row. */
        size_t powerRows = 2 + plan->AppendRapl[slot] + (socket->UvSaRequested != 0);
        for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) powerRows += socket->UvRequested[d] != 0;
        int hasTriplet = records->Triplet != NoRecord;
        size_t selectors = records->SelectorCount;
        size_t freeRows = capacity - table->Length;
        size_t sequenceLength = powerRows + 3 + (size_t)(hasTriplet || socket->CoreCount > 8);
        if (!hasTriplet && selectors == 0) {
            int needsPage = freeRows < sequenceLength;
            if (needsPage && table->Length + sequenceLength > PageSize / sizeof(*entry)) continue;
            size_t other = fallback[slot];
            if (other == total || needsPage < fallbackNeedsPage[slot] ||
                (needsPage == fallbackNeedsPage[slot] &&
                 ((entry != NULL && tables[other].Entries == NULL) ||
                  ((entry == NULL) == (tables[other].Entries == NULL) && i == socket->Processor)))) {
                fallback[slot] = index;
                fallbackNeedsPage[slot] = (uint8_t)needsPage;
            }
            continue;
        }
        ratioRows[slot] = 1;
        size_t finalRows = table->Length - selectors - (hasTriplet ? 3 : 0) + sequenceLength;
        int needsPage = finalRows > capacity;
        if (needsPage && finalRows > PageSize / sizeof(*entry)) continue;

        size_t owner = plan->Owners[slot];
        if (owner == total || needsPage < plan->NeedsPage[slot] ||
            (needsPage == plan->NeedsPage[slot] &&
             ((hasTriplet && plan->Records[owner].Triplet == NoRecord) ||
              (hasTriplet == (plan->Records[owner].Triplet != NoRecord) && i == socket->Processor)))) {
            plan->Owners[slot] = index;
            plan->NeedsPage[slot] = (uint8_t)needsPage;
        }
    }
    for (size_t slot = 0; slot < topology->Count; ++slot) {
        if (plan->Owners[slot] != total) continue;
        if (ratioRows[slot]) return S3Capacity;
        /* Matched native ABI: a socket need not have emitted ratio rows yet. */
        if (fallback[slot] == total) return S3Capacity;
        plan->Owners[slot] = fallback[slot];
        plan->NeedsPage[slot] = fallbackNeedsPage[slot];
    }
    plan->Tables = tables;
    plan->Count = total;
    return S3Validated;
}

static void DeleteS3Records(S3_REGISTER_TABLE *table, size_t first, size_t count)
{
    table->Length -= (uint32_t)count;
    for (size_t i = first; i < table->Length; ++i) table->Entries[i] = table->Entries[i + count];
}

static int ReserveS3Pages(EFI_BOOT_SERVICES *boot, const TOPOLOGY *topology, S3_RESUME_PLAN *plan)
{
    for (size_t slot = 0; slot < topology->Count; ++slot) {
        if (!plan->NeedsPage[slot]) continue;
        uint64_t address = UINT32_MAX;
        if (boot->AllocatePages == NULL || boot->FreePages == NULL ||
            boot->AllocatePages(AllocateMaxAddress, AcpiNvs, 1, &address) != EFI_SUCCESS) return 0;
        plan->NewPages[slot] = address;
        if (address < PageSize || address % PageSize != 0 || address > UINT32_MAX - (PageSize - 1)) return 0;
    }
    return 1;
}

static void UpdateS3Records(const TOPOLOGY *topology, const S3_RESUME_PLAN *plan)
{
    mS3TableDump.Count = 0;
    /* Native tables repeat package-scoped writes on sibling threads. Use one replay sequence per package. */
    for (size_t i = 0; i < plan->Count; ++i) {
        S3_REGISTER_TABLE *table = &plan->Tables[i];
        const S3_RATIO_RECORDS *records = &plan->Records[i];
        const SOCKET *socket = &topology->Sockets[records->Socket];
        /* The BSP-only rows replay before the SMM mailbox restore. A lock there
           would block our own mailbox writes, so OC Lock is restored at the end. */
        for (size_t early = 0; table->Entries != NULL && early < table->BeforeReset; ++early)
            if (table->Entries[early].Type == 0 && table->Entries[early].Index == MSR_FLEX_RATIO)
                table->Entries[early].Value &= ~OC_LOCK;
        /* Every sibling table is replayed too, and any row left at the platform
           default would win after ours. Carry the boot limit in all of them. */
        if (socket->RaplLimit != 0 && (socket->RaplLimit & MSR_LOCK) == 0 && table->Entries != NULL) {
            for (size_t rapl = 0; rapl < table->Length; ++rapl) {
                S3_MSR_ENTRY *item = &table->Entries[rapl];
                if (item->Type != 0 || item->Index != MSR_PACKAGE_POWER_LIMIT || rapl < table->BeforeReset) continue;
                item->Value = (item->Value & ~(POWER_PL1_MASK | POWER_PL2_MASK | POWER_TAU_MASK)) |
                    (socket->RaplLimit & (POWER_PL1_MASK | POWER_PL2_MASK | POWER_TAU_MASK));
            }
        }
        /* The platform also owns rows for 0x1FC and 0xA01; carry our changed bits
           into every one of them, otherwise its default wins after the replay. */
        if (socket->C1eChanged && table->Entries != NULL) {
            uint64_t mask = socket->C1ePrevious ^ socket->C1eTarget;
            for (size_t row = 0; row < table->Length; ++row) {
                S3_MSR_ENTRY *item = &table->Entries[row];
                if (item->Type != 0 || item->Index != MSR_POWER_CTL || row < table->BeforeReset) continue;
                item->Value = (item->Value & ~mask) | (socket->C1eTarget & mask);
            }
        }
        if (socket->PmA01Changed && table->Entries != NULL) {
            uint64_t mask = socket->PmA01Previous ^ socket->PmA01Target;
            for (size_t row = 0; row < table->Length; ++row) {
                S3_MSR_ENTRY *item = &table->Entries[row];
                if (item->Type != 0 || item->Index != MSR_EPB_CONTROL || row < table->BeforeReset) continue;
                item->Value = (item->Value & ~mask) | (socket->PmA01Target & mask);
            }
        }
        if (plan->Owners[records->Socket] != i) {
            if (records->SelectorCount != 0) DeleteS3Records(table, records->Selector, records->SelectorCount);
            if (records->Triplet != NoRecord) DeleteS3Records(table, records->Triplet, 3);
            continue;
        }

        uint64_t address = plan->NewPages[records->Socket];
        if (address != 0) {
            volatile uint64_t *buffer = (void *)(uintptr_t)address;
            /* The native snapshot copies the entire allocation. */
            for (size_t word = 0; word < PageSize / sizeof(*buffer); ++word) buffer[word] = 0;
            S3_MSR_ENTRY *expanded = (void *)(uintptr_t)address;
            for (size_t row = 0; row < table->Length; ++row) expanded[row] = table->Entries[row];
            table->Entries = expanded;
            table->AllocatedSize = PageSize;
        }
        S3_MSR_ENTRY *entry = table->Entries;
        int hasTriplet = records->Triplet != NoRecord;
        size_t row = table->Length;
        size_t nativeCount = 0;
        if (hasTriplet) {
            row = records->Triplet;
            nativeCount = 3;
        } else if (records->SelectorCount != 0) {
            row = records->Selector;
            nativeCount = 1;
        }
        size_t selectorOffset = hasTriplet || socket->CoreCount > 8 ? 3 : 2;
        size_t extra = selectorOffset + 1 - nativeCount;
        S3_MSR_ENTRY selector = {.Index = MSR_TURBO_RATIO_LIMIT + 2, .Width = 64};
        if (nativeCount != 0) selector = entry[row + nativeCount - 1];
        if (records->SelectorCount > (size_t)!hasTriplet) {
            size_t retained = (size_t)!hasTriplet;
            DeleteS3Records(table, records->Selector + retained, records->SelectorCount - retained);
        }

        /* Keep the original position and ordering of unrelated native entries. */
        for (size_t next = table->Length; next > row; --next) entry[next + extra - 1] = entry[next - 1];
        entry[row] = selector;
        entry[row].Value = socket->Previous[2] & ~USE_RATIO_OVERRIDE;
        if (!hasTriplet) {
            entry[row + 1] = (S3_MSR_ENTRY){.Index = MSR_TURBO_RATIO_LIMIT, .Width = 64};
            if (socket->CoreCount > 8) {
                entry[row + 2] = (S3_MSR_ENTRY){.Index = MSR_TURBO_RATIO_LIMIT + 1, .Width = 64};
            }
        }
        entry[row + 1].Value = socket->Target[0];
        if (socket->CoreCount > 8) entry[row + 2].Value = socket->Target[1];
        entry[row + selectorOffset] = selector;
        entry[row + selectorOffset].Value = socket->Target[2];
        table->Length += (uint32_t)extra;

        /* Ring lock: min = max, clamped at boot; the platform resets it on S3. */
        if (socket->UvUncoreChanged) {
            entry[table->Length++] = (S3_MSR_ENTRY){.Index = MSR_UNCORE_RATIO_LIMIT, .Width = 64,
                .Value = socket->UvUncoreTarget};
        }
        int hasRapl = 0;
        for (size_t rapl = 0; rapl < table->Length; ++rapl)
            if (table->Entries[rapl].Type == 0 && table->Entries[rapl].Index == MSR_PACKAGE_POWER_LIMIT) hasRapl = 1;
        if (plan->AppendRapl[records->Socket] && !hasRapl) {
            entry[table->Length++] = (S3_MSR_ENTRY){.Index = MSR_PACKAGE_POWER_LIMIT, .Width = 64,
                .Value = socket->RaplLimit};
        }
        /* IccMax: appended only when the owner table still has room. */
        if (socket->IccChanged && table->Length < table->AllocatedSize / sizeof(S3_MSR_ENTRY)) {
            entry[table->Length++] = (S3_MSR_ENTRY){.Index = MSR_PKG_CURRENT_LIMIT, .Width = 64,
                .Value = socket->IccTarget};
        }
        /* C1E: same capacity rule as IccMax. */
        if (socket->C1eChanged && table->Length < table->AllocatedSize / sizeof(S3_MSR_ENTRY)) {
            entry[table->Length++] = (S3_MSR_ENTRY){.Index = MSR_POWER_CTL, .Width = 64,
                .Value = socket->C1eTarget};
        }
        /* Energy Performance Bias and workload hint: same capacity rule. */
        if (socket->PmA01Changed && table->Length < table->AllocatedSize / sizeof(S3_MSR_ENTRY)) {
            entry[table->Length++] = (S3_MSR_ENTRY){.Index = MSR_EPB_CONTROL, .Width = 64,
                .Value = socket->PmA01Target};
        }
        if (socket->PmEpbChanged && table->Length < table->AllocatedSize / sizeof(S3_MSR_ENTRY)) {
            entry[table->Length++] = (S3_MSR_ENTRY){.Index = MSR_EPB, .Width = 64,
                .Value = (uint64_t)(mSetupBoot.Epb - 1)};
        }
        /* SA offset: replay the mailbox write the PCU rejects from a later context. */
        if (socket->UvSaRequested != 0) {
            uint32_t target = (socket->UvSaPrevious & ~UV_MASK) | UvEncode(socket->UvSaRequested);
            entry[table->Length++] = (S3_MSR_ENTRY){.Index = MSR_OC_MAILBOX, .Width = 64,
                .Value = MAILBOX_BUSY | (UINT64_C(3) << 40) | (UINT64_C(0x11) << 32) | target};
        }
        /* Core/Cache by the same SMM replay, so every CPU gets them, not only the BSP. */
        for (size_t d = 0; d < UV_DOMAIN_COUNT; ++d) {
            if (!socket->UvRequested[d]) continue;
            uint32_t target = (socket->UvPrevious[d] & ~UV_MASK) | UvEncode(socket->UvRequested[d]);
            entry[table->Length++] = (S3_MSR_ENTRY){.Index = MSR_OC_MAILBOX, .Width = 64,
                .Value = MAILBOX_BUSY | ((uint64_t)mUvDomains[d] << 40) | (UINT64_C(0x11) << 32) | target};
        }
        /* OC Lock last, after every mailbox and ratio row of this package, so it
           cannot block our own restore. 0x194 is package-scoped and only the
           owner table carries our rows, so one row per package locks all CPUs of
           that package on resume (the PEIM itself runs on the BSP only). */
        uint64_t flex = OC_LOCK;
        for (size_t scan = 0; scan < table->Length; ++scan) {
            if (table->Entries[scan].Type == 0 && table->Entries[scan].Index == MSR_FLEX_RATIO) {
                flex = table->Entries[scan].Value | OC_LOCK;
                break;
            }
        }
        entry[table->Length++] = (S3_MSR_ENTRY){.Index = MSR_FLEX_RATIO, .Width = 64, .Value = flex};
    }

    /* Record every mailbox row the platform replays, for after-wake analysis. */
    for (size_t i = 0; i < plan->Count; ++i) {
        const S3_REGISTER_TABLE *table = &plan->Tables[i];
        for (size_t row = 0; row < table->Length && mS3TableDump.Count < 32; ++row) {
            if (table->Entries[row].Index != MSR_OC_MAILBOX &&
                table->Entries[row].Index != MSR_UNCORE_RATIO_LIMIT &&
                table->Entries[row].Index != MSR_PACKAGE_POWER_LIMIT) continue;
            mS3TableDump.Rows[mS3TableDump.Count++] = table->Entries[row];
        }
    }
}

static void PrepareS3(EFI_EVENT event, EFI_SYSTEM_TABLE *system)
{
    EFI_BOOT_SERVICES *boot = system->BootServices;
    EFI_MP_SERVICES *mp;
    void *interface = NULL;
    mS3Status = S3Event;
    mS3DiagArmed = 0;
    if (boot->CloseEvent(event) != EFI_SUCCESS) return;
    SetupReadBoot(system);
    SetupRegister(system);
    if (!mSetupBoot.Values.Enabled) return;
    mS3Status = S3Topology;
    if (GetTopology(boot, &mp, &mS3Topology) != NULL) return;
    mS3Status = S3Pcd;
    if (boot->LocateProtocol(&mPcdGuid, NULL, &interface) != EFI_SUCCESS || interface == NULL) return;

    AMI_PCD_PROTOCOL *pcd = interface;
    if (pcd->Get64 == NULL || pcd->GetSize == NULL || pcd->GetNextToken == NULL) return;
    static const size_t tokens[] = {0x1C, 0x1B, 0x11};
    uint32_t available = 0;
    size_t token = 0;
    /* GetSize and Get64 require an existing token in the default namespace. */
    for (;;) {
        size_t previous = token;
        if (pcd->GetNextToken(NULL, &token) != EFI_SUCCESS || token <= previous || token > 0x1C) break;
        available |= (uint32_t)1 << token;
    }
    mS3Status = S3SocketSetup;
    if (!ProbeSockets(mp, &mS3Topology)) return;
    S3_MEMORY_MAP map = {0};
    S3_RESUME_PLAN plan;
    S3_CPU_DATA *selected = NULL, *lastProbed = NULL;
    S3_STATUS probeStatus = S3Pcd;
    mS3Status = S3Map;
    if (ReadMemoryMap(boot, &map)) {
        for (size_t slot = 0; slot < sizeof(tokens) / sizeof(tokens[0]); ++slot) {
            if (!(available & ((uint32_t)1 << tokens[slot]))) continue;
            if (pcd->GetSize(tokens[slot]) != sizeof(uint64_t)) continue;
            S3_CPU_DATA *data = (void *)(uintptr_t)pcd->Get64(tokens[slot]);
            if (data == NULL || data == selected) continue;

            S3_STATUS result = FindS3Records(mp, &mS3Topology, &map, data, &plan);
            if (lastProbed == NULL) probeStatus = result;
            lastProbed = data;
            if (result != S3Validated) continue;
            if (selected != NULL) {
                selected = NULL;
                probeStatus = S3Ambiguous;
                break;
            }
            selected = data;
        }
        mS3Status = probeStatus;
        if (selected != NULL) {
            // A later candidate may have overwritten the plan before failing validation.
            mS3Status = lastProbed == selected ? S3Validated : FindS3Records(mp, &mS3Topology, &map, selected, &plan);
            if (mS3Status == S3Validated) {
                mS3Status = S3Allocation;
                if (ReserveS3Pages(boot, &mS3Topology, &plan)) {
                    mS3Status = S3SocketSetup;
                    int configured = ApplySockets(mp, &mS3Topology);
                    if (configured) {
                        /* Diagnostic publication is auxiliary and must not turn a
                           successful socket configuration into a failure. */
                        mS3DiagArmed = ArmS3Diag(boot, system->RuntimeServices);
                        UpdateS3Records(&mS3Topology, &plan);
                        mS3Status = S3Configured;
                        /* Variables survive S3; the NVS page region past the
                           stage bytes is reused by platform code. */
                        if (system->RuntimeServices != NULL &&
                            system->RuntimeServices->SetVariable != NULL) {
                            mS3TableDump.SetupMode = mSetupBoot.Values.Undervolt;
                            mS3TableDump.SetupSa = mSetupBoot.Values.Reserved;
                            for (size_t slot = 0; slot < MAX_SOCKETS; ++slot)
                                mS3TableDump.ProfileSa[slot] = mUvConfig.Entries[slot].Reserved;
                            system->RuntimeServices->SetVariable(mS3TableName, &mS3TableGuid,
                                EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS |
                                EFI_VARIABLE_RUNTIME_ACCESS,
                                sizeof(mS3TableDump), &mS3TableDump);
                        }
                    }
                }
                if (mS3Status != S3Configured) {
                    for (size_t socket = 0; socket < mS3Topology.Count; ++socket) {
                        if (plan.NewPages[socket] != 0) boot->FreePages(plan.NewPages[socket], 1);
                    }
                }
            }
        }
    }
    if (map.Data != NULL) boot->FreePool(map.Data);
}

static const char *S3StatusText(void)
{
    static const char *const labels[] = {
        [S3Waiting] = "EndOfDxe not seen",
        [S3Variable] = "variable error",
        [S3Event] = "event error",
        [S3Topology] = "CPU topology",
        [S3Pcd] = "CPU data missing",
        [S3Map] = "memory map",
        [S3DataRange] = "CPU data range",
        [S3CpuCount] = "CPU count",
        [S3TableRange] = "CPU table range",
        [S3Apic] = "APIC mismatch",
        [S3RowFormat] = "MSR row conflict",
        [S3Capacity] = "MSR table full",
        [S3Allocation] = "NVS page allocation",
        [S3SocketSetup] = "socket setup",
        [S3Validated] = "incomplete",
        [S3Ambiguous] = "multiple CPU tables",
        [S3Configured] = "configured"
    };
    return labels[mS3Status];
}

#endif
