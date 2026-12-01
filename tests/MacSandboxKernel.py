import importlib.util
from pathlib import Path
import struct
import unittest
import gzip
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "installer"))

spec = importlib.util.spec_from_file_location("helper_builder", Path(__file__).resolve().parents[1] / "installer/Build-MacSandboxHelper.py")
builder = importlib.util.module_from_spec(spec)
spec.loader.exec_module(builder)


class KernelTests(unittest.TestCase):
    def test_raw_image(self):
        image = bytearray(4096)
        image[56:60] = b"ARM\x64"
        self.assertEqual(builder.kernel_image(bytes(image)), image)

    def test_efi_zboot(self):
        image = bytearray(4096)
        image[56:60] = b"ARM\x64"
        compressed = gzip.compress(image)
        header = bytearray(256)
        header[:8] = b"MZ\0\0zimg"
        header[24:28] = b"gzip"
        struct.pack_into("<II", header, 8, len(header), len(compressed))
        self.assertEqual(builder.kernel_image(bytes(header) + compressed), image)

    def test_refuse_invalid_kernel(self):
        for data in (b"", bytes(4096), b"MZ" + bytes(4096)):
            with self.assertRaises(ValueError):
                builder.kernel_image(data)

    def test_refuse_truncated_wrapper(self):
        header = bytearray(256)
        header[:8] = b"MZ\0\0zimg"
        header[24:28] = b"gzip"
        struct.pack_into("<II", header, 8, 256, 1000)
        with self.assertRaises(ValueError):
            builder.kernel_image(header)


if __name__ == "__main__":
    unittest.main()
