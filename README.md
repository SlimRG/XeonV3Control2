# XeonV3Control2

Windows x64 tool for analyzing and mutating **LGA2011-3 / X99** BIOS images, plus the
embedded UEFI DXE/PEIM modules for Xeon E5 v3. One self-contained EXE: .NET 10,
WinUI 3 (Windows App SDK) and the pinned ThrottleStop kernel driver are bundled inside.

- **Analyze** — UEFI firmware volumes, Intel Flash Descriptor regions, AMI/Aptio setup,
  Secure Boot certificates, UEFI driver inventory, Intel ME and TPM evidence.
- **Mutate** — TurboBoost Unlock (Haswell-E/EP CPU patch `6F 06F2`), adaptive undervolt
  (IA Core / CLR Cache / System Agent), S3 resume preparation, Secure Boot repair,
  C-state defaults, startup beeper, foreign-unlock cleanup, ReBAR, full NVMe boot support
  (the "Hard Drive" page inserts the pinned EDK2 `NvmExpressDxe_5` driver into the DXE volume).
- **Flash / save** — export the current BIOS image to a file or program the motherboard after
  confirmation. If the Intel ME/SPS region has changed in the workspace image, the app requires a
  verified full SPI backup before programming Intel ME/SPS and BIOS. Firmware editing pages apply
  changes to the workspace image.

Officially supported platform: **LGA2011-3 / X99** (Haswell-E/Broadwell-E, C610/X99 PCH
`8086:8D40/8D44/8D47`). Other boards may analyze, but compatibility is not guaranteed.

## 📖 Documentation

> **Full documentation lives in the [Wiki](https://github.com/SlimRG/XeonV3Control2/wiki)**
> — pick your language on the title page: **English · Русский · Українська · 中文**.

| Where | What |
| --- | --- |
| **[Wiki](https://github.com/SlimRG/XeonV3Control2/wiki)** | User documentation: application guide, BIOS sources, Secure Boot, UEFI drivers, TurboBoost Unlock, undervolt, validation, power setup, personalization, performance measurement |
| `docs/` | Developer documentation: validation contracts, driver research, patch infrastructure |
| `AGENTS.md` | Contributor/agent guide (rules, commands, layout) |
| `PLAN.md`, `TODO.md` | Current work and checklists |
| `UnlockHistory.md` | Release history (retrospective) |

## Quick start

The minimum OS build is Windows 10 1809 x64 (17763). For 1809, .NET 10 and Windows
App SDK support applies to Windows 10 Enterprise LTSC 2019. Hardware driver compatibility
depends on the Windows configuration and board. See the [Windows compatibility matrix](docs/WINDOWS-COMPATIBILITY.md).

1. Get `publish\XeonV3Control2.exe` (or build it — see below).
2. Run elevated: the SPI hardware path uses a kernel driver; file analysis alone does not.
3. Open a BIOS image, manufacturer package or archive — or read the live SPI flash.

Accepted sources: plain images (`.bin`, `.rom`, `.fd`, `.cap`, `.bio`, `.bios`, `.img`,
`.dump`), archives (ZIP/7Z/RAR/TAR/GZ/BZ2/XZ/ZST/LZIP) and supported EXE packages.
Everything is unpacked in-process; no external tools are executed.

## Build

Windows x64, .NET SDK 10.0.400 (pinned by `global.json`), network access for the first
NuGet restore. No WDK, no signing certificate.

```powershell
.\scripts\Build-Release.ps1
```

Result: **publish\XeonV3Control2.exe** — a single-file self-contained bundle with
compression enabled, ReadyToRun and trimming disabled. The script prints the EXE size
and SHA-256 and enforces the release size cap from `XeonV3Control.App.csproj`.

## Checks

```powershell
dotnet build XeonV3Control2.sln --no-restore          # 0 warnings, 0 errors
dotnet test tests/XeonV3Control.Tests/XeonV3Control.Tests.csproj -c Release
python scripts/Validate-Static.py                     # source-level gate
python scripts/Run-Validation.py --native-only        # static + native C regressions
.\scripts\Test-UI.ps1 -Image tests\8DPV11.bin         # UI smoke, elevated
```

See the [Validation page](https://github.com/SlimRG/XeonV3Control2/wiki/Validation-en)
for the full release gate and the hard contracts (microcode preservation, SPI write
surface, Stage-60 ABI).

## License

Personal project by SlimRG. The embedded `ThrottleStop_x64.sys` is pinned by SHA-256
and Authenticode (`third_party/ThrottleStop/integrity.json`); see
[Driver research](https://github.com/SlimRG/XeonV3Control2/wiki/Driver-Research-en).
