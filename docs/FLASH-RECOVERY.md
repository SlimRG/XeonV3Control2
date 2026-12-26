# Recovery after a failed BIOS flash

The app keeps a verified backup of the BIOS region (and, for a full SPI read, the whole
flash), but a backup is only useful if there is a procedure to put it back. This is that
procedure: soft recovery through the app, hard recovery with an external programmer, the
dual-BIOS path, and the check that a saved dump really re-flashes.

## What the backup is

- **BIOS-region backup:** the app reads the BIOS region (twice, SHA-256 compared) before any
  write. The Save page and the system read keep the verified image.
- **Full SPI backup:** a `FullSpi` system dump contains Descriptor + BIOS + ME + GbE + PDR.
  This is the only backup that can restore a corrupted Descriptor.
- **Partial SPI:** unavailable regions are `FF` placeholders — **not** a complete backup. The
  UI labels it; treat it as BIOS-region-only for recovery.
- The temporary dump lives in the protected per-session `ProgramData` directory and is removed
  on normal exit, so **copy the backup out** of the session directory before relying on it.

## Recovery levels

### Level 1 — soft recovery (the board still boots)

The board powers on and the app runs; only the BIOS region is suspect.

1. Boot Windows, run `XeonV3Control2.exe` elevated.
2. Open the saved backup image (the verified BIOS-region or full-SPI file).
3. **Save → flash** the BIOS region. The preflight re-checks platform, FRAP/PR0–PR4, block
   erase size and current/target compatibility; only differing 4 KiB sectors are programmed;
   the final SHA-256 of the whole BIOS region is verified.
4. Reboot and confirm the board posts.

> Reboot before flashing if `BIOS_CNTL.SMM_BWP=1` (SMM re-arms it after an S3 resume). Never
> clear SMM_BWP manually.

### Level 2 — hard recovery (CH341A external programmer)

The board does not boot, or the Descriptor is corrupted. An external programmer writes the
SPI chip directly, bypassing the (dead) firmware.

**Hardware:**

- **CH341A** USB programmer (the common black/blue one) — 3.3 V logic preferred; the blue
  24/25-series boards run the flash at 5 V on VCC, so use a **3.3 V level shifter** or the
  CH341A with the VCC selection jumper set to 3.3 V for 1.8/3.3 V flashes.
- **SOIC-8 test clip** (POD-8 / test hook) clamped onto the SPI flash, **or** desolder /
  use a SOP-8 clip. In-circuit programming works but the board's own flash controller can
  contend; if reads are unstable, power the board from the clip only (battery/USB, board off).
- **Optional dual-BIOS switch** or a second flash chip (see Level 3).

**Wiring (SOIC-8, typical 25-series pinout):**

| Pin | Name | CH341A |
| --- | --- | --- |
| 1 | CS# | pin 2 (CS) |
| 2 | SO / MISO | pin 7 (DO) |
| 3 | WP# | pin 1 (VCC) via 4.7–10 kΩ, or pin 7 |
| 4 | GND | pin 8 / GND |
| 5 | SI / MOSI | pin 5 (DI) |
| 6 | SCLK | pin 3 (SK) |
| 7 | HOLD# | pin 1 (VCC) via 4.7–10 kΩ |
| 8 | VCC | pin 4 / VCC (3.3 V) |

**Procedure:**

1. Clip onto the flash; connect CH341A to USB. Board **powered from the clip** (or off).
2. Open **ASProgrammer** / **flashrom** / **NeoProgrammer**. Detect the chip
   (e.g. `W25Q128`, `MX25L12873`, `GD25Q64`).
3. **Read** the full SPI (or the BIOS region) **twice**; compare SHA-256. Two matching reads
   are the baseline.
4. **Erase** (full chip or BIOS region) → **write** the backup → **verify** (read-back compare).
5. Re-compare the written region against the backup SHA-256.
6. Remove the clip, boot, confirm the post.

> `flashrom` example:
> ```powershell
> flashrom -p ch341a_spi -r before.bin          # read
> flashrom -p ch341a_spi -r before2.bin         # read again, compare
> fc /b before.bin before2.bin                  # must be identical
> flashrom -p ch341a_spi -w backup.bin          # write
> flashrom -p ch341a_spi -r after.bin           # verify
> fc /b backup.bin after.bin                    # must be identical
> ```

### Level 3 — dual BIOS

Boards with a **dual-BIOS** switch (or two flash chips) carry a golden/backup image:

1. Set the BIOS switch to the **backup** position (or boot the secondary chip).
2. The board posts from the golden image.
3. Flash the primary chip from the running system (Level 1) or from the golden image's
   flash utility.
4. Return the switch to the primary position and reboot.

> If the board has no switch but two chips, the secondary is reached with the CH341A clip on
> that chip, or by a vendor recovery jumper (often a "BIOS recovery" header or a jumpered
> CS# swap).

## Verifying a saved dump really re-flashes

A backup is only trustworthy if it has been proven to write back. Do this **once per backup**
before relying on it:

1. **Read** the current flash (or the region) with the CH341A → `current.bin`.
2. **Write** the saved backup → `flashrom -w backup.bin`.
3. **Read back** → `after.bin`.
4. **Compare:** `after.bin` SHA-256 == `backup.bin` SHA-256, and the BIOS region of
   `after.bin` == the saved BIOS region.
5. **Boot** and confirm the post + the app re-reads the same SHA-256.

The app's own write path already does steps 3–5 internally (per-sector read-back + final
whole-region SHA-256), so a successful app flash is self-verifying. The CH341A path is the
independent cross-check for a board that will not boot.

## Checklist

- [ ] Backup copied **out** of the protected session directory.
- [ ] Backup is a **full SPI** dump (Descriptor restorable) or an explicitly labeled
      BIOS-region backup.
- [ ] Two matching reads of the current flash before any write.
- [ ] CH341A + SOIC-8 clip ready; 3.3 V logic confirmed.
- [ ] Dual-BIOS switch position noted (if present).
- [ ] After recovery: read-back SHA-256 == backup SHA-256.
- [ ] Board posts; the app re-reads the same SHA-256.

## Related

- `docs/DRIVER-RESEARCH.md` — the SPI read/write transport and its boundaries.
- `docs/VALIDATION.md` — the SPI write contract (preflight, per-erase re-check, SMM_BWP).
- The Save page — BitLocker preflight and the flash confirmation.
