#!/usr/bin/env python3
"""Regression tests for process heartbeat, failures and timeout."""
import contextlib
import io
import subprocess
import sys
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch
from process_runner import duration, run_command

class ProcessRunnerTests(unittest.TestCase):
    def run_child(self, code, timeout=5, heartbeat=.1):
        run_command('test child', [sys.executable, '-c', code], timeout=timeout, heartbeat=heartbeat)

    def test_duration(self):
        self.assertEqual(duration(3661.9), '01:01:01')
        self.assertEqual(duration(-1), '00:00:00')

    def test_heartbeat_and_pass(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.run_child('import time; time.sleep(.5)')
        self.assertIn('[START]', out.getvalue())
        self.assertIn('[RUNNING]', out.getvalue())
        self.assertIn('[PASS]', out.getvalue())

    def test_nonzero(self):
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(subprocess.CalledProcessError) as cm:
                self.run_child('raise SystemExit(7)')
        self.assertEqual(cm.exception.returncode, 7)

    def test_timeout(self):
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(subprocess.TimeoutExpired):
                self.run_child('import time; time.sleep(30)', timeout=.3)

    def test_unicode_and_space_arguments(self):
        with TemporaryDirectory() as tmp:
            path = Path(tmp) / 'тест файл.txt'
            self.run_child(f'from pathlib import Path; Path({str(path)!r}).write_text("ok", encoding="utf-8")')
            self.assertEqual(path.read_text(encoding='utf-8'), 'ok')

    def test_invalid_timeout(self):
        with self.assertRaises(ValueError):
            run_command('bad', [sys.executable], timeout=0)

if __name__ == '__main__':
    unittest.main(verbosity=2)
