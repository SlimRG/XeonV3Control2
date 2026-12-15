#ifndef TURBO_FIRMWARE_TYPES_H
#define TURBO_FIRMWARE_TYPES_H

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
#define EFIAPI __cdecl
#else
#define EFIAPI __attribute__((ms_abi))
#endif

typedef uintptr_t EFI_STATUS;
typedef void *EFI_HANDLE;
typedef void *EFI_EVENT;
typedef uint16_t CHAR16;

#define EFI_SUCCESS 0
#define EFI_ERROR_BIT (UINTPTR_MAX ^ (UINTPTR_MAX >> 1))
#define EFI_INVALID_PARAMETER (EFI_ERROR_BIT | 2)
#define EFI_UNSUPPORTED (EFI_ERROR_BIT | 3)
#define EFI_BUFFER_TOO_SMALL (EFI_ERROR_BIT | 5)
#define EFI_DEVICE_ERROR (EFI_ERROR_BIT | 7)
#define EFI_OUT_OF_RESOURCES (EFI_ERROR_BIT | 9)
#define EFI_NOT_FOUND (EFI_ERROR_BIT | 14)
#define EFI_ERROR(Status) (((Status) & EFI_ERROR_BIT) != 0)
#define EVT_NOTIFY_SIGNAL UINT32_C(0x200)
#define EVT_TIMER UINT32_C(0x80000000)
#define TPL_CALLBACK 8
#define PROCESSOR_ENABLED_BIT UINT32_C(2)
#define EFI_VARIABLE_NON_VOLATILE 1U
#define EFI_VARIABLE_BOOTSERVICE_ACCESS 2U
#define EFI_VARIABLE_RUNTIME_ACCESS 4U

typedef struct {
    uint32_t Data1;
    uint16_t Data2;
    uint16_t Data3;
    uint8_t Data4[8];
} EFI_GUID;

typedef struct {
    uint64_t Signature;
    uint32_t Revision;
    uint32_t HeaderSize;
    uint32_t CRC32;
    uint32_t Reserved;
} EFI_TABLE_HEADER;

typedef struct {
    uint64_t ProcessorId;
    uint32_t StatusFlag;
    uint32_t Package;
    uint32_t Core;
    uint32_t Thread;
    uint32_t Location2[6];
} EFI_PROCESSOR_INFORMATION;

typedef void (EFIAPI *EFI_AP_PROCEDURE)(void *);

#endif
