#!/usr/bin/env python3
"""Verify bundled vendor resources and compare locally built UEFI FFS with embedded copies."""
from __future__ import annotations

import argparse
import hashlib
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
FIRMWARE = ROOT / "src/XeonV3Control.Core/Firmware"
BUILD_DRIVER = ROOT / "firmware/TurboCheckDxe/build_driver.py"
BUILD_PEIM = ROOT / "firmware/TurboS3Pei/build_peim.py"
RAID0_FFS = "src/XeonV3Control.Core/Firmware/Raid0/XeonV3Raid0.ffs"
RAID0_FFS_SHA256 = "DA523814DECB6C5A2AFE9F149F8ACF7B15B28F8F46C087050E253738CE92845F"
NVUNLOCK_SHA256 = {
    "src/XeonV3Control.Core/Firmware/NvUnlock/NvUnlockDxe.ffs":
        "AA41D209658B5C1CED1388B6CAE81CD0F00A088AB5DB6FB4C68233459F18AD5D",
    "third_party/nv-uu/BOOTX64.EFI":
        "C1530CE3368BF8EAEED102B04A52AE08F01097D2F79943904AD3BBEED1AF3F47",
    "third_party/nv-uu/assets-x86_64-windows.exe":
        "400BC25DDA024B0197DCA41904CC1A30B055BB3634A1F484FD1F37FCE4530EF9",
    "third_party/nv-uu/make-usbroot.ps1":
        "F16437DC3E75608B4D90EF53717CBE7BBA30B6403EFD2364E8493A999448431C",
}
NVME_SHA256 = {
    # WinRAID guide "NvmExpressDxe_5.ffs" (full EDK2/Clover NvmExpressDxe, BSD-2-Clause-Patent).
    "src/XeonV3Control.Core/Firmware/Nvme/NvmExpressDxe_5.ffs":
        "33454439907BC0CD2E9A57FE716C41A3E492481EAD63279D95F44FFFC2A8BC8E",
}


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


def verify_pinned_resources(pins: dict[str, str], label: str) -> None:
    for relative, expected in pins.items():
        actual = sha256((ROOT / relative).read_bytes())
        if actual != expected:
            raise RuntimeError(f"{relative}: SHA-256 mismatch (expected {expected}, got {actual})")
        print(f"PASS {label}: {relative} SHA-256 {actual}")


def verify_nvunlock_resources() -> None:
    verify_pinned_resources(NVUNLOCK_SHA256, "NvUnlock")


def verify_nvme_resources() -> None:
    verify_pinned_resources(NVME_SHA256, "NVMe")
    license_text = (ROOT / "src/XeonV3Control.Core/Firmware/Nvme/LICENSE.txt").read_text(encoding="utf-8")
    for token in ("NvmExpressDxe_5.ffs", "33454439907BC0CD2E9A57FE716C41A3E492481EAD63279D95F44FFFC2A8BC8E",
                  "5BE3BDF4-53CF-46A3-A6A9-73C34A6E5EE3", "BSD-2-Clause-Patent", "winraid.level1techs.com"):
        if token not in license_text:
            raise RuntimeError(f"NVMe provenance file is missing {token!r}")
    print("PASS NVMe: provenance and BSD-2-Clause-Patent license text present")


def verify_raid0_pin() -> None:
    path = ROOT / RAID0_FFS
    if not path.is_file():
        raise RuntimeError(f"missing embedded RAID0 driver: {RAID0_FFS}")
    actual = sha256(path.read_bytes())
    if actual != RAID0_FFS_SHA256:
        raise RuntimeError(
            f"{RAID0_FFS}: SHA-256 mismatch (expected {RAID0_FFS_SHA256}, got {actual}); "
            "rebuild the FFS from firmware/Raid0Dxe and update RAID0_FFS_SHA256 after review")
    print(f"PASS Raid0 pin: {RAID0_FFS} SHA-256 {actual}")


def run(command: list[str], env: dict[str, str] | None = None) -> None:
    result = subprocess.run(command, cwd=ROOT, env=env, check=False)
    if result.returncode != 0:
        raise RuntimeError(f"command failed ({result.returncode}): {' '.join(command)}")


def resolve_tool(value: str | None, name: str) -> Path:
    candidate = value or shutil.which(name)
    if not candidate:
        raise RuntimeError(f"Required tool not found in PATH: {name}")
    path = Path(candidate).resolve()
    if not path.exists():
        raise RuntimeError(f"Required tool not found: {candidate}")
    return path


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--clang")
    parser.add_argument("--lld-link", dest="lld")
    parser.add_argument("--vendor-only", action="store_true", help="Verify pinned NvUnlock and NVMe resources without a C toolchain")
    args = parser.parse_args()

    verify_nvunlock_resources()
    verify_raid0_pin()
    verify_nvme_resources()
    if args.vendor_only:
        return 0

    clang = resolve_tool(args.clang, "clang")
    lld = resolve_tool(args.lld, "lld-link")

    with tempfile.TemporaryDirectory(prefix="verify-firmware-resources-") as directory:
        temp = Path(directory)
        expected: list[tuple[str, Path, Path]] = []

        for driver, relative in (
            ("smartfan", "SmartFan/XeonV3SmartFan.ffs"),
            ("check", "TurboCheck/XeonV3TurboCheck.ffs"),
            ("unlock", "TurboUnlock/XeonV3TurboUnlock.ffs"),
            ("raid0", "Raid0/XeonV3Raid0.ffs"),
        ):
            built = temp / Path(relative).name
            run([
                sys.executable, str(BUILD_DRIVER),
                "--driver", driver,
                "--clang", str(clang),
                "--lld-link", str(lld),
                "--output-dir", str(temp / driver),
                "--ffs-output", str(built),
            ])
            expected.append((f"driver:{driver}", built, FIRMWARE / relative))

        for relocated, relative in (
            (False, "TurboUnlock/XeonV3TurboS3Pei.ffs"),
            (True, "TurboUnlock/XeonV3TurboS3PeiReloc.ffs"),
        ):
            built = temp / Path(relative).name
            command = [
                sys.executable, str(BUILD_PEIM),
                "--clang", str(clang),
                "--lld-link", str(lld),
                "--ffs-output", str(built),
            ]
            if relocated:
                command.append("--reloc")
            run(command)
            expected.append((f"s3pei:{'reloc' if relocated else 'fixed'}", built, FIRMWARE / relative))

        failures = 0
        for label, built, embedded in expected:
            built_bytes = built.read_bytes()
            embedded_bytes = embedded.read_bytes()
            if built_bytes == embedded_bytes:
                print(f"PASS {label}: {embedded.relative_to(ROOT)} {len(embedded_bytes)} bytes SHA-256 {sha256(embedded_bytes)}")
            else:
                failures += 1
                print(
                    f"FAIL {label}: {embedded.relative_to(ROOT)} differs from rebuilt source\n"
                    f"  embedded: {len(embedded_bytes)} bytes SHA-256 {sha256(embedded_bytes)}\n"
                    f"  rebuilt:  {len(built_bytes)} bytes SHA-256 {sha256(built_bytes)}",
                    file=sys.stderr,
                )

    if failures:
        print(f"FAIL: {failures} embedded firmware resource(s) are stale", file=sys.stderr)
        return 1
    print(f"PASS: {len(expected)} locally-built firmware resources match their sources")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as error:
        print(f"FIRMWARE RESOURCE VERIFICATION FAILED: {error}", file=sys.stderr)
        raise SystemExit(1)
