#!/usr/bin/env python3
"""Transactional full-source updates for XeonV3Control2. Python 3.10+, standard library only."""
from __future__ import annotations

import argparse
import contextlib
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import subprocess
import sys
import time
import uuid
import zipfile

PROJECT = 'XeonV3Control2'
SCHEMA = 1
STATE = '.patch-state.json'
MANIFEST = 'patch-manifest.json'
PROTECTED = {'patches', 'publish', 'artifacts', '.git', '.vs', STATE, MANIFEST}
GENERATED = {'bin', 'obj', '__pycache__', '.vs', '.git', 'out', 'artifacts', 'publish', 'buildcheck'}
REQUIRED = {'XeonV3Control2.sln', 'global.json', 'scripts/Run-Validation.py', 'scripts/Build-Release.ps1', 'scripts/Test-UI.ps1', 'scripts/Validate-Static.py', 'src/XeonV3Control.App/XeonV3Control.App.csproj', 'tests/XeonV3Control.Tests/XeonV3Control.Tests.csproj', 'firmware/TurboCheckDxe/build_driver.py'}
MAX_FILES = 20000
MAX_BYTES = 2 * 1024**3
HEX = re.compile(r'[0-9a-f]{64}\Z')

class PatchError(RuntimeError):
    pass

def check(ok, message):
    if not ok:
        raise PatchError(message)

def digest(path):
    with path.open('rb') as f:
        h = hashlib.sha256()
        for chunk in iter(lambda: f.read(1024 * 1024), b''):
            h.update(chunk)
        return h.hexdigest()

def exists(path):
    return os.path.lexists(path)

def safe_node(path):
    if exists(path):
        st = path.lstat()
        check(not stat.S_ISLNK(st.st_mode) and not (getattr(st, 'st_file_attributes', 0) & 0x400), f'Symlink/reparse point refused: {path}')
        check(stat.S_ISREG(st.st_mode) or stat.S_ISDIR(st.st_mode), f'Special file refused: {path}')

def remove(path):
    if exists(path):
        safe_node(path)
        if path.is_dir():
            shutil.rmtree(path)
        else:
            path.unlink()

def atomic_json(path, value):
    temp = path.with_name(path.name + '.tmp')
    safe_node(temp)
    with temp.open('w', encoding='utf-8', newline='\n') as f:
        json.dump(value, f, ensure_ascii=False, indent=2, sort_keys=True)
        f.write('\n')
        f.flush()
        os.fsync(f.fileno())
    os.replace(temp, path)

def load_json(path):
    safe_node(path)
    return json.loads(path.read_text(encoding='utf-8'))

def version(value):
    check(type(value) is int and 0 <= value <= 999999999, f'Invalid integer patch version: {value!r}')
    return value

def relative(name):
    check(isinstance(name, str) and 0 < len(name) <= 500 and '\\' not in name, f'Invalid path: {name!r}')
    parts = name.split('/')
    for p in parts:
        check(p not in ('', '.', '..') and not p.endswith((' ', '.')) and not any(c in '<>:"|?*' or ord(c) < 32 for c in p), f'Unsafe path: {name!r}')
        check(not re.fullmatch(r'(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])', p.split('.')[0], re.I), f'Reserved Windows path: {name!r}')
    return PurePosixPath(name)

def source_path(name):
    p = relative(name)
    check(p.parts[0].casefold() not in {x.casefold() for x in PROTECTED}, f'Protected path: {name}')
    check(not any(part.casefold() in GENERATED for part in p.parts[:-1]) and not p.name.lower().endswith(('.pyc', '.user')), f'Generated file in snapshot: {name}')
    return p

def unique_paths(names):
    # All parent directory spellings must agree on Windows, too.
    spellings = {}
    files = set()
    for name in names:
        p = source_path(name)
        for i in range(1, len(p.parts) + 1):
            prefix = '/'.join(p.parts[:i]); folded = prefix.casefold()
            check(folded not in spellings or spellings[folded] == prefix, f'Case collision: {prefix}')
            spellings[folded] = prefix
        check(name not in files, f'Duplicate path: {name}')
        files.add(name)
    for name in files:
        check(not any(parent.as_posix() in files for parent in PurePosixPath(name).parents if parent.as_posix() != '.'), f'File/directory collision: {name}')

def validate_manifest(m):
    check(isinstance(m, dict) and m.get('schema') == SCHEMA and m.get('project') == PROJECT and m.get('kind') == 'full-source', 'Invalid manifest/project/schema')
    base = version(m.get('base_version')); target = version(m.get('version'))
    check(target > base, 'Version must increase')
    files = m.get('files')
    check(isinstance(files, dict) and 0 < len(files) <= MAX_FILES, 'Invalid file inventory')
    unique_paths(files)
    check(REQUIRED <= files.keys(), f'Missing required source files: {sorted(REQUIRED - files.keys())}')
    check(all(isinstance(h, str) and HEX.fullmatch(h) for h in files.values()), 'Invalid SHA-256 in manifest')
    return m

def read_manifest(archive):
    safe_node(archive)
    with zipfile.ZipFile(archive) as z:
        infos = z.infolist()
        check(len(infos) <= MAX_FILES + 1, 'Too many ZIP entries')
        check(sum(i.file_size for i in infos) <= MAX_BYTES, 'ZIP expanded size limit exceeded')
        names = set()
        for i in infos:
            name = i.filename
            check(i.orig_filename == name and name not in names and not i.is_dir(), f'Duplicate, truncated or directory entry: {name!r}')
            names.add(name)
            mode = i.external_attr >> 16
            check(stat.S_IFMT(mode) in (0, stat.S_IFREG) and not (i.external_attr & 0x400), f'Non-regular ZIP member: {name}')
            check(not i.flag_bits & 1, f'Encrypted ZIP member: {name}')
            if name != MANIFEST:
                source_path(name)
        check(MANIFEST in names and z.getinfo(MANIFEST).file_size <= 8 * 1024**2, 'Missing/oversized manifest')
        def no_duplicates(pairs):
            result = {}
            for k, v in pairs:
                check(k not in result, f'Duplicate JSON key: {k}')
                result[k] = v
            return result
        m = validate_manifest(json.loads(z.read(MANIFEST), object_pairs_hook=no_duplicates))
        check(names == set(m['files']) | {MANIFEST}, 'ZIP inventory differs from manifest')
        return m

def extract(archive, m, target):
    check(read_manifest(archive) == m, 'Manifest changed during update')
    target.mkdir(parents=True, exist_ok=False)
    with zipfile.ZipFile(archive) as z:
        for name, expected in sorted(m['files'].items()):
            dest = target.joinpath(*PurePosixPath(name).parts)
            dest.parent.mkdir(parents=True, exist_ok=True)
            with z.open(name) as src, dest.open('xb') as dst:
                shutil.copyfileobj(src, dst, 1024 * 1024)
            check(digest(dest) == expected, f'SHA-256 mismatch: {name}')

def file_inventory(root, names):
    result = {}
    def walk(p):
        safe_node(p)
        if p.is_dir():
            for child in sorted(p.iterdir()):
                if child.name.casefold() not in GENERATED and not child.name.lower().endswith(('.pyc', '.user')):
                    walk(child)
        elif p.is_file():
            name = p.relative_to(root).as_posix(); source_path(name); result[name] = digest(p)
        else:
            raise PatchError(f'Missing source: {p}')
    for name in names:
        walk(root/name)
    unique_paths(result)
    return result

def read_state(root):
    s = load_json(root/STATE)
    check(s.get('schema') == SCHEMA and s.get('project') == PROJECT, 'Invalid installed state')
    version(s.get('version'))
    names = s.get('managed')
    check(isinstance(names, list) and names and len(names) == len(set(names)), 'Invalid managed paths')
    for name in names:
        check(len(source_path(name).parts) == 1, 'Managed paths must be top-level')
    unique_paths(names)
    return s

def top_names(files):
    return sorted({PurePosixPath(p).parts[0] for p in files})

def check_tree(path):
    safe_node(path)
    if path.is_dir():
        for child in path.iterdir():
            check_tree(child)

def firmware_inputs(files):
    builder = 'firmware/TurboCheckDxe/build_driver.py'
    result = {}
    for group, directory in [('check', 'firmware/TurboCheckDxe/'), ('unlock', 'firmware/TurboUnlockDxe/')]:
        result[group] = {p: h for p, h in files.items() if p == builder or (p.startswith(directory) and p.endswith(('.c', '.h', '.S', '.s', '.inc', '.py')) and not p.endswith('.test.c'))}
    return result

@contextlib.contextmanager
def exclusive(path):
    safe_node(path)
    with path.open('a+b') as f:
        f.seek(0, 2)
        if f.tell() == 0:
            f.write(b'0'); f.flush()
        f.seek(0)
        try:
            if os.name == 'nt':
                import msvcrt
                msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as exc:
            raise PatchError('Another update is running') from exc
        try:
            yield
        finally:
            f.seek(0)
            if os.name == 'nt':
                msvcrt.locking(f.fileno(), msvcrt.LK_UNLCK, 1)
            else:
                fcntl.flock(f, fcntl.LOCK_UN)

class Manager:
    def __init__(self, root):
        self.root = root.resolve(); self.home = self.root/'patches'
        self.zips = self.home/'zips'; self.backups = self.home/'backups'; self.logs = self.home/'logs'
        self.work = self.home/'work'; self.tx = self.work/'transaction'; self.stage = self.tx/'candidate'; self.old = self.tx/'previous'; self.journal = self.tx/'journal.json'
        for p in (self.home, self.zips, self.backups, self.logs, self.work, self.tx):
            safe_node(p); p.mkdir(exist_ok=True)

    def queue(self, installed):
        entries = []
        for path in self.zips.iterdir():
            if path.suffix.lower() == '.zip':
                m = read_manifest(path); entries.append((path, m))
        entries.sort(key=lambda pair: pair[1]['version'])
        newer = [(path, m) for path, m in entries if m['version'] > installed]
        if not newer:
            for path, m in entries:
                print(f'[SKIP] {path.name}: v{m["version"]:06d} already installed or superseded; ZIP retained.', flush=True)
            return []
        target = newer[-1][1]['version']
        latest = [(path, m) for path, m in newer if m['version'] == target]
        check(len(latest) == 1, f'Ambiguous update: multiple ZIPs for v{target:06d}; keep only one.')
        selected = latest[0]
        for path, m in entries:
            if path != selected[0]:
                print(f'[SKIP] {path.name}: superseded by v{target:06d}; ZIP retained.', flush=True)
        # Schema 1 full-source snapshots contain the complete managed source tree.
        # base_version records the author's baseline, not a delta prerequisite.
        print(f'[SELECT] {selected[0].name}: v{installed:06d} -> v{target:06d} '
              f'(full snapshot; author base v{selected[1]["base_version"]:06d})', flush=True)
        return [selected]

    def logdir(self, target):
        path = self.logs/f'{time.strftime("%Y%m%d-%H%M%S")}-v{target:06d}-{uuid.uuid4().hex[:8]}'
        path.mkdir(); return path

    def build(self, changed, log):
        cmd = [sys.executable, '-u', str(self.stage/'scripts/Run-Validation.py')]
        for group in changed:
            cmd.extend(['--rebuild', group])
        env = dict(os.environ, PYTHONUNBUFFERED='1', PYTHONUTF8='1', XEON_VALIDATION_LOCK=str(self.work/'validation.lock'))
        # Redirect child output to a file as well as the terminal. No shell interpolation.
        with (log/'validation.log').open('w', encoding='utf-8', errors='replace') as f:
            f.write('COMMAND: ' + repr(cmd) + '\n'); f.flush()
            proc = subprocess.Popen(cmd, cwd=self.stage, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding='utf-8', errors='replace')
            try:
                for line in proc.stdout:
                    f.write(line); f.flush(); print(line, end='', flush=True)
                rc = proc.wait()
            except BaseException:
                # Terminate the Windows validation process tree on Ctrl+C, not just its wrapper.
                if proc.poll() is None:
                    if os.name == 'nt':
                        subprocess.run(['taskkill', '/PID', str(proc.pid), '/T', '/F'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False)
                    if proc.poll() is None:
                        proc.kill()
                proc.wait()
                raise
            finally:
                proc.stdout.close()
        check(rc == 0, f'Validation failed, exit {rc}; see {log}')
        pub = self.stage/'publish'
        check(pub.is_dir() and len(list(pub.iterdir())) == 1 and (pub/'XeonV3Control2.exe').is_file() and (pub/'XeonV3Control2.exe').stat().st_size > 0, 'Expected single-file publish missing')

    def clean_stage(self, log):
        artifacts = self.stage/'artifacts'
        if artifacts.exists():
            check_tree(artifacts); shutil.copytree(artifacts, log/'artifacts', dirs_exist_ok=True); remove(artifacts)
        for p in sorted(self.stage.rglob('*'), key=lambda x: len(x.parts), reverse=True):
            if p.exists() and (p.name.casefold() in GENERATED - {'publish'} or p.name.lower().endswith(('.pyc', '.user'))):
                remove(p)

    def recover(self):
        if not self.journal.exists():
            # No live source changes can precede the durable journal.
            remove(self.tx); self.tx.mkdir(); return
        j = load_json(self.journal)
        for name in j['old'] + j['new']:
            check(len(relative(name).parts) == 1 and (name in (STATE, 'publish') or source_path(name)), 'Invalid transaction path')
        if j['status'] == 'committed':
            self.finalize(j); return
        check(j['status'] == 'installing', 'Unknown transaction status; manual inspection required')
        print('Recovering previous source and publish...', flush=True)
        old_names = set(j['old'])
        for name in reversed(j['new']):
            dest = self.root/name; candidate = self.stage/name
            if (self.old/name).exists() or name not in old_names:
                if exists(dest) and not exists(candidate):
                    dest.rename(candidate)
        for name in reversed(j['old']):
            original = self.old/name; dest = self.root/name
            if exists(original):
                check(not exists(dest), f'Rollback collision at {dest}; backup retained')
                original.rename(dest)
        for name in j['old']:
            check(exists(self.root/name), f'Rollback incomplete: {name}; journal retained')
        for name in set(j['new']) - set(j['old']):
            check(not exists(self.root/name), f'Unexpected new item after rollback: {name}; journal retained')
        remove(self.tx); self.tx.mkdir()

    def finalize(self, j):
        backup_name = j['backup']
        check(re.fullmatch(r'v\d+-[0-9a-f]{32}', backup_name), 'Invalid backup name')
        backup = self.backups/backup_name
        if self.old.exists():
            check(not backup.exists(), 'Backup already exists')
            self.old.rename(backup)
        check(backup.is_dir(), 'Committed backup missing')
        check(read_state(self.root)['version'] == j['target_version'], 'Committed version mismatch; backup retained')
        check((self.root/'publish/XeonV3Control2.exe').is_file(), 'Committed publish missing; backup retained')
        if j['archive'] is not None:
            name = j['archive']; check(len(relative(name).parts) == 1, 'Invalid archive name')
            path = self.zips/name
            if exists(path):
                safe_node(path)
                if digest(path) == j['archive_hash']:
                    path.unlink()
                else:
                    print(f'Archive changed; retained: {path}', flush=True)
        remove(self.tx); self.tx.mkdir()
        ordered = sorted((p for p in self.backups.iterdir() if p.is_dir() and re.fullmatch(r'v\d+-[0-9a-f]{32}', p.name)), key=lambda p: p.stat().st_mtime_ns, reverse=True)
        retained = set()
        for path in ordered:
            backup_version = int(path.name.split('-')[0][1:])
            if backup_version not in retained and len(retained) < 3:
                retained.add(backup_version)
            else:
                try:
                    remove(path)
                except OSError as exc:
                    print(f'Warning: could not prune backup {path}: {exc}', flush=True)

    def commit(self, old_state, new_state, archive, archive_hash):
        old_names = list(old_state['managed']) + [STATE]
        if exists(self.root/'publish'):
            old_names.append('publish')
        new_names = list(new_state['managed']) + [STATE, 'publish']
        for name in old_names:
            check(exists(self.root/name), f'Missing managed item: {name}'); check_tree(self.root/name)
        for name in new_names:
            check(exists(self.stage/name), f'Candidate missing: {name}'); check_tree(self.stage/name)
        actual = {p.name.casefold(): p.name for p in self.root.iterdir()}
        for name in new_names:
            if name.casefold() in actual:
                check(actual[name.casefold()] == name and name in old_names, f'Unmanaged/case collision: {name}')
        self.old.mkdir()
        j = dict(status='installing', target_version=new_state['version'], old=old_names, new=new_names, backup=f'v{old_state["version"]:06d}-{uuid.uuid4().hex}', archive=archive.name if archive else None, archive_hash=archive_hash)
        atomic_json(self.journal, j)
        try:
            for name in old_names:
                (self.root/name).rename(self.old/name)
            for name in new_names:
                (self.stage/name).rename(self.root/name)
            j['status'] = 'committed'; atomic_json(self.journal, j)
        except BaseException:
            self.recover(); raise
        self.finalize(j)

    def apply(self, state, archive=None, manifest=None):
        target = manifest['version'] if manifest else state['version']
        if archive is not None:
            check(manifest is not None, 'Missing update manifest')
            validate_manifest(manifest)
            check(target > state['version'], 'Target version must be newer than installed version')
        log = self.logdir(target)
        print(f'Version {state["version"]} -> {target}; logs: {log}', flush=True)
        old_files = file_inventory(self.root, state['managed'])
        archive_hash = digest(archive) if archive else None
        try:
            if archive:
                extract(archive, manifest, self.stage); files = manifest['files']
                check(digest(archive) == archive_hash, 'ZIP changed during extraction')
            else:
                self.stage.mkdir()
                for name in old_files:
                    dest = self.stage/name; dest.parent.mkdir(parents=True, exist_ok=True); shutil.copy2(self.root/name, dest)
                files = old_files
            before = state.get('firmware_inputs', firmware_inputs(old_files)); after = firmware_inputs(files)
            changed = [g for g in after if before[g] != after[g]]
            # Also rebuild if a required binary resource is absent from the candidate.
            resource = 'src/XeonV3Control.Core/Firmware/'
            groups = {'check': ['TurboCheck/XeonV3TurboCheck.ffs'], 'unlock': ['TurboUnlock/XeonV3TurboUnlock.ffs']}
            legacy_outputs = [f'TurboUnlock/XeonV3TurboUnlock{suffix}.ffs' for suffix in ('S3_1C', 'S3_1B', 'S3_11')]
            if any(resource + name in files for name in legacy_outputs):
                groups['unlock'].extend(legacy_outputs)
            for group, names in groups.items():
                if any(resource+n not in files for n in names) and group not in changed: changed.append(group)
            print('UEFI rebuild:', ', '.join(changed) or 'not required', flush=True)
            self.build(changed, log)
            self.clean_stage(log)
            built_files = file_inventory(self.stage, top_names(files))
            allowed = {resource+n for group in changed for n in groups[group]}
            check({p: h for p,h in built_files.items() if p not in allowed} == {p: h for p,h in files.items() if p not in allowed}, 'Build unexpectedly modified snapshot sources')
            for name in sorted(allowed):
                check(name in built_files, f'Rebuilt FFS missing: {name}')
            (log/'firmware-sha256.json').write_text(json.dumps({p:h for p,h in built_files.items() if p.startswith(resource) and p.endswith('.ffs')}, indent=2), encoding='utf-8')
            new_state = dict(schema=SCHEMA, project=PROJECT, version=target, managed=top_names(files), firmware_inputs=after)
            atomic_json(self.stage/STATE, new_state)
            # Detect user edits made while the candidate was building.
            check(file_inventory(self.root, state['managed']) == old_files, 'Live sources changed during build; update cancelled')
            self.commit(state, new_state, archive, archive_hash)
            print(f'Installed v{target:06d}: {self.root / "publish"}', flush=True)
            return new_state
        except BaseException as exc:
            with contextlib.suppress(Exception):
                import traceback
                (log/'error.txt').write_text(''.join(traceback.format_exception(type(exc), exc, exc.__traceback__)), encoding='utf-8')
            # Keep UI smoke results and the original ZIP. If commit is in progress,
            # the recovery journal takes priority over cleanup.
            if not self.journal.exists():
                with contextlib.suppress(Exception):
                    if (self.stage/'artifacts').exists():
                        shutil.copytree(self.stage/'artifacts', log/'artifacts', dirs_exist_ok=True)
                remove(self.tx); self.tx.mkdir()
            raise


def is_admin():
    if os.name != 'nt':
        return False
    import ctypes
    return bool(ctypes.windll.shell32.IsUserAnAdmin())


def elevate_and_wait(argv):
    """Request ordinary Windows UAC consent, then wait for the elevated console."""
    import ctypes
    from ctypes import wintypes as w

    class ShellExecuteInfo(ctypes.Structure):
        _fields_ = [('cbSize', w.DWORD), ('fMask', ctypes.c_ulong),
                    ('hwnd', w.HWND), ('lpVerb', w.LPCWSTR),
                    ('lpFile', w.LPCWSTR), ('lpParameters', w.LPCWSTR),
                    ('lpDirectory', w.LPCWSTR), ('nShow', ctypes.c_int),
                    ('hInstApp', w.HINSTANCE), ('lpIDList', ctypes.c_void_p),
                    ('lpClass', w.LPCWSTR), ('hkeyClass', w.HKEY),
                    ('dwHotKey', w.DWORD), ('hIconOrMonitor', w.HANDLE),
                    ('hProcess', w.HANDLE)]

    shell = ctypes.WinDLL('shell32', use_last_error=True)
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    shell.ShellExecuteExW.argtypes = [ctypes.POINTER(ShellExecuteInfo)]
    shell.ShellExecuteExW.restype = w.BOOL
    kernel.WaitForSingleObject.argtypes = [w.HANDLE, w.DWORD]
    kernel.WaitForSingleObject.restype = w.DWORD
    kernel.GetExitCodeProcess.argtypes = [w.HANDLE, ctypes.POINTER(w.DWORD)]
    kernel.GetExitCodeProcess.restype = w.BOOL
    kernel.CloseHandle.argtypes = [w.HANDLE]
    kernel.CloseHandle.restype = w.BOOL
    info = ShellExecuteInfo()
    info.cbSize = ctypes.sizeof(info)
    # NOCLOSEPROCESS | NOASYNC: keep a real handle and wait for launch.
    info.fMask = 0x40 | 0x100
    info.lpVerb = 'runas'
    info.lpFile = sys.executable
    info.lpParameters = subprocess.list2cmdline([
        '-u', str(Path(__file__).resolve()), '--elevated-child', *argv])
    info.lpDirectory = str(Path(__file__).resolve().parent)
    info.nShow = 1
    print('[UAC] Requesting administrator rights. Confirm the Windows prompt.', flush=True)
    print('[UAC] Build progress will appear in the elevated console; Ctrl+C there cancels the build.', flush=True)
    if not shell.ShellExecuteExW(ctypes.byref(info)):
        code = ctypes.get_last_error()
        if code == 1223:
            raise PatchError('UAC was cancelled (Win32 1223); no update started.')
        raise PatchError(f'UAC launch failed (Win32 {code}): {ctypes.FormatError(code)}')
    check(bool(info.hProcess), 'UAC launch returned no process handle')
    try:
        while True:
            try:
                result = kernel.WaitForSingleObject(info.hProcess, 500)
                if result == 0:
                    break
                if result != 258:
                    raise PatchError(f'Waiting for elevated updater failed (Win32 {ctypes.get_last_error()})')
            except KeyboardInterrupt:
                print('Cancel in the elevated console (Ctrl+C); waiting for its result.', flush=True)
        code = w.DWORD()
        if not kernel.GetExitCodeProcess(info.hProcess, ctypes.byref(code)):
            raise PatchError(f'Cannot read elevated exit code (Win32 {ctypes.get_last_error()})')
        print(f'[UAC] Elevated updater exit code: {code.value}. Logs: {Path(__file__).resolve().parent / "logs"}', flush=True)
        return code.value
    finally:
        kernel.CloseHandle(info.hProcess)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dry-run', action='store_true', help='Select newest full snapshot and verify its contents without installing')
    parser.add_argument('--build', action='store_true', help='Build current sources even without ZIPs')
    parser.add_argument('--elevated-child', action='store_true', help=argparse.SUPPRESS)
    args = parser.parse_args()
    if args.elevated_child:
        check(os.name == 'nt' and is_admin(), 'Elevation did not grant administrator rights; no update started.')
    if os.name == 'nt' and not args.dry_run:
        if not is_admin():
            return elevate_and_wait(sys.argv[1:])
        print('[UAC PASS] Administrator rights granted.', flush=True)
    manager = Manager(Path(__file__).resolve().parent.parent)
    with exclusive(manager.home/'update.lock'):
        # An orphaned validation process can outlive an externally terminated updater.
        with exclusive(manager.work/'validation.lock'):
            pass
        if args.dry_run:
            check(not manager.journal.exists(), 'Interrupted transaction exists; run normally to recover first')
        else:
            manager.recover()
        state = read_state(manager.root)
        queue = manager.queue(state['version'])
        print(f'Installed v{state["version"]:06d}; pending ZIPs: {len(queue)}', flush=True)
        if args.dry_run:
            import tempfile
            with tempfile.TemporaryDirectory(dir=manager.work) as tmp:
                for i, (archive, m) in enumerate(queue):
                    dest = Path(tmp)/str(i); extract(archive, m, dest); remove(dest)
                    print(f'PASS: {archive.name} ({state["version"]} -> {m["version"]}; author base {m["base_version"]})')
            return 0
        check(os.name == 'nt', 'Release build requires Windows x64 (dry-run works on other platforms)')
        if queue or args.build or not (manager.root/'publish'/'XeonV3Control2.exe').is_file():
            subprocess.run([sys.executable, str(manager.home/'test_apply_last_zip.py')], cwd=manager.root, check=True)
        for archive, m in queue:
            state = manager.apply(state, archive, m)
        if not queue and (args.build or not (manager.root/'publish'/'XeonV3Control2.exe').is_file()):
            manager.apply(state)
        elif not queue:
            print('No updates; current publish retained.')
    return 0

if __name__ == '__main__':
    try:
        sys.exit(main())
    except (Exception, KeyboardInterrupt) as e:
        print(f'UPDATE FAILED: {e}', file=sys.stderr, flush=True)
        sys.exit(1)
