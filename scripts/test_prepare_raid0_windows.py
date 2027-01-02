#!/usr/bin/env python3
"""Safety and parser regression tests for Prepare-Raid0Windows.ps1."""
from __future__ import annotations

import shutil
import subprocess
import tempfile
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "scripts" / "Prepare-Raid0Windows.ps1"
POWERSHELL = shutil.which("powershell") or shutil.which("powershell.exe")


def run_ps(*arguments: str, timeout: int = 60) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [POWERSHELL, "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", *arguments],
        cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=timeout)


def main() -> int:
    if not SCRIPT.is_file():
        raise SystemExit("VALIDATION FAILED: Prepare-Raid0Windows.ps1 is missing")
    if not POWERSHELL:
        raise SystemExit("VALIDATION FAILED: Windows PowerShell is required")
    source = SCRIPT.read_text(encoding="utf-8")
    for forbidden in ("diskpart", "Format-Volume", "Clear-Disk", "Remove-Partition", "Initialize-Disk",
                      "New-Partition", "bcdedit"):
        if forbidden.lower() in source.lower():
            raise SystemExit(f"VALIDATION FAILED: script must not manipulate disks or boot configuration: {forbidden}")
    if "Get-AuthenticodeSignature" not in source or "Invalid" not in source and "Valid" not in source:
        raise SystemExit("VALIDATION FAILED: Authenticode verification is not implemented")

    # Parse the script with the real PowerShell parser.
    parse = (
        "$errors=$null; [System.Management.Automation.Language.Parser]::ParseFile("
        f"'{str(SCRIPT)}',[ref]$null,[ref]$errors) | Out-Null; "
        "if($errors.Count){ $errors | ForEach-Object { Write-Error $_.Message }; exit 1 }")
    result = run_ps("-Command", parse)
    if result.returncode != 0:
        raise SystemExit(f"VALIDATION FAILED: PowerShell parse failed: {result.stderr or result.stdout}")

    with tempfile.TemporaryDirectory(prefix="raid0-windows-test-") as directory:
        driver_dir = Path(directory) / "driver"
        driver_dir.mkdir()
        (driver_dir / "iaStorAC.inf").write_text("[Version]\nProvider=Intel\n", encoding="utf-8")
        (driver_dir / "iaStorAC.sys").write_bytes(b"unsigned test driver placeholder")
        (driver_dir / "iaStorAC.cat").write_bytes(b"unsigned test catalog placeholder")

        # Unsigned test package must be rejected before any installation action.
        result = run_ps("-File", str(SCRIPT), "-DriverDirectory", str(driver_dir), "-VerifyOnly")
        output = (result.stdout or "") + (result.stderr or "")
        if result.returncode == 0 or "Authenticode signature is not valid" not in output:
            raise SystemExit(f"VALIDATION FAILED: unsigned driver was not rejected:\n{output}")

        # Conflicting action switches must fail before verification or modification.
        result = run_ps("-File", str(SCRIPT), "-DriverDirectory", str(driver_dir), "-VerifyOnly", "-InstallOnline")
        output = (result.stdout or "") + (result.stderr or "")
        if result.returncode == 0 or "VerifyOnly cannot be combined" not in output:
            raise SystemExit(f"VALIDATION FAILED: conflicting switches were not rejected:\n{output}")

        # Missing directory must fail closed.
        result = run_ps("-File", str(SCRIPT), "-DriverDirectory", str(Path(directory) / "missing"), "-VerifyOnly")
        if result.returncode == 0:
            raise SystemExit("VALIDATION FAILED: missing driver directory was not rejected")

    print("PASS: Prepare-Raid0Windows.ps1 parser, safety and signature-rejection tests")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as error:
        print(f"RAID0 WINDOWS SCRIPT VALIDATION FAILED: {error}", file=sys.stderr)
        raise SystemExit(1)
