# Windows compatibility matrix

Which Windows 11 systems load the embedded ThrottleStop kernel driver and allow the
hardware SPI path (read and flash). The app already distinguishes a driver-load block at
runtime (`WindowsErrorCodes.IsDriverLoadBlocked`); this matrix is the expected behaviour
per system configuration, with the verified point marked.

## The driver and how it is gated

- **Binary:** `ThrottleStop_x64.sys`, embedded in the single-file EXE and pinned at runtime
  by exact SHA-256 **and** Windows Authenticode (`third_party/ThrottleStop/integrity.json`).
  The release build additionally pins the TechPowerUp signer certificate SHA-256.
- **Elevation:** the app is `requireAdministrator` because the SPI hardware path uses a
  kernel driver. File analysis alone does not load it.
- **MSR 0x150:** the undervolt runtime needs MSR `0x150` (OC Mailbox) to be un-intercepted.
  With the Hyper-V/VBS hypervisor active, the mailbox is virtualised and the app shows
  localized instructions instead of failing silently.
- **Load-block detection:** `WindowsErrorCodes.IsDriverLoadBlocked` recognises
  `577` (InvalidImageHash), `1275` (DriverBlocked) and `4551` (SystemIntegrityPolicyViolation).
  On a rejection the app also checks the system Code Integrity events for the matching entry.

## Configuration dimensions

| Dimension | What it controls | App signal |
| --- | --- | --- |
| Windows 11 version | Driver-block rules, Smart App Control | load error code |
| HVCI / VBS (hypervisor) | MSR 0x150 interception | undervolt instructions |
| Memory Integrity (HVCI UI) | the same hypervisor switch | undervolt instructions |
| Vulnerable driver blocklist | ThrottleStop class-blocked | `1275` / `4551` + Code Integrity |
| Smart App Control | unsigned/known-bad kernel drivers | `577` / `1275` |
| Secure Boot | chain-of-trust for the signed driver | none (driver is signed) |

## Matrix

| # | System | HVCI/VBS | Memory Integrity | Blocklist / SAC | Expected result |
| --- | --- | --- | --- | --- | --- |
| 1 | Win11 22H2–25H2, X99 | Off | Off | Off | **Works.** Driver loads, MSR 0x150 direct, SPI read + flash. |
| 2 | Win11, X99 | On | On | Off | Driver loads; **undervolt** needs MSR 0x150 → app shows the disable instructions. SPI read/flash still work. |
| 3 | Win11, X99 | Off | Off | On (block rules / SAC) | ThrottleStop class may be blocked → `1275`/`4551`/`577`; app reports the block + Code Integrity event. |
| 4 | Win11, X99 | On | On | On | Blocked **and** hypervisor: block detection first, then the MSR instructions once unblocked. |
| 5 | Win10 x64 | — | — | — | Not a target (the app is Windows 11 x64); the driver may still load but is unverified. |

### Reading the matrix

- **Row 1 is the verified point.** Hardware reading and the full-SPI path were validated on
  HUANANZHI X99-F8D PLUS V1.0 (LPC `8086:8D44`): two independent 8 MiB BIOS-region reads
  matched by SHA-256, the temporary service was removed, and the v.15/v.17 Engine writes and
  S3 cycles were exercised on the same board.
- **Rows 2 and 4** are about the *undervolt* runtime, not the driver load: the driver still
  loads under HVCI, but MSR `0x150` is virtualised. The app detects the hypervisor and shows:
  turn off **Memory integrity**, run `bcdedit /set hypervisorlaunchtype off` as administrator,
  restart. WSL2/Hyper-V VMs stop working until `bcdedit /set hypervisorlaunchtype auto`.
- **Rows 3 and 4** are about the *driver block*: ThrottleStop's driver is a known cheat
  vector, so Microsoft recommended driver block rules or Smart App Control can refuse it even
  though it is TechPowerUp-signed. The app never changes HVCI, Secure Boot, blocklists, BCD or
  Code Integrity policy — it only detects and reports the block.

## What the app does about a block

1. `IsDriverLoadBlocked` classifies the Win32 error code.
2. The Code Integrity event log is checked for the matching driver-entry rejection.
3. A neutral, localized message names the block; no protection setting is toggled by the app.

The user-side remedies (each a deliberate Windows change, never done by the app):

- **Memory Integrity / HVCI:** Settings → Privacy & security → Windows Security → Device
  security → Core isolation details → Memory integrity **Off**, or `bcdedit`.
- **Vulnerable driver blocklist / Smart App Control:** Smart App Control → **Off** (requires a
  reinstall to re-enable), or the block-rule policy. This is a security trade-off.
- **Secure Boot:** unchanged — the driver is signed, so Secure Boot on or off both work.

## Verified vs expected

| Claim | Status |
| --- | --- |
| Driver loads + SPI read on X99-F8D PLUS V1.0 | **Verified** (2026-09-05, two matching reads) |
| Engine-region write + S3 on X99-F8D PLUS | **Verified** (v.15/v.17, owner-reported) |
| HVCI/VBS MSR 0x150 instructions | **Verified** (code path + localized notice) |
| Blocklist / SAC refusal detection | **Expected** (error codes + Code Integrity check; not reproduced on every policy) |
| Win10 | **Expected / unverified** |

> A signed driver is not necessarily permitted by Windows 11: the Microsoft vulnerable-driver
> block rules can reject signed binaries. The app never changes HVCI, Secure Boot, blocklists,
> BCD or Code Integrity policy. See `docs/DRIVER-RESEARCH.md` for the full driver analysis.
