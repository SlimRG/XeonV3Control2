# TurboBoost Unlock v.06 — S3 fallback

Patch 000003, base 000002. Only known AMI S3 profiles (PCD 0x1C, 0x1B, 0x11) gain the synthetic-record fallback. The generic driver's behavior remains unchanged.

## Build and validation

From the installed project, put the full ZIP into `patches/zips` and run `py apply_last_zip.py` in `patches`. The v000002 installer is required. It runs UAC, rebuilds firmware, runs C/.NET and UI tests and publishes transactionally. This does not flash BIOS.

For native-only validation from the project root:

```powershell
py scripts/Run-Validation.py --native-only --rebuild unlock
```

The three S3 EFI/FFS profiles identify as v.06; the generic banner remains v.02. The FFS GUID and known firmware fingerprints are unchanged. Previous v.05 packaged FFS hashes for both erase polarities are retained. Arbitrary compiler-specific builds are not automatically trusted.

## Physical validation

1. Keep a verified original BIOS backup and an independent recovery method. Do not flash an image that failed compatibility or structural validation.
2. Load the existing prepared/unlocked BIOS into the new application and use the normal update workflow. Save a new image; confirm that the unlock module is recognized and the S3 profile is supported. No need to restore the removed microcode. Verify the image before flashing using the existing safe procedure.
3. On cold boot record the v.06 banner, MAX_RATIO for both sockets and S3 status. `S3: configured` means the table was configured, not that hardware resume has been proven.
4. Check `powercfg /a` for S3 availability. Record Turbo Ratio Limit MSRs 0x1AD–0x1AF for a representative logical CPU per socket, using a read-only MSR tool. Suspend and resume; read both again and compare ratio fields and bit 63. Repeat at least three times. Check the Windows event log and confirm both packages retain their configured ratios.
5. If any socket reverts, system fails to resume, or the driver reports an error, stop further sleep/flash experiments and retain the BIOS backup and diagnostics. Report the exact v.06 message, pre/post MSR values and firmware version.

## Local validation

Linux: full native-only pipeline including five EFI/FFS builds, five C test variants, static validation and process-runner tests passed. All three S3 C variants passed AddressSanitizer and UndefinedBehaviorSanitizer. The Windows .NET/WinUI pipeline and physical S3 remain unverified here. The new C# regression checks exact previous v.05 hashes in both erase polarities.

## v.07 (patch v000005)

Presentation-only change: S3 status is emitted on its own CRLF-terminated console line, including error statuses and generic `S3: unsupported`. The S3 table and ratio programming logic are unchanged. The packaged v.06 S3 and previous generic FFS identities remain recognized. Generic banner stays v.02; generic FFS version is 0.06.
