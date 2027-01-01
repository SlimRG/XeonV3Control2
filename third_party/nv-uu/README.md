# nv-uefi-unlocker bundled DXE driver and asset tool

Source: https://github.com/physicsdolphin/nv-uefi-unlocker (branch `dxe-driver-ffs`, commit `f515a44`).
License: GPL-2.0-only (`LICENSE` here). The user explicitly allowed using this code in XeonV3Control2.

- `NvUnlockDxe.ffs` (in `src/XeonV3Control.Core/Firmware/NvUnlock/`) is built from
  `nvunlock-dxe.efi` (`cargo +stable-x86_64-pc-windows-gnu build --release -p loader
  --target x86_64-unknown-uefi --features tx --bin nvunlock-dxe`, host linker:
  WinLibs MinGW GCC) and repacked into an AMI-compatible LZMA-guided PI FFS with a
  correct `EFI_SECTION_DXE_DEPEX` TRUE depex (`0x13`, `PUSH TRUE; END`), UI `NvUnlockDxe`,
  version `1.0.0`, FFS GUID `2e7f7609-a04c-4593-b88a-651a03812f2a`.
  - tx `NvUnlockDxe.efi`: 455168 bytes, SHA-256 `D5ECA41F556F2BD8CF055629613D6D32B625A8C408FD531B740B18B4A1B88FB1`
  - repacked `NvUnlockDxe.ffs`: 154813 bytes, SHA-256 `AA41D209658B5C1CED1388B6CAE81CD0F00A088AB5DB6FB4C68233459F18AD5D`
- `assets-x86_64-windows.exe`, `make-usbroot.ps1`, `BOOTX64.EFI` are copied unmodified
  from release `nv-uefi-unlocker-v2.3.0-rc7.zip` and embedded into
  `XeonV3Control.Core` as `XeonV3NvUu.*` resources. The wizard extracts them to a temp
  directory and runs `make-usbroot.ps1 -Family <40|30|20|16> -NoInstallPrompt -Quiet
  -SkipGspCheck` to download/generate NVIDIA firmware assets on demand.
- The release pipeline checks all four bundled files against the SHA-256 pins in
  `scripts/Verify-FirmwareResources.py`. Each vendor update must include the updated pins.
- NVUX2 authorization: `NvUnlockDxeArm` = `NVUX2` + 16-byte GPT/MBR partition identity
  + 32-byte SHA-256 fingerprint of the exact `CONFIG_PATHS` snapshot (see
  `NvUnlockNvux2.cs` and `loader/src/dxe_policy.rs`). Markers `tx-dxe-noconfirm.txt`
  and `tx-dxe-arm.txt` are written by the wizard; `dxe-manifest.txt` lists SHA-256 of
  every copied `.bin` asset.
