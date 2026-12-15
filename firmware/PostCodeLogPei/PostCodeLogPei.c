// Debug PEIM: writes marker POST codes so the final port 0x80 value shows how
// far the PEI phase got. 0xA5 at entry, 0xA6 when EndOfPei is signalled.
// Debugging aid only; it is not part of the application.
#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
#define EFIAPI __cdecl
#else
#define EFIAPI __attribute__((ms_abi))
#endif

typedef uintptr_t EFI_STATUS;
typedef void *EFI_HANDLE;

typedef struct {
    uint64_t Signature;
    uint32_t Revision, HeaderSize, CRC32, Reserved;
} EFI_TABLE_HEADER;

typedef struct {
    uint32_t Data1;
    uint16_t Data2, Data3;
    uint8_t Data4[8];
} EFI_GUID;

typedef struct PEI_SERVICES PEI_SERVICES;
typedef const PEI_SERVICES **PEI;
typedef struct PEI_NOTIFY PEI_NOTIFY;

struct PEI_SERVICES {
    EFI_TABLE_HEADER Header;
    void *InstallPpi, *ReinstallPpi;
    EFI_STATUS (*LocatePpi)(PEI, const EFI_GUID *, size_t, void **, void **);
    EFI_STATUS (*NotifyPpi)(PEI, PEI_NOTIFY *);
    EFI_STATUS (*GetBootMode)(PEI, uint32_t *);
};

struct PEI_NOTIFY {
    size_t Flags;
    const EFI_GUID *Guid;
    EFI_STATUS (EFIAPI *Notify)(PEI, PEI_NOTIFY *);
    void *Context;
};

#define NOTIFY_CALLBACK 0x00000002U
#define POST_ENTRY 0xA5
#define POST_END_OF_PEI 0xA6

static const EFI_GUID mEndOfPeiGuid =
    {0x605EA650, 0xC65C, 0x42A1, {0xBA, 0x80, 0x91, 0x88, 0xD9, 0xA1, 0x1A, 0x9F}};

static void WritePostCode(uint8_t code)
{
    __asm__ volatile("outb %0, %1" : : "a"(code), "Nd"((uint16_t)0x80));
}

static EFI_STATUS EFIAPI OnEndOfPei(PEI services, PEI_NOTIFY *notify)
{
    (void)services;
    (void)notify;
    WritePostCode(POST_END_OF_PEI);
    return 0;
}

static PEI_NOTIFY mEndOfPeiNotify = {.Flags = NOTIFY_CALLBACK, .Guid = &mEndOfPeiGuid, .Notify = OnEndOfPei};

EFI_STATUS EFIAPI PostCodeLogPeiEntry(EFI_HANDLE file, PEI services)
{
    (void)file;
    if (!services || !*services) return 0;
    WritePostCode(POST_ENTRY);
    if ((*services)->NotifyPpi) (*services)->NotifyPpi(services, &mEndOfPeiNotify);
    return 0;
}
