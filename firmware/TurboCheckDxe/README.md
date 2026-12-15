# XeonV3 TurboBoost DXE

This is the first implementation stage of the full TurboBoost x64 UEFI driver. The current stage verifies the target hardware: it reads CPUID on the boot processor and reads a fixed, documented Haswell-EP MSR set only when CPUID is exactly `0x000306F2`. This build does not execute `WRMSR` or change policy, ratios, microcode, PCI/MMIO, or persistent NVRAM.

The current build publishes a 96-byte CRC-protected volatile UEFI variable named `XeonV3TurboCheck`, allowing the application to validate the hardware-check stage before later TurboBoost functionality is added.

This is a UEFI DXE module, not a Windows kernel driver. It does not replace or modify the bundled `ThrottleStop_x64.sys` used by the application for Windows hardware access.

Build with `python build_driver.py`. The script creates a deterministic PE32+ image and AMI-compatible LZMA FFS wrapper.
