#!/usr/bin/env python3
"""Rebuild locally-authored UEFI FFS resources and compare them with embedded copies."""
from __future__ import annotations

import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
FIRMWARE = ROOT / "src/XeonV3Control.Core/Firmware"
BUILD_DRIVER = ROOT / "firmware/TurboCheckDxe/build_driver.py"
BUILD_PEIM = ROOT / "firmware/TurboS3Pei/build_peim.py"


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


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
    args = parser.parse_args()

    clang = resolve_tool(args.clang, "clang")
    lld = resolve_tool(args.lld, "lld-link")
    peim_env = os.environ.copy()
    peim_env["PATH"] = str(clang.parent) + os.pathsep + peim_env.get("PATH", "")
    if lld.parent != clang.parent:
        peim_env["PATH"] = str(lld.parent) + os.pathsep + peim_env["PATH"]

    with tempfile.TemporaryDirectory(prefix="verify-firmware-resources-") as directory:
        temp = Path(directory)
        expected: list[tuple[str, Path, Path]] = []

        for driver, relative in (
            ("smartfan", "SmartFan/XeonV3SmartFan.ffs"),
            ("check", "TurboCheck/XeonV3TurboCheck.ffs"),
            ("unlock", "TurboUnlock/XeonV3TurboUnlock.ffs"),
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
            command = [sys.executable, str(BUILD_PEIM), "--ffs-output", str(built)]
            if relocated:
                command.append("--reloc")
            run(command, env=peim_env)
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
