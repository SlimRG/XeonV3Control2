#!/usr/bin/env python3
"""Create a manifest-verified full-source snapshot for distribution."""
from __future__ import annotations
import argparse
import json
from pathlib import Path
import sys
import zipfile
from apply_last_zip import (PROJECT, SCHEMA, MANIFEST, PatchError, check, read_state,
                            file_inventory, version, validate_manifest, source_path,
                            read_manifest, extract, remove, digest)
import tempfile


def create(root, output, base, target, include=()):
    state = read_state(root)
    names = set(state['managed']) | set(include)
    for name in names:
        check(len(source_path(name).parts) == 1, 'Only top-level --include entries are supported')
    names = sorted(n for n in names if (root/n).exists())
    files = file_inventory(root, names)
    m = validate_manifest(dict(schema=SCHEMA, project=PROJECT, kind='full-source', base_version=version(base), version=version(target), files=files))
    output = output.resolve()
    check(not output.exists(), f'Output exists: {output}')
    check(not any(output.is_relative_to((root/n).resolve()) for n in names), 'Output must be outside managed source entries')
    output.parent.mkdir(parents=True, exist_ok=True)
    partial = output.with_suffix(output.suffix+'.partial')
    check(not partial.exists(), f'Temporary output exists: {partial}')
    try:
        with zipfile.ZipFile(partial, 'x', compression=zipfile.ZIP_DEFLATED, compresslevel=6) as z:
            z.writestr(MANIFEST, json.dumps(m, ensure_ascii=False, indent=2, sort_keys=True)+'\n')
            for name in sorted(files):
                z.write(root/name, name)
        check(read_manifest(partial) == m, 'Generated manifest mismatch')
        with tempfile.TemporaryDirectory() as temp:
            extract(partial, m, Path(temp)/'verify')
        check(not output.exists(), f'Output appeared during creation: {output}')
        partial.rename(output)
    finally:
        remove(partial)
    print(f'Created {output} ({len(files)} files, SHA-256 {digest(output)})')
    return m


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--source', type=Path, default=Path(__file__).resolve().parent.parent)
    p.add_argument('--version', required=True, type=int)
    p.add_argument('--base-version', type=int, help='Defaults to installed source version')
    p.add_argument('--output', type=Path)
    p.add_argument('--include', action='append', default=[], help='Additional top-level source path, repeatable')
    a = p.parse_args(); root = a.source.resolve()
    base = read_state(root)['version'] if a.base_version is None else a.base_version
    output = a.output or root/'patches'/'zips'/f'{PROJECT}-patch-v{a.version:06d}.zip'
    create(root, output, base, a.version, a.include)

if __name__ == '__main__':
    try:
        main()
    except Exception as exc:
        print(f'PATCH CREATION FAILED: {exc}', file=sys.stderr)
        sys.exit(1)
