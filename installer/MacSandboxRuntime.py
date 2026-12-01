"""Verify local pinned runtime archives before adding a diagnostic guest runtime."""
import hashlib
import io
from pathlib import Path
import tarfile


def regular_entry(archive, name, maximum):
    matches = [entry for entry in archive.getmembers() if entry.name == name]
    if len(matches) != 1 or not matches[0].isfile() or not 0 < matches[0].size <= maximum:
        raise ValueError("Unsafe runtime archive entry: " + name)
    with archive.extractfile(matches[0]) as stream:
        return stream.read()


def verified_archive(path, expected, maximum):
    file = Path(path)
    if file.is_symlink() or not file.is_file() or not 0 < file.stat().st_size <= maximum:
        raise ValueError("Invalid local runtime archive")
    data = file.read_bytes()
    if len(expected) != 64 or hashlib.sha256(data).hexdigest() != expected.lower():
        raise ValueError("Runtime archive does not match its trusted checksum")
    return tarfile.open(fileobj=io.BytesIO(data), mode="r:gz")


def runtime_entries(args):
    with verified_archive(args.opencode_archive, args.opencode_sha256, 256 * 1024 * 1024) as archive:
        binary = regular_entry(archive, "package/bin/opencode", 320 * 1024 * 1024)
    with verified_archive(args.libgcc_archive, args.libgcc_sha256, 8 * 1024 * 1024) as archive:
        gcc = regular_entry(archive, "usr/lib/libgcc_s.so.1", 4 * 1024 * 1024)
    with verified_archive(args.libstdcpp_archive, args.libstdcpp_sha256, 8 * 1024 * 1024) as archive:
        cpp = regular_entry(archive, "usr/lib/libstdc++.so.6.0.34", 8 * 1024 * 1024)
    for content in (binary, gcc, cpp):
        if len(content) < 20 or content[:6] != b"\x7fELF\x02\x01" or content[18:20] != b"\xb7\x00":
            raise ValueError("Expected little-endian ARM64 ELF runtime")
    init = b"""#!/bin/sh
set -e
/bin/busybox mkdir -p /root /tmp /proc /sys /dev
/bin/busybox mount -t proc proc /proc
/bin/busybox mount -t sysfs sysfs /sys
/bin/busybox mount -t devtmpfs devtmpfs /dev
/bin/busybox mkdir -p /dev/shm
/bin/busybox mount -t tmpfs tmpfs /dev/shm
/bin/busybox insmod /codebadger/vsock.ko
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport_common.ko
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport.ko
export HOME=/root
export LD_LIBRARY_PATH=/usr/lib
export JSC_useJIT=0
/codebadger/runtime-check
while :; do /bin/busybox sleep 60; done
"""
    return [("codebadger/opencode", 0o100500, binary),
            ("usr/lib/libgcc_s.so.1", 0o100500, gcc),
            ("usr/lib/libstdc++.so.6", 0o100500, cpp),
            ("codebadger/runtime-init", 0o100500, init)]
