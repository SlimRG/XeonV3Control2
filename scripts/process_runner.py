#!/usr/bin/env python3
"""Stream child output and report elapsed time without interpreting it as progress."""
from __future__ import annotations

import argparse
import os
import signal
import subprocess
import sys
import time
from pathlib import Path


def duration(seconds: float) -> str:
    seconds = max(0, int(seconds))
    return f'{seconds // 3600:02d}:{seconds // 60 % 60:02d}:{seconds % 60:02d}'


def stop_tree(proc: subprocess.Popen) -> None:
    if proc.poll() is not None:
        return
    if os.name == 'nt':
        try:
            subprocess.run(['taskkill', '/PID', str(proc.pid), '/T', '/F'],
                           stdin=subprocess.DEVNULL, timeout=15, check=False)
        except (OSError, subprocess.TimeoutExpired):
            pass
    else:
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
    if proc.poll() is None:
        proc.kill()
    proc.wait(timeout=15)


def run_command(label: str, args, *, cwd=None, timeout: float, heartbeat: float = 10) -> None:
    if not args or timeout <= 0 or heartbeat <= 0:
        raise ValueError('A command and positive timeout/heartbeat are required')
    args = [str(a) for a in args]
    started = time.monotonic()
    print(f'\n[START] {label} | time limit {duration(timeout)}', flush=True)
    print('>>> ' + subprocess.list2cmdline(args), flush=True)
    env = dict(os.environ, PYTHONUNBUFFERED='1', PYTHONUTF8='1', DOTNET_CLI_UI_LANGUAGE='en-US', VSLANG='1033')
    proc = subprocess.Popen(args, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
                            start_new_session=(os.name != 'nt'))
    try:
        while True:
            elapsed = time.monotonic() - started
            remaining = timeout - elapsed
            if remaining <= 0:
                if proc.poll() is not None:
                    break
                raise subprocess.TimeoutExpired(args, timeout)
            try:
                proc.wait(timeout=min(heartbeat, remaining))
                break
            except subprocess.TimeoutExpired:
                elapsed = time.monotonic() - started
                if elapsed >= timeout:
                    raise subprocess.TimeoutExpired(args, timeout)
                print(f'[RUNNING] {label} | elapsed {duration(elapsed)} / limit {duration(timeout)} | PID {proc.pid}', flush=True)
        if proc.returncode != 0:
            raise subprocess.CalledProcessError(proc.returncode, args)
    except BaseException as exc:
        reason = 'TIMEOUT' if isinstance(exc, subprocess.TimeoutExpired) else 'FAILED'
        print(f'[{reason}] {label} | elapsed {duration(time.monotonic() - started)} | {exc}', file=sys.stderr, flush=True)
        stop_tree(proc)
        raise
    print(f'[PASS] {label} | elapsed {duration(time.monotonic() - started)}', flush=True)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--label', required=True)
    parser.add_argument('--timeout', required=True, type=float)
    parser.add_argument('--heartbeat', default=10, type=float)
    parser.add_argument('command', nargs=argparse.REMAINDER)
    a = parser.parse_args()
    command = a.command[1:] if a.command[:1] == ['--'] else a.command
    try:
        run_command(a.label, command, cwd=Path(__file__).resolve().parents[1], timeout=a.timeout, heartbeat=a.heartbeat)
    except (Exception, KeyboardInterrupt):
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
