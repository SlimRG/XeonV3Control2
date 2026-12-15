#!/usr/bin/env python3
"""Regression tests of patch transactions; no real .NET build, OS or BIOS writes."""
import hashlib
import json
from pathlib import Path
import stat
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import apply_last_zip as pm
from create_patch_zip import create


def payload(value='new'):
    files = {name: b'fixture' for name in pm.REQUIRED}
    files['src/current.txt'] = value.encode()
    files['firmware/TurboUnlockDxe/TurboUnlockDxe.c'] = b'unlock original'
    files['firmware/TurboCheckDxe/TurboCheckDxe.c'] = b'check original'
    for name in ('TurboCheck/XeonV3TurboCheck.ffs', 'TurboUnlock/XeonV3TurboUnlock.ffs'):
        files['src/XeonV3Control.Core/Firmware/'+name] = b'ffs fixture'
    return files


def archive(path, files, base=1, target=2, tamper=None, extra=None):
    m = dict(project=pm.PROJECT, schema=pm.SCHEMA, kind='full-source', base_version=base, version=target,
             files={name: hashlib.sha256(data).hexdigest() for name, data in files.items()})
    with zipfile.ZipFile(path, 'w') as z:
        z.writestr(pm.MANIFEST, json.dumps(m))
        for name, data in files.items():
            z.writestr(name, b'bad' if name == tamper else data)
        if extra:
            z.writestr(*extra)
    return m


class PatchTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(); self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)/'project'; self.root.mkdir(); (self.root/'patches').mkdir()
        self.m = pm.Manager(self.root)
        files = payload('old'); files['src/obsolete.txt'] = b'old only'
        for name, data in files.items():
            p = self.root/name; p.parent.mkdir(parents=True, exist_ok=True); p.write_bytes(data)
        self.state = dict(schema=pm.SCHEMA, project=pm.PROJECT, version=1, managed=pm.top_names(files), firmware_inputs=pm.firmware_inputs(pm.file_inventory(self.root, pm.top_names(files))))
        pm.atomic_json(self.root/pm.STATE, self.state)
        (self.root/'publish').mkdir(); (self.root/'publish/XeonV3Control2.exe').write_bytes(b'old exe')
        (self.root/'my-bios.bin').write_bytes(b'user data')
        self.changed = None

    def fake_build(self, changed, log):
        self.changed = changed
        pub = self.m.stage/'publish'; pub.mkdir(); (pub/'XeonV3Control2.exe').write_bytes(b'new exe')

    def zip(self, files=None, base=1, target=2, name=None, **kwargs):
        path = self.m.zips/(name or f'{target}.zip'); m = archive(path, files or payload(), base, target, **kwargs); return path,m

    def assert_old(self):
        self.assertEqual(pm.read_state(self.root)['version'], 1)
        self.assertEqual((self.root/'src/current.txt').read_bytes(), b'old')
        self.assertTrue((self.root/'src/obsolete.txt').exists())
        self.assertEqual((self.root/'publish/XeonV3Control2.exe').read_bytes(), b'old exe')
        self.assertEqual((self.root/'my-bios.bin').read_bytes(), b'user data')

    def test_full_replace_and_backup(self):
        path,m = self.zip(); self.m.build = self.fake_build
        s = self.m.apply(self.state,path,m)
        self.assertEqual(s['version'],2); self.assertFalse(path.exists())
        self.assertEqual(self.changed,[])
        self.assertFalse((self.root/'src/obsolete.txt').exists())
        self.assertEqual((self.root/'src/current.txt').read_bytes(),b'new')
        self.assertEqual((self.root/'my-bios.bin').read_bytes(),b'user data')
        b, = self.m.backups.iterdir()
        self.assertEqual((b/'src/current.txt').read_bytes(),b'old')
        self.assertEqual((b/'publish/XeonV3Control2.exe').read_bytes(),b'old exe')

    def test_failed_build_unchanged(self):
        path,m = self.zip()
        def fail(changed, log):
            self.fake_build(changed,log); raise pm.PatchError('simulated UI failure')
        self.m.build = fail
        with self.assertRaises(pm.PatchError): self.m.apply(self.state,path,m)
        self.assert_old(); self.assertTrue(path.exists()); self.assertFalse(self.m.journal.exists())

    def test_hash_mismatch(self):
        path,m = self.zip(tamper='src/current.txt')
        with self.assertRaisesRegex(pm.PatchError,'SHA-256'): self.m.apply(self.state,path,m)
        self.assert_old(); self.assertTrue(path.exists())

    def test_queue_numeric_and_skip_intermediate(self):
        self.zip(base=2,target=10,name='a.zip'); self.zip(base=1,target=2,name='z.zip')
        self.assertEqual([m['version'] for _,m in self.m.queue(1)],[10])
        self.zip(base=4,target=11)
        self.assertEqual([m['version'] for _,m in self.m.queue(1)],[11])
        self.assert_old()

    def test_duplicate_latest_version(self):
        self.zip(name='a.zip'); self.zip(name='b.zip')
        with self.assertRaisesRegex(pm.PatchError,'Ambiguous update'): self.m.queue(1)

    def test_missing_intermediate_allowed(self):
        self.zip(base=6,target=7)
        self.assertEqual([m['version'] for _,m in self.m.queue(3)],[7])

    def test_stale_versions_ignored(self):
        p,_ = self.zip(base=1,target=2)
        self.assertEqual(self.m.queue(2),[])
        self.assertEqual(self.m.queue(7),[])
        self.assertTrue(p.exists())

    def test_direct_downgrade_rejected(self):
        p,m = self.zip(base=0,target=1)
        with self.assertRaisesRegex(pm.PatchError,'newer'): self.m.apply(self.state,p,m)
        self.assert_old(); self.assertTrue(p.exists())

    def test_jump_one_build_and_preserve_skipped(self):
        old,_ = self.zip(base=1,target=2)
        latest,_ = self.zip(base=6,target=7)
        self.m.build = self.fake_build
        with patch.object(self.m,'build',wraps=self.fake_build) as build:
            s = self.state
            for p,m in self.m.queue(1): s = self.m.apply(s,p,m)
            self.assertEqual(build.call_count,1)
        self.assertEqual(s['version'],7)
        self.assertTrue(old.exists()); self.assertFalse(latest.exists())
        self.assertEqual(self.m.queue(7),[])
        self.assertEqual(len(list(self.m.backups.iterdir())),1)

    def test_jump_failed_build_retains_queue(self):
        old,_ = self.zip(base=1,target=2)
        latest,_ = self.zip(base=6,target=7)
        with patch.object(self.m,'build',side_effect=pm.PatchError('simulated failure')):
            with self.assertRaises(pm.PatchError):
                for p,m in self.m.queue(1): self.m.apply(self.state,p,m)
        self.assert_old(); self.assertTrue(old.exists()); self.assertTrue(latest.exists())

    def test_invalid_latest_no_fallback(self):
        older,_ = self.zip(base=1,target=2)
        newer,_ = self.zip(base=6,target=7,tamper='src/current.txt')
        with patch.object(self.m,'build',wraps=self.fake_build) as build:
            with self.assertRaisesRegex(pm.PatchError,'SHA-256'):
                for p,m in self.m.queue(1): self.m.apply(self.state,p,m)
            build.assert_not_called()
        self.assert_old(); self.assertTrue(older.exists()); self.assertTrue(newer.exists())

    def test_unsafe_paths(self):
        for name in ('../evil','src/../../evil','C:/evil','/evil','src\\evil','src/NUL.txt','src/foo.','src/COM1.txt','patches/update.py','publish/new.exe','src/AUX','src/a:b','src/dir/../file','src/bin/file'):
            with self.subTest(name=name):
                with self.assertRaises(pm.PatchError): pm.source_path(name)

    def test_case_and_file_dir_conflicts(self):
        for names in (['src/Foo/a','src/foo/b'],['src/x','src/x/y'],['src/a','src/a']):
            with self.assertRaises(pm.PatchError): pm.unique_paths(names)

    def test_extra_member(self):
        path,_ = self.zip(extra=('src/extra.txt',b'extra'))
        with self.assertRaises(pm.PatchError): pm.read_manifest(path)

    def test_symlink_member(self):
        entry = zipfile.ZipInfo('src/link'); entry.create_system=3; entry.external_attr=(stat.S_IFLNK|0o777)<<16
        path,_ = self.zip(extra=(entry,b'../../outside'))
        with self.assertRaises(pm.PatchError): pm.read_manifest(path)

    def test_firmware_change_detection(self):
        files = payload(); files['firmware/TurboUnlockDxe/AmiCpuS3.h'] = b'new header'
        path,m = self.zip(files); self.m.build = self.fake_build; self.m.apply(self.state,path,m)
        self.assertEqual(self.changed,['unlock'])

    def test_builder_change_detection(self):
        files=payload(); files['firmware/TurboCheckDxe/build_driver.py']=b'new builder'
        path,m=self.zip(files); self.m.build=self.fake_build; self.m.apply(self.state,path,m)
        self.assertEqual(set(self.changed),{'check','unlock'})

    def test_current_manual_firmware_change(self):
        (self.root/'firmware/TurboUnlockDxe/TurboUnlockDxe.c').write_bytes(b'edited')
        self.m.build=self.fake_build; self.m.apply(self.state)
        self.assertEqual(self.changed,['unlock'])

    def test_commit_failure_rollback(self):
        path,m=self.zip(); self.m.build=self.fake_build
        orig=Path.rename; target=self.root/'publish'
        def broken(src,dst):
            if src==self.m.stage/'publish' and dst==target: raise PermissionError('simulated locked publish')
            return orig(src,dst)
        with patch.object(Path,'rename',broken):
            with self.assertRaises(PermissionError): self.m.apply(self.state,path,m)
        self.assert_old(); self.assertTrue(path.exists()); self.assertFalse(self.m.journal.exists())

    def test_interrupted_transaction_recovery(self):
        path,m=self.zip(); pm.extract(path,m,self.m.stage); self.m.old.mkdir()
        (self.root/'src').rename(self.m.old/'src'); (self.m.stage/'src').rename(self.root/'src')
        pm.atomic_json(self.m.journal,dict(status='installing',old=['src','publish'],new=['src','publish'],backup='v000001-'+'a'*32,archive=path.name,archive_hash=pm.digest(path)))
        self.m.recover(); self.assert_old(); self.assertTrue(path.exists())

    def test_committed_journal_cleanup(self):
        path,m=self.zip(); self.m.build=self.fake_build
        with patch.object(self.m,'finalize',side_effect=RuntimeError('simulated termination after commit')):
            with self.assertRaises(RuntimeError): self.m.apply(self.state,path,m)
        self.assertTrue(path.exists()); self.assertTrue(self.m.journal.exists()); self.m.recover()
        self.assertFalse(path.exists()); self.assertEqual(pm.read_state(self.root)['version'],2)

    def test_retention_and_chain(self):
        self.m.build=self.fake_build
        s=self.state
        for v in range(2,7):
            self.zip(payload(str(v)),base=v-1,target=v)
            for path,m in self.m.queue(s['version']): s=self.m.apply(s,path,m)
        self.assertEqual(s['version'],6)
        self.assertEqual({int(p.name.split('-')[0][1:]) for p in self.m.backups.iterdir()},{3,4,5})
        self.assertFalse(list(self.m.zips.glob('*.zip')))

    def test_unmanaged_collision(self):
        files=payload(); files['my-bios.bin']=b'overwrite'
        path,m=self.zip(files); self.m.build=self.fake_build
        with self.assertRaisesRegex(pm.PatchError,'Unmanaged'): self.m.apply(self.state,path,m)
        self.assert_old()

    def test_concurrent_lock(self):
        with pm.exclusive(self.m.home/'lock'):
            with self.assertRaises(pm.PatchError):
                with pm.exclusive(self.m.home/'lock'): pass

    def test_create_round_trip(self):
        output=self.m.zips/'generated.zip'; m=create(self.root,output,1,2)
        self.assertNotIn('my-bios.bin',m['files']); self.assertNotIn('publish/XeonV3Control2.exe',m['files'])
        pm.extract(output,m,self.m.stage)
        self.assertEqual((self.m.stage/'src/current.txt').read_bytes(),b'old')

if __name__=='__main__':
    unittest.main(verbosity=2)
