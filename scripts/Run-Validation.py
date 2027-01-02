#!/usr/bin/env python3
"""Build only a local candidate, never access the physical BIOS."""
from __future__ import annotations
import argparse
import contextlib
import os
from pathlib import Path
import shutil
import sys
import tempfile
import time
from process_runner import run_command, duration

ROOT = Path(__file__).resolve().parents[1]

def tool(name):
    path = shutil.which(name)
    if not path:
        raise RuntimeError(f'Required tool not found in PATH: {name}')
    return path

def run(label, *args, timeout=300, heartbeat=10):
    run_command(label, args, cwd=ROOT, timeout=timeout, heartbeat=heartbeat)

def native_tests(clang, temp):
    source = ROOT/'firmware/TurboUnlockDxe/TurboUnlockDxe.test.c'
    exe = temp/'turbo-unlock.exe'
    label = 'Native TurboUnlock'
    run(label + ' form', sys.executable, source.with_name('build_setup_form.py'), temp/'SetupFormData.h')
    run(label + ' compile', clang, '-std=c11', '-Wall', '-Wextra', '-Werror', '-I', temp, source, ROOT/'firmware/TurboUnlockDxe/qrcodegen/qrcodegen.c', '-o', exe)
    run(label + ' test', exe)
    exe = temp/'legacy-routing.exe'
    run('Native legacy routing compile', clang, '-std=c11', '-Wall', '-Wextra', '-Werror', '-Wno-int-to-pointer-cast', '-Wno-void-pointer-to-int-cast', ROOT/'tests/LegacyFixtures/TpmPeiObserver/tests/routing_test.c', '-o', exe)
    run('Native legacy routing test', exe)
    exe = temp/'turbo-s3.exe'
    run('Native S3 PEIM compile', clang, '-std=c11', '-Wall', '-Wextra', '-Werror',
        ROOT/'firmware/TurboS3Pei/TurboS3Pei.test.c', '-o', exe)
    run('Native S3 PEIM test', exe)
    exe = temp/'smart-fan.exe'
    run('Native SmartFan compile', clang, '-std=c11', '-Wall', '-Wextra', '-Werror',
        ROOT/'firmware/SmartFanDxe/SmartFanDxe.test.c', '-o', exe)
    run('Native SmartFan test', exe)
    exe = temp/'post-code-log.exe'
    run('Native PostCodeLog compile', clang, '-std=c11', '-Wall', '-Wextra', '-Werror',
        ROOT/'firmware/PostCodeLog/PostCodeLog.test.c', '-o', exe)
    run('Native PostCodeLog test', exe)
    exe = temp/'raid0-dxe.exe'
    run('Native Raid0Dxe compile', clang, '-std=c11', '-Wall', '-Wextra', '-Werror',
        ROOT/'firmware/Raid0Dxe/Raid0Dxe.test.c', '-o', exe)
    run('Native Raid0Dxe test', exe)

@contextlib.contextmanager
def validation_lock():
    path = os.environ.get('XEON_VALIDATION_LOCK')
    if not path:
        yield
        return
    # Hold a second OS-backed lock for the entire validation subprocess lifetime.
    with open(path, 'a+b') as f:
        f.seek(0, 2)
        if f.tell() == 0:
            f.write(b'0'); f.flush()
        f.seek(0)
        if os.name == 'nt':
            import msvcrt
            msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--rebuild', action='append', choices=('smartfan', 'check', 'unlock', 'raid0', 's3pei', 's3pei-reloc'), default=[])
    p.add_argument('--verify-resources', action='store_true', help='Rebuild local firmware FFS in a temporary directory and compare with embedded resources')
    p.add_argument('--native-only', action='store_true', help='Run static and native tests only; no Windows release')
    a = p.parse_args()
    if not a.native_only and os.name != 'nt':
        raise RuntimeError('WinUI release validation requires Windows')
    clang = tool('clang')
    if not a.native_only:
        import ctypes
        if not ctypes.windll.shell32.IsUserAnAdmin():
            raise RuntimeError('Administrator rights required for WinUI tests (Windows error 740). Start the updated apply_last_zip.py and confirm UAC. No build or install was started.')
        pwsh = tool('pwsh'); tool('dotnet')
        print('[PREFLIGHT PASS] Elevated Windows process; UI tests remain mandatory.', flush=True)
    if a.rebuild or a.verify_resources:
        lld = tool('lld-link')
    started = time.monotonic()
    os.environ['XEON_VALIDATION_PYTHON'] = sys.executable
    with tempfile.TemporaryDirectory(prefix='xeon-validation-') as directory:
        temp = Path(directory)
        total = 3 if a.native_only else 4
        print(f'[1/{total}] Static validation and process runner regression tests', flush=True)
        run('Process runner regression tests', sys.executable, ROOT/'scripts/test_process_runner.py')
        run('RAID0 Windows preparation script tests', sys.executable, ROOT/'scripts/test_prepare_raid0_windows.py')
        run('Static integration validation', sys.executable, ROOT/'scripts/Validate-Static.py')
        print(f'[2/{total}] UEFI resource rebuild', flush=True)
        drivers = list(dict.fromkeys(a.rebuild))
        if not drivers:
            print('[SKIP] UEFI rebuild: using the existing embedded resources', flush=True)
        for index, driver in enumerate(drivers, 1):
            if driver in ('s3pei', 's3pei-reloc'):
                command = [sys.executable, ROOT/'firmware/TurboS3Pei/build_peim.py',
                           '--clang', clang, '--lld-link', lld]
                if driver == 's3pei-reloc':
                    command.append('--reloc')
                run(f'UEFI {index}/{len(drivers)} {driver}', *command)
            else:
                run(f'UEFI {index}/{len(drivers)} {driver}', sys.executable, ROOT/'firmware/TurboCheckDxe/build_driver.py', '--driver', driver, '--clang', clang, '--lld-link', lld, '--output-dir', temp/driver)
        if a.verify_resources:
            run('Embedded firmware resource verification', sys.executable, ROOT/'scripts/Verify-FirmwareResources.py',
                '--clang', clang, '--lld-link', lld)
        print(f'[3/{total}] Native C regression tests', flush=True)
        native_tests(clang, temp)
        if not a.native_only:
            ps = [pwsh, '-NoLogo', '-NoProfile', '-NonInteractive', '-File']
            print(f'[4/{total}] .NET tests, release build, WinUI smoke tests and publish', flush=True)
            run('Release pipeline', *ps, ROOT/'scripts/Build-Release.ps1',
                '-SmokeImage', ROOT/'tests/8DPV11.bin', timeout=9600, heartbeat=30)
    print(f'PASS: validation pipeline | total elapsed {duration(time.monotonic() - started)}', flush=True)
    return 0

if __name__ == '__main__':
    try:
        with validation_lock():
            sys.exit(main())
    except Exception as exc:
        print(f'VALIDATION FAILED: {exc}', file=sys.stderr)
        sys.exit(1)
