# Adaptive Undervolt Tuner (AUT)

XeonV3Control2 edits adaptive voltage offsets in a BIOS image for Haswell-EP CPUID 306F2. The firmware profile targets up to four physical packages by the topology IDs from CPUID leaf 0xB. A package ID identifies a topology position. Use a profile on the CPUs and firmware layout it was prepared for.

| Domain | OC Mailbox ID | Offset range (mV) |
| --- | --- | --- |
| IA Core | 0 | −120…0 |
| CLR Cache/Ring | 2 | −150…0 |
| System Agent | 3 | −60…0 |

Open the prepared BIOS image in TurboBoost, enter the offsets in 5 mV steps and select **Save** to update the current workspace image. Use the **Flash / save** page to export it to a file. When the image already has a package-specific profile, the editor reuses its package IDs. A new profile uses the same offsets for every supported package in the target machine. Zero in a firmware profile leaves the domain unchanged.

**Capture CPU readings** reports live offsets and ratio tables, including before and after S3. The desktop app can apply a previously saved, matching tuning result to an image. Automatic search and temporary voltage testing described in earlier releases were removed from the desktop app.

## Reference

- https://github.com/Koshak1013/HuananzhiX99_BIOS_mods — idle and load stability, independent Core/Cache offset tuning, and post-Unlock retesting.
- https://github.com/freecableguy/v3x4 — Haswell-EP OC Mailbox adaptive offset protocol.

The implementation independently preserves unrelated payload bits, waits for mailbox completion, validates completion code and readback, and attempts rollback across packages. Validation for v.11 covered the native simulation, EFI/FFS builds, static localization checks and the Windows release build with its .NET regression suite.

On 12 December 2026, the X99-F8D Plus with two Xeon E5-2696 v3 processors reported −60 mV Core and −60 mV Cache on both sockets after boot. After one S3 cycle, both sockets reported 0 mV in both domains. The ratio tables still contained ×38, with override disabled before and after S3. A scalar workload saturating both sockets after resume measured approximately 2.99 GHz. The Windows power plan allowed a 100% processor state. This run verified offset readback and S3 behavior. Long-term stability remains unverified.
