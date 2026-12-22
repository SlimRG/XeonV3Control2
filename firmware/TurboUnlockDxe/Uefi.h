#ifndef TURBO_UNLOCK_UEFI_H
#define TURBO_UNLOCK_UEFI_H

#include "FirmwareTypes.h"

typedef void (EFIAPI *EFI_EVENT_NOTIFY)(EFI_EVENT, void *);
typedef size_t EFI_TPL;
#define TPL_HIGH_LEVEL ((EFI_TPL)31)
typedef struct {
    uint32_t Type;
    uint64_t PhysicalStart, VirtualStart, NumberOfPages, Attribute;
} EFI_MEMORY_DESCRIPTOR;

typedef struct {
    EFI_TABLE_HEADER Header;
    EFI_TPL (EFIAPI *RaiseTPL)(EFI_TPL);
    void (EFIAPI *RestoreTPL)(EFI_TPL);
    EFI_STATUS (EFIAPI *AllocatePages)(uint32_t, uint32_t, size_t, uint64_t *);
    EFI_STATUS (EFIAPI *FreePages)(uint64_t, size_t);
    EFI_STATUS (EFIAPI *GetMemoryMap)(size_t *, void *, size_t *, size_t *, uint32_t *);
    EFI_STATUS (EFIAPI *AllocatePool)(uint32_t, size_t, void **);
    EFI_STATUS (EFIAPI *FreePool)(void *);
    EFI_STATUS (EFIAPI *CreateEvent)(uint32_t, size_t, EFI_EVENT_NOTIFY, const void *, EFI_EVENT *);
    EFI_STATUS (EFIAPI *SetTimer)(EFI_EVENT, uint32_t, uint64_t);
    EFI_STATUS (EFIAPI *WaitForEvent)(size_t, EFI_EVENT *, size_t *);
    EFI_STATUS (EFIAPI *SignalEvent)(EFI_EVENT);
    EFI_STATUS (EFIAPI *CloseEvent)(EFI_EVENT);
    void *BeforeHandleProtocol[4];
    EFI_STATUS (EFIAPI *HandleProtocol)(EFI_HANDLE, const EFI_GUID *, void **);
    void *BeforeStall[11];
    EFI_STATUS (EFIAPI *Stall)(size_t);
    void *BeforeLocateHandleBuffer[7];
    EFI_STATUS (EFIAPI *LocateHandleBuffer)(uint32_t, const EFI_GUID *, void *, size_t *, EFI_HANDLE **);
    EFI_STATUS (EFIAPI *LocateProtocol)(const EFI_GUID *, void *, void **);
    EFI_STATUS (EFIAPI *InstallMultipleProtocolInterfaces)(EFI_HANDLE *, ...);
    EFI_STATUS (EFIAPI *UninstallMultipleProtocolInterfaces)(EFI_HANDLE, ...);
    void *BeforeCreateEventEx[3];
    EFI_STATUS (EFIAPI *CreateEventEx)(uint32_t, size_t, EFI_EVENT_NOTIFY, const void *, const EFI_GUID *, EFI_EVENT *);
} EFI_BOOT_SERVICES;

typedef struct {
    EFI_TABLE_HEADER Header;
    void *BeforeGetVariable[6];
    EFI_STATUS (EFIAPI *GetVariable)(const CHAR16 *, const EFI_GUID *, uint32_t *, size_t *, void *);
    void *GetNextVariableName;
    EFI_STATUS (EFIAPI *SetVariable)(const CHAR16 *, const EFI_GUID *, uint32_t, size_t, const void *);
    void *BeforeResetSystem[1];
    void (EFIAPI *ResetSystem)(uint32_t, EFI_STATUS, size_t, void *);
} EFI_RUNTIME_SERVICES;
_Static_assert(offsetof(EFI_RUNTIME_SERVICES, ResetSystem) == 0x68, "ResetSystem ABI");

typedef struct EFI_TEXT_OUTPUT EFI_TEXT_OUTPUT;
typedef struct {
    int32_t MaxMode, Mode, Attribute, CursorColumn, CursorRow;
    uint8_t CursorVisible;
} EFI_TEXT_OUTPUT_MODE;
struct EFI_TEXT_OUTPUT {
    void *Reset;
    EFI_STATUS (EFIAPI *OutputString)(EFI_TEXT_OUTPUT *, const CHAR16 *);
    void *TestString;
    EFI_STATUS (EFIAPI *QueryMode)(EFI_TEXT_OUTPUT *, size_t, size_t *, size_t *);
    void *SetMode;
    EFI_STATUS (EFIAPI *SetAttribute)(EFI_TEXT_OUTPUT *, size_t);
    EFI_STATUS (EFIAPI *ClearScreen)(EFI_TEXT_OUTPUT *);
    EFI_STATUS (EFIAPI *SetCursorPosition)(EFI_TEXT_OUTPUT *, size_t, size_t);
    void *EnableCursor;
    EFI_TEXT_OUTPUT_MODE *Mode;
};

typedef struct {
    EFI_TABLE_HEADER Header;
    CHAR16 *FirmwareVendor;
    uint32_t FirmwareRevision;
    EFI_HANDLE ConsoleInHandle;
    void *ConIn;
    EFI_HANDLE ConsoleOutHandle;
    EFI_TEXT_OUTPUT *ConOut;
    EFI_HANDLE StandardErrorHandle;
    void *StdErr;
    EFI_RUNTIME_SERVICES *RuntimeServices;
    EFI_BOOT_SERVICES *BootServices;
} EFI_SYSTEM_TABLE;

typedef struct EFI_MP_SERVICES EFI_MP_SERVICES;
struct EFI_MP_SERVICES {
    EFI_STATUS (EFIAPI *GetNumberOfProcessors)(EFI_MP_SERVICES *, size_t *, size_t *);
    EFI_STATUS (EFIAPI *GetProcessorInfo)(EFI_MP_SERVICES *, size_t, EFI_PROCESSOR_INFORMATION *);
    void *StartupAllAPs;
    EFI_STATUS (EFIAPI *StartupThisAP)(EFI_MP_SERVICES *, EFI_AP_PROCEDURE, size_t, EFI_EVENT, size_t, void *, uint8_t *);
    void *SwitchBSP;
    void *EnableDisableAP;
    EFI_STATUS (EFIAPI *WhoAmI)(EFI_MP_SERVICES *, size_t *);
};

typedef struct EFI_PCI_IO_PROTOCOL EFI_PCI_IO_PROTOCOL;
typedef enum { EfiPciIoWidthUint8, EfiPciIoWidthUint16, EfiPciIoWidthUint32 } EFI_PCI_IO_PROTOCOL_WIDTH;
typedef EFI_STATUS (EFIAPI *EFI_PCI_IO_PROTOCOL_IO_MEM)(EFI_PCI_IO_PROTOCOL *,
    EFI_PCI_IO_PROTOCOL_WIDTH, uint8_t, uint64_t, size_t, void *);
typedef EFI_STATUS (EFIAPI *EFI_PCI_IO_PROTOCOL_CONFIG)(EFI_PCI_IO_PROTOCOL *,
    EFI_PCI_IO_PROTOCOL_WIDTH, uint32_t, size_t, void *);
typedef struct {
    EFI_PCI_IO_PROTOCOL_IO_MEM Read, Write;
} EFI_PCI_IO_PROTOCOL_ACCESS;
typedef struct {
    EFI_PCI_IO_PROTOCOL_CONFIG Read, Write;
} EFI_PCI_IO_PROTOCOL_CONFIG_ACCESS;
struct EFI_PCI_IO_PROTOCOL {
    void *PollMem, *PollIo;
    EFI_PCI_IO_PROTOCOL_ACCESS Mem, Io;
    EFI_PCI_IO_PROTOCOL_CONFIG_ACCESS Pci;
    void *BeforeGetLocation[6];
    EFI_STATUS (EFIAPI *GetLocation)(EFI_PCI_IO_PROTOCOL *, size_t *, size_t *, size_t *, size_t *);
};
_Static_assert(offsetof(EFI_PCI_IO_PROTOCOL, Mem.Read) == 0x10, "PCI IO Mem.Read ABI");
_Static_assert(offsetof(EFI_PCI_IO_PROTOCOL, Pci.Read) == 0x30, "PCI IO Pci.Read ABI");
_Static_assert(offsetof(EFI_PCI_IO_PROTOCOL, GetLocation) == 0x70, "PCI IO GetLocation ABI");

_Static_assert(offsetof(EFI_BOOT_SERVICES, RaiseTPL) == 24, "RaiseTPL ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, RestoreTPL) == 32, "RestoreTPL ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, CreateEvent) == 80, "CreateEvent ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, SetTimer) == 88, "SetTimer ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, CloseEvent) == 112, "CloseEvent ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, AllocatePages) == 40, "AllocatePages ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, FreePages) == 48, "FreePages ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, GetMemoryMap) == 56, "GetMemoryMap ABI");
_Static_assert(sizeof(EFI_MEMORY_DESCRIPTOR) == 40, "Memory descriptor ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, Stall) == 248, "Stall ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, HandleProtocol) == 152, "HandleProtocol ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, LocateHandleBuffer) == 312, "LocateHandleBuffer ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, LocateProtocol) == 320, "LocateProtocol ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, InstallMultipleProtocolInterfaces) == 328, "InstallMultipleProtocolInterfaces ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, CreateEventEx) == 368, "CreateEventEx ABI");
_Static_assert(offsetof(EFI_RUNTIME_SERVICES, GetVariable) == 72, "GetVariable ABI");
_Static_assert(offsetof(EFI_RUNTIME_SERVICES, SetVariable) == 88, "SetVariable ABI");
_Static_assert(offsetof(EFI_TEXT_OUTPUT, SetCursorPosition) == 56, "SetCursorPosition ABI");
_Static_assert(offsetof(EFI_TEXT_OUTPUT, Mode) == 72, "Text output mode ABI");
_Static_assert(offsetof(EFI_SYSTEM_TABLE, BootServices) == 96, "BootServices ABI");
_Static_assert(offsetof(EFI_PROCESSOR_INFORMATION, Package) == 12, "Package location ABI");

#endif
