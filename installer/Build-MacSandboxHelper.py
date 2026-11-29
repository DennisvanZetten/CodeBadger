#!/usr/bin/env python3
"""Build an isolated native macOS boot-check helper. Never packages the MAUI app."""
import argparse
import hashlib
import json
from pathlib import Path
import platform
import shutil
import struct
import subprocess
import tarfile
import zlib
from MacSandboxGuest import overlay


def kernel_image(data):
    """Alpine ARM64 vmlinuz is an EFI zboot wrapper, not a raw Linux Image."""
    if data[56:60] == b"ARM\x64":
        return data
    if data[:8] != b"MZ\0\0zimg" or data[24:28] != b"gzip":
        raise ValueError("Unsupported ARM64 kernel wrapper")
    offset, length = struct.unpack_from("<II", data, 8)
    if offset < 64 or length < 1 or offset + length > len(data):
        raise ValueError("Invalid compressed kernel bounds")
    decoder = zlib.decompressobj(31)
    image = decoder.decompress(data[offset:offset + length], 128 * 1024 * 1024 + 1)
    if len(image) > 128 * 1024 * 1024 or not decoder.eof or image[56:60] != b"ARM\x64":
        raise ValueError("Invalid or oversized decompressed ARM64 Linux Image")
    return image


def build(args):
    if platform.system() != "Darwin" or platform.machine() != "arm64":
        raise ValueError("The boot-check milestone currently supports Apple Silicon only")
    archive = Path(args.archive).resolve()
    actual = hashlib.sha256(archive.read_bytes()).hexdigest()
    if len(args.sha256) != 64 or actual != args.sha256.lower():
        raise ValueError("Netboot archive SHA-256 does not match the trusted release checksum")
    bundle = Path(args.output).resolve()
    repository = Path(__file__).resolve().parent.parent
    if bundle.suffix != ".app" or bundle == repository or repository in bundle.parents:
        raise ValueError("Choose a .app output directory outside the repository")
    if bundle.exists():
        raise ValueError("Output already exists; choose a new path (nothing will be overwritten)")
    source = repository / "Platforms/MacCatalyst/SandboxHelper"
    guest = bundle / "Contents/Resources/guest"
    executable = bundle / "Contents/MacOS/CodeBadgerSandboxHelper"
    guest.mkdir(parents=True)
    executable.parent.mkdir(parents=True)
    with tarfile.open(archive, "r:gz") as tar:
        # Read exact regular entries; never extract archive-supplied paths/links.
        entries = {}
        names = ["boot/vmlinuz-virt", "boot/initramfs-virt"]
        if args.vsock_check:
            names.append("boot/modloop-virt")
        for name in names:
            matches = [m for m in tar.getmembers() if m.name.removeprefix("./") == name]
            if len(matches) != 1 or not matches[0].isfile() or not 0 < matches[0].size <= 128 * 1024 * 1024:
                raise ValueError("Invalid or duplicate netboot entry: " + name)
            with tar.extractfile(matches[0]) as stream:
                entries[name] = stream.read()
    image = kernel_image(entries["boot/vmlinuz-virt"])
    ramdisk = entries["boot/initramfs-virt"]
    if args.vsock_check:
        ramdisk = overlay(ramdisk, entries["boot/modloop-virt"], Path(args.vsock_check).read_bytes(),
                          Path(args.workspace_check).read_bytes() if args.workspace_check else None)
    (guest / "Image").write_bytes(image)
    (guest / "initramfs").write_bytes(ramdisk)
    (guest / "manifest.json").write_text(json.dumps({
        "schema": 1, "architecture": "aarch64",
        "vsockCheck": bool(args.vsock_check),
        "workspaceCheck": bool(args.workspace_check),
        "sourceArchiveSha256": actual,
        "kernelSha256": hashlib.sha256(image).hexdigest(),
        "initramfsSha256": hashlib.sha256(ramdisk).hexdigest(),
    }, indent=2) + "\n")
    shutil.copyfile(source / "Info.plist", bundle / "Contents/Info.plist")
    isolation = bundle.parent / (bundle.stem + "-isolation.o")
    if isolation.exists():
        raise ValueError("Isolation build object already exists; choose another output name")
    try:
        subprocess.run(["xcrun", "clang", "-target", "arm64-apple-macos13.0", "-c",
                        str(source / "isolation.c"), "-o", str(isolation)], check=True)
        subprocess.run(["xcrun", "swiftc", "-O", "-target", "arm64-apple-macos13.0",
                        str(source / "main.swift"), str(source / "VsockCheck.swift"), str(source / "WorkspaceTransfer.swift"), str(isolation), "-o", str(executable)], check=True)
    finally:
        if isolation.exists():
            isolation.unlink()
    subprocess.run(["codesign", "--force", "--sign", args.sign,
                    "--entitlements", str(source / "Entitlements.plist"), str(bundle)], check=True)
    subprocess.run(["codesign", "--verify", "--strict", str(bundle)], check=True)
    print(bundle)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", required=True)
    parser.add_argument("--sha256", required=True, help="Trusted upstream archive checksum, not a downloaded manifest")
    parser.add_argument("--output", required=True, help="New .app directory outside the repository")
    parser.add_argument("--sign", default="-", help="Signing identity; '-' is local ad-hoc development only")
    parser.add_argument("--vsock-check", help="Locally compiled static ARM64 Linux diagnostic; requires dissect.squashfs")
    parser.add_argument("--workspace-check", help="Static ARM64 workspace diagnostic; requires --vsock-check")
    args = parser.parse_args()
    if args.workspace_check and not args.vsock_check:
        parser.error("--workspace-check requires --vsock-check")
    build(args)
