#ifndef S3_DIAG_H
#define S3_DIAG_H

/* S3 resume stage-marker ABI shared by the DXE driver and the resume PEIM.
 *
 * On every configured S3 boot the DXE driver reserves one ACPI NVS page,
 * stamps it with S3_DIAG_MAGIC and a per-arm token, and publishes the address
 * and token in the XV3S3Diag variable (NV|BS|RT). The resume PEIM verifies the
 * magic and token and records the stage it reaches (S3_DIAG_STAGE_OFFSET) plus
 * the failure code and detail when one occurs. Stage 0 therefore means the PEIM never
 * ran or never opened the page, while a nonzero stage names the step in
 * progress.
 * The page survives S3 and is read back from Windows by HardwareProbe
 * (--s3diag) through a physical memory read. */

#define S3_DIAG_GUID {0x7B2C4E19, 0x5D83, 0x4A6F, {0x91, 0x27, 0xD4, 0x6E, 0x38, 0x5B, 0xA0, 0xC7}}
#define S3_DIAG_MAGIC "XV3SDIAG"
#define S3_DIAG_STAGE_OFFSET 8U   /* last stage entered */
#define S3_DIAG_FAIL_OFFSET 9U    /* 0 = no failure, else S3Diag*Fail code */
#define S3_DIAG_DETAIL_OFFSET 10U /* failing socket index or check variant */
/* MSR 0x610 recorded by the PEIM, little-endian 8 bytes each. The page reader
   already dumps the whole page, so no ABI change is needed. */
#define S3_DIAG_POWER_BEFORE_OFFSET 16U
#define S3_DIAG_POWER_AFTER_OFFSET 24U
/* Per-arm token binds the published address to the page of this S3 cycle. */
#define S3_DIAG_TOKEN_OFFSET 128U
typedef struct {
    uint64_t Address;
    uint64_t Token;
} S3_DIAG_POINTER;
/* Turbo ratio limit MSRs (0x1AD-0x1AF, 8 bytes each in order) captured at
   resume entry. Comparing them with the post-resume state tells whether the
   platform or the OS rewrote the ratio table. */
#define S3_DIAG_RATIO_BEFORE_OFFSET 64U
#define S3_DIAG_PAGE_SIZE 4096U
// Explicitly reserved page address. The DXE tries AllocateAddress here first so
// the PEIM can find the page without any variable or memory scan. It is kept as
// runtime data, which the OS never reclaims (ACPI NVS is reused after resume).
#define S3_DIAG_FIXED_ADDRESS 0x7AA66000U
// The DXE driver allocates the page from RuntimeServicesData below 4 GB and
// publishes its address plus a per-arm token in XV3S3Diag. The PEIM accepts
// only that exact page when covered by an explicit RuntimeServicesData/ACPI NVS
// allocation HOB, stamped with the magic and the matching token. There is no
// fixed-address or magic-scan fallback: without a valid published page the
// PEIM leaves diagnostics disabled instead of touching unvalidated memory
// (known bench limitation when PEI variable services are absent, TODO:97). */
#define S3_DIAG_ATTRIBUTES (EFI_VARIABLE_NON_VOLATILE | EFI_VARIABLE_BOOTSERVICE_ACCESS | \
                            EFI_VARIABLE_RUNTIME_ACCESS)

enum {
    S3DiagResume = 0xA0,      /* S3 boot mode confirmed */
    S3DiagSettings = 0xA1,    /* setup gate passed */
    S3DiagPackages = 0xA2,    /* packages resolved and validated */
    S3DiagProbed = 0xA3,      /* mailboxes probed, offsets selected */
    S3DiagPrevious = 0xA4,    /* previous offsets read back */
    S3DiagApplied = 0xA5,     /* voltage offsets restored */
    S3DiagDone = 0xAF,        /* entry returned without failure */
    S3DiagSettingsFail = 0xB1,
    S3DiagPackagesFail = 0xB2,  /* detail 0 = MP lookup, 1 = package count */
    S3DiagProbeFail = 0xB3,
    S3DiagSelectFail = 0xB4,
    S3DiagPreviousFail = 0xB5,
    S3DiagApplyFail = 0xB6,
};

static const CHAR16 mS3DiagName[] = {'X', 'V', '3', 'S', '3', 'D', 'i', 'a', 'g', 0};
static const EFI_GUID mS3DiagGuid = S3_DIAG_GUID;
/* S3 restore-table dump (mailbox and uncore rows), written by the DXE driver. */
#define S3_TABLE_GUID {0x9C41A7E2, 0x3B6D, 0x4F58, {0x8E, 0x21, 0x7A, 0xC4, 0x55, 0x0D, 0x91, 0x36}}
static const CHAR16 mS3TableName[] = {'X', 'V', '3', 'S', '3', 'T', 'a', 'b', 'l', 'e', 's', 0};
static const EFI_GUID mS3TableGuid = S3_TABLE_GUID;

#endif
