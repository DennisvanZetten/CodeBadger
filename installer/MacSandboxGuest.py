"""Build a bounded initramfs overlay without extracting upstream archive paths."""
import gzip
import io
import struct


def cpio(entries):
    result = bytearray()
    for inode, (name, mode, content) in enumerate([*entries, ("TRAILER!!!", 0, b"")], 1):
        encoded = name.encode("ascii") + b"\0"
        fields = [inode, mode, 0, 0, 1, 0, len(content), 0, 0, 0, 0, len(encoded), 0]
        result.extend(b"070701" + b"".join(f"{field:08x}".encode() for field in fields))
        result.extend(encoded)
        result.extend(bytes(-len(result) % 4))
        result.extend(content)
        result.extend(bytes(-len(result) % 4))
    return bytes(result)


def overlay(ramdisk, modloop, binary, workspace_binary=None, provider_binary=None, runtime_binary=None, runtime_entries=()):
    from dissect.squashfs import SquashFS
    if len(binary) < 20 or len(binary) > 4 * 1024 * 1024 or binary[:4] != b"\x7fELF" or struct.unpack_from("<H", binary, 18)[0] != 183:
        raise ValueError("Expected a bounded ARM64 Linux vsock executable")
    filesystem = SquashFS(io.BytesIO(modloop))
    versions = [node.name for node in filesystem.get("modules").iterdir() if node.name != "firmware"]
    if len(versions) != 1 or "/" in versions[0]:
        raise ValueError("Unexpected modloop kernel versions")
    modules = []
    for name in ("vsock", "vmw_vsock_virtio_transport_common", "vmw_vsock_virtio_transport"):
        node = filesystem.get(f"modules/{versions[0]}/kernel/net/vmw_vsock/{name}.ko")
        with node.open() as stream:
            data = stream.read(4 * 1024 * 1024 + 1)
        if not 0 < len(data) <= 4 * 1024 * 1024:
            raise ValueError("Oversized vsock kernel module")
        modules.append((f"codebadger/{name}.ko", 0o100400, data))
    init = b"""#!/bin/sh
/bin/busybox mount -t proc proc /proc
/bin/busybox mount -t sysfs sysfs /sys
/bin/busybox insmod /codebadger/vsock.ko || exit 2
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport_common.ko || exit 2
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport.ko || exit 2
/codebadger/vsock-check
while :; do /bin/busybox sleep 60; done
"""
    entries = [("codebadger", 0o040700, b""), *modules,
               ("codebadger/vsock-check", 0o100500, binary), ("codebadger/init", 0o100500, init)]
    if workspace_binary is not None:
        if len(workspace_binary) < 20 or len(workspace_binary) > 4 * 1024 * 1024 or workspace_binary[:4] != b"\x7fELF" or struct.unpack_from("<H", workspace_binary, 18)[0] != 183:
            raise ValueError("Expected a bounded ARM64 workspace diagnostic")
        entries.extend([("codebadger/workspace-transfer", 0o100500, workspace_binary),
                        ("codebadger/workspace-init", 0o100500, init.replace(b"/codebadger/vsock-check", b"/codebadger/workspace-transfer"))])
    if provider_binary is not None:
        if len(provider_binary) < 20 or len(provider_binary) > 4 * 1024 * 1024 or provider_binary[:4] != b"\x7fELF" or struct.unpack_from("<H", provider_binary, 18)[0] != 183:
            raise ValueError("Expected a bounded ARM64 provider diagnostic")
        entries.extend([("codebadger/provider-check", 0o100500, provider_binary),
                        ("codebadger/provider-init", 0o100500, init.replace(b"/codebadger/vsock-check", b"/codebadger/provider-check"))])
    if runtime_binary is not None:
        if len(runtime_binary) < 20 or len(runtime_binary) > 4 * 1024 * 1024 or runtime_binary[:4] != b"\x7fELF" or runtime_binary[18:20] != b"\xb7\x00":
            raise ValueError("Invalid runtime diagnostic")
        entries.extend([("codebadger/runtime-check", 0o100500, runtime_binary), *runtime_entries])
    return ramdisk + gzip.compress(cpio(entries), mtime=0)
