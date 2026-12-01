import importlib.util
import io
from pathlib import Path
import tarfile
import unittest

spec = importlib.util.spec_from_file_location("runtime", Path(__file__).resolve().parents[1] / "installer/MacSandboxRuntime.py")
runtime = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runtime)


class RuntimeTests(unittest.TestCase):
    def archive(self, entries):
        output = io.BytesIO()
        with tarfile.open(fileobj=output, mode="w:gz") as archive:
            for name, content, linked in entries:
                entry = tarfile.TarInfo(name)
                entry.size = len(content) if not linked else 0
                if linked:
                    entry.type = tarfile.SYMTYPE
                    entry.linkname = "/outside"
                archive.addfile(entry, io.BytesIO(content) if not linked else None)
        output.seek(0)
        return output

    def test_exact_regular_entry(self):
        with tarfile.open(fileobj=self.archive([("package/bin/opencode", b"fixture", False)]), mode="r:gz") as archive:
            self.assertEqual(runtime.regular_entry(archive, "package/bin/opencode", 8), b"fixture")

    def test_reject_link_duplicate_oversized(self):
        for entries in ([ ("runtime", b"", True) ], [ ("runtime", b"a", False), ("runtime", b"b", False) ], [ ("runtime", b"too large", False) ]):
            with tarfile.open(fileobj=self.archive(entries), mode="r:gz") as archive:
                with self.assertRaises(ValueError):
                    runtime.regular_entry(archive, "runtime", 4)


if __name__ == "__main__":
    unittest.main()
