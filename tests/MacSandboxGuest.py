import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("guest", Path(__file__).resolve().parents[1] / "installer/MacSandboxGuest.py")
guest = importlib.util.module_from_spec(spec)
spec.loader.exec_module(guest)


class CpioTests(unittest.TestCase):
    def test_entries_and_alignment(self):
        archive = guest.cpio([("codebadger", 0o040700, b""), ("codebadger/test", 0o100500, b"fixed diagnostic")])
        offset = 0
        entries = []
        while offset < len(archive):
            self.assertEqual(archive[offset:offset + 6], b"070701")
            fields = [int(archive[offset + 6 + i * 8:offset + 14 + i * 8], 16) for i in range(13)]
            name = archive[offset + 110:offset + 110 + fields[11] - 1].decode()
            offset = (offset + 110 + fields[11] + 3) & ~3
            content = archive[offset:offset + fields[6]]
            offset = (offset + fields[6] + 3) & ~3
            entries.append((name, fields[1], content))
        self.assertEqual(entries, [("codebadger", 0o040700, b""), ("codebadger/test", 0o100500, b"fixed diagnostic"), ("TRAILER!!!", 0, b"")])
        self.assertEqual(offset, len(archive))


if __name__ == "__main__":
    unittest.main()
