# AGENTS.md

Windows x64 WinUI 3 tool (.NET 10) for analyzing and mutating LGA2011-3 / X99 BIOS images, plus embedded UEFI DXE/PEIM modules for Xeon E5 v3. Docs, UI and commit messages are Russian; code identifiers are English.

## Read first

- `README.md` - what the product does (including the flash writer).
- `docs/VALIDATION.md` - release gate and hard contracts (microcode preservation, SPI write surface, Stage-60 ABI).
- `PLAN.md` and `TODO.md` - current work. They are edited by other sessions; never rely on their line numbers.
- `docs/UNDERVOLT.md`, `UnlockHistory.md`, `docs/DRIVER-RESEARCH.md`, `OpenCode.md` for domain details.

## Commands (verified on the dev machine)

```powershell
dotnet build XeonV3Control2.sln --no-restore        # 0 warnings, 0 errors
dotnet test tests/XeonV3Control.Tests/XeonV3Control.Tests.csproj -c Release
dotnet test tests/XeonV3Control.Tests/XeonV3Control.Tests.csproj --filter "FullyQualifiedName~FirmwarePackageTests"
python scripts/Validate-Static.py                    # source-level gate, no Windows build needed
python scripts/Run-Validation.py --native-only       # static + all native C regressions
.\scripts\Build-Release.ps1                          # publish/XeonV3Control2.exe
.\scripts\Test-UI.ps1 -Image tests\8DPV11.bin         # elevated, needs the built EXE
```

- Use `python`, not `py` (the `py` launcher is not installed here).
- `Run-Validation.py --native-only` needs `clang` on PATH; `--rebuild check|unlock` also needs `lld-link`; the full run needs an elevated shell, `pwsh` and `dotnet`.
- `TreatWarningsAsErrors=true` in `Directory.Build.props` - any warning fails the build.
- Tests are MSTest and run classes in parallel (`tests/XeonV3Control.Tests/AssemblyInfo.cs`): keep methods in a class sequential, use unique GUID temp paths, never share fixture state across classes. Fixtures live in `tests/` (`8DPV11.bin`, `ReferenceBios/`, `TurboUnlock/`, `LegacyFixtures/`).

## Toolchain and layout

- SDK pinned by `global.json` (10.0.400, `rollForward: latestFeature`); x64 only (`win-x64`), WinUI 3 with Windows App SDK 2.7.0; package versions are central in `Directory.Packages.props`; the only NuGet source is nuget.org.
- `src/XeonV3Control.Core` - parsers and image mutators (`BiosImage`, `UefiFfs*`, `AmiHii`, `AmiCStateDefaultsEditor`, `X99SpiReader/Flasher`, Secure Boot, TPM/ME, ReBAR, SmartFan). Embedded `.ffs` resources live under `Firmware/`.
- `src/XeonV3Control.App` - WinUI shell. `MainWindow.xaml` defines 11 navigation pages; all except "Источник BIOS" stay collapsed until an image is loaded.
- `firmware/` - C sources for the DXE/PEIM modules; FFS binaries are produced by `firmware/TurboCheckDxe/build_driver.py --driver smartfan|check|unlock|postlog` and `firmware/TurboS3Pei/build_peim.py`, then embedded as resources. Native C tests are standalone `main()` harnesses run by `Run-Validation.py`.
- `tools/HardwareProbe` - CLI probe: `--power`, `--fivr`, `--fivr-faults`, `--ring`, `--turbo-ratios`, `--s3diag`, `--fansensors`, `--port`, `--flash <image>`.
- The app is a self-contained single-file EXE and always runs elevated (`requireAdministrator` in `app.manifest`). Do not weaken that.

## Rules that are easy to get wrong

- Coordination: every fix must be agreed with Codex first (MCP `codex`, always with `model: "gpt-5.6-luna"`). If Codex refuses or the change would disable the overclock, confirm with the user before proceeding.
- Safety: write only the BIOS region, never Descriptor/ME/GbE/PDR; preserve all microcodes and fail closed on unknown layouts. No CMOS writes and no boot-logo mutation outside the dedicated personalization path. `Validate-Static.py` enforces part of this.
- SPI flashing is refused (`FlashSmmWriteProtectionEnabled`) while `BIOS_CNTL.SMM_BWP=1`; SMM re-arms it after an S3 resume. Reboot before flashing - never clear SMM_BWP yourself.
- Localization: exactly four catalogs in `src/XeonV3Control.Core/Localization` (`en-US`, `ru-RU`, `uk-UA`, `zh-CN`), 870 keys each, parity enforced. `Validate-Static.py:24` hardcodes that set - adding a locale requires editing it. Never hardcode UI strings.
- The third-party ThrottleStop driver is pinned by SHA-256/Authenticode (`third_party/ThrottleStop/integrity.json`); never modify it or the pinning checks.
- If you change firmware C code, rebuild the embedded `.ffs`; `PLAN.md` records that the embedded SmartFan FFS is stale relative to its source.
- `docs/VALIDATION.md:18` claims flash write/erase do not exist, but `X99SpiFlasher.cs` and the Save page implement them. Trust the code; the doc is a known TODO.
- Console encoding: files are UTF-8 (LF normalized by `.gitattributes`), but PowerShell may render Russian text as mojibake. For Python output set `$env:PYTHONIOENCODING='utf-8'`. Never "fix" mojibake by rewriting files.
- The working tree often has uncommitted local changes from other sessions: do not revert or reformat unrelated files.
- There are no CI workflows in the repo; every check is a local script - run them yourself.
- Hardware writes need the ThrottleStop kernel driver and admin rights; unit tests never touch hardware.

## External data (outside the repo, read-only)

- `D:\Experiments\Xeon_E5v3_LGA2011-3_BIOS_collection_2026-09-06` - 930 manifest entries with files (992 files, ~7.25 GB, 21 vendors) for offline coverage runs. Never modify originals; write reports elsewhere.
