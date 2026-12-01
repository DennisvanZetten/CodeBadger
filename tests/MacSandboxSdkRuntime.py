import hashlib
import io
import json
import os
from pathlib import Path
import sys
import tarfile
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "installer"))
from MacSandboxSdkRuntime import sdk_entries


class SdkRuntimeTests(unittest.TestCase):
    def build(self, change=None):
        binary = bytearray(64)
        binary[:6] = b"\x7fELF\x02\x01"
        binary[18:20] = b"\xb7\x00"
        files = {
            "runtime.json": json.dumps({"schema": 1, "architecture": "aarch64", "sdk": "2.4.2", "icu": "78.1"}).encode(),
            "codebadger/node": bytes(binary),
            "codebadger/node_modules/@opencode/sdk/package.json": b'{"version":"2.4.2"}',
            "usr/share/icu/78.1/icudt78l.dat": bytes(2048),
        }
        if change:
            change(files)
        parent = os.environ.get("CODEBADGER_TEST_TEMP")
        if not parent:
            raise RuntimeError("Set CODEBADGER_TEST_TEMP to approved temp directory")
        with tempfile.TemporaryDirectory(prefix="sdk-runtime-test-", dir=parent) as directory:
            path = Path(directory) / "runtime.tar.gz"
            with tarfile.open(path, "w:gz") as archive:
                for name, content in files.items():
                    entry = tarfile.TarInfo(name)
                    entry.size = len(content)
                    archive.addfile(entry, io.BytesIO(content))
            return sdk_entries(path, hashlib.sha256(path.read_bytes()).hexdigest())

    def test_complete_runtime(self):
        entries, icu = self.build()
        self.assertEqual(icu, "78.1")
        self.assertIn("usr/share/icu/78.1/icudt78l.dat", [name for name, _, _ in entries])

    def test_missing_icu_refused(self):
        with self.assertRaises(ValueError):
            self.build(lambda files: files.pop("usr/share/icu/78.1/icudt78l.dat"))

    def test_wrong_sdk_refused(self):
        with self.assertRaises(ValueError):
            self.build(lambda files: files.update({"codebadger/node_modules/@opencode/sdk/package.json": b'{"version":"2.0.0"}'}))

    def test_traversal_refused(self):
        with self.assertRaises(ValueError):
            self.build(lambda files: files.update({"codebadger/node_modules/../escape": b"x"}))

    def test_file_directory_conflict_refused(self):
        with self.assertRaises(ValueError):
            self.build(lambda files: files.update({"codebadger/node_modules/conflict": b"file", "codebadger/node_modules/conflict/child": b"child"}))


if __name__ == "__main__":
    unittest.main()
