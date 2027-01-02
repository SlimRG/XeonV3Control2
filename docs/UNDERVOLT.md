# Adaptive Undervolt Tuner (AUT)

XeonV3Control2 edits adaptive voltage offsets in a BIOS image for Haswell-EP CPUID 306F2. The firmware profile targets up to four physical packages by the topology IDs from CPUID leaf 0xB. A package ID identifies a topology position. Use a profile on the CPUs and firmware layout it was prepared for.

| Domain | OC Mailbox ID | Offset range (mV) |
| --- | --- | --- |
| IA Core | 0 | −120…+120 |
| CLR Cache/Ring | 2 | −150…+150 |
| System Agent | 3 | −60…+60 |

The limits apply to all supported Haswell-EP CPUs (CPUID 306F2). Positive offsets raise the domain voltage; negative offsets lower it. The limits are software guardrails, not a guarantee of electrical or thermal safety. The BIOS Setup form keeps its unsigned reduction fields (0…limit), while the image profile and manual workspace editor accept signed offsets. The 68-byte profile layout is unchanged: Core, Cache and System Agent remain signed 32-bit millivolt values, so existing profiles with negative offsets remain readable. Positive offsets require the current DXE driver and S3 PEIM; updating an older image replaces both when S3 is synchronized. The OC mailbox encodes offsets as signed 11-bit 1/1024 V ticks rounded away from zero; the widest limit uses ±154 ticks, well inside the field.

Open the prepared BIOS image in TurboBoost, enter whole signed offsets in 5 mV steps and select **Save** to update the current workspace image. Use the **Flash / save** page to export it to a file. When the image already has a package-specific profile, the editor reuses its package IDs. A new profile uses the same offsets for every supported package in the target machine. Zero in a firmware profile leaves the domain unchanged. The boot diagnostic prints signed IA/CLR/SA offsets (for example `-60/-60/+15`).

**Capture CPU readings** reports live offsets and ratio tables, including before and after S3. The desktop app can apply a previously saved, matching tuning result to an image. Automatic search and temporary voltage testing described in earlier releases were removed from the desktop app.

## Reference

- https://github.com/Koshak1013/HuananzhiX99_BIOS_mods — idle and load stability, independent Core/Cache offset tuning, and post-Unlock retesting.
- https://github.com/freecableguy/v3x4 — Haswell-EP OC Mailbox adaptive offset protocol.

The implementation independently preserves unrelated payload bits, waits for mailbox completion, validates completion code and readback, and attempts rollback across packages. Validation for v.11 covered the native simulation, EFI/FFS builds, static localization checks and the Windows release build with its .NET regression suite. Signed offsets are covered by managed tests, native DXE/S3 simulations, FFS rebuild/resource comparison and static localization checks; physical boards still need cold-boot and S3 readback for both signs.

On 12 December 2026, the X99-F8D Plus with two Xeon E5-2696 v3 processors reported −60 mV Core and −60 mV Cache on both sockets after boot. After one S3 cycle, both sockets reported 0 mV in both domains. The ratio tables still contained ×38, with override disabled before and after S3. A scalar workload saturating both sockets after resume measured approximately 2.99 GHz. The Windows power plan allowed a 100% processor state. This run verified offset readback and S3 behavior. Long-term stability remains unverified.
