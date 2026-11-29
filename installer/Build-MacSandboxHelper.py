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
from MacSandboxRuntime import runtime_entries
from MacSandboxSdkRuntime import sdk_entries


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
                          Path(args.workspace_check).read_bytes() if args.workspace_check else None,
                          Path(args.provider_check).read_bytes() if args.provider_check else None,
                          Path(args.runtime_check).read_bytes() if args.runtime_check else None,
                          runtime_entries(args) if args.runtime_check else ())
    if args.sdk_runtime:
        from MacSandboxGuest import cpio
        import gzip
        sdk, icu = sdk_entries(args.sdk_runtime, args.sdk_runtime_sha256)
        if not args.vsock_check:
            sdk.insert(0, ("codebadger", 0o040700, b""))
        sdk.extend([
            ("codebadger/sdk-smoke.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/sdk-smoke.mjs").read_bytes()),
            ("codebadger/provider-transport.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/provider-transport.mjs").read_bytes()),
            ("codebadger/session-control.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/session-control.mjs").read_bytes()),
        ])
        init = f"""#!/bin/sh
set -e
/bin/busybox mkdir -p /root /tmp /proc /sys /dev
/bin/busybox mount -t proc proc /proc
/bin/busybox mount -t sysfs sysfs /sys
/bin/busybox mount -t devtmpfs devtmpfs /dev
/bin/busybox mkdir -p /dev/shm
/bin/busybox mount -t tmpfs tmpfs /dev/shm
export HOME=/root
export LD_LIBRARY_PATH=/usr/lib
export ICU_DATA=/usr/share/icu/{icu}
/codebadger/node /codebadger/sdk-smoke.mjs
while :; do /bin/busybox sleep 60; done
""".encode()
        sdk.append(("codebadger/sdk-init", 0o100500, init))
        if args.sdk_control_check:
            binary = Path(args.sdk_control_check).read_bytes()
            if len(binary) < 20 or len(binary) > 4 * 1024 * 1024 or binary[:6] != b"\x7fELF\x02\x01" or binary[18:20] != b"\xb7\x00":
                raise ValueError("Invalid guest control executable")
            sdk.append(("codebadger/control-check", 0o100500, binary))
            control_init = init.replace(b"/codebadger/node /codebadger/sdk-smoke.mjs", b"""/bin/busybox insmod /codebadger/vsock.ko
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport_common.ko
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport.ko
/codebadger/control-check""")
            sdk.append(("codebadger/sdk-control-init", 0o100500, control_init))
        if args.sdk_review_check:
            binary = Path(args.sdk_review_check).read_bytes()
            if len(binary) < 20 or len(binary) > 4 * 1024 * 1024 or binary[:6] != b"\x7fELF\x02\x01" or binary[18:20] != b"\xb7\x00":
                raise ValueError("Invalid guest review diagnostic")
            sdk.append(("codebadger/review-check", 0o100500, binary))
            workspace_init = init.replace(b"/codebadger/node /codebadger/sdk-smoke.mjs", b"""/bin/busybox insmod /codebadger/vsock.ko
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport_common.ko
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport.ko
/codebadger/workspace-transfer
export CODEBADGER_SDK_WORKSPACE_CHECK=1
/codebadger/node /codebadger/sdk-smoke.mjs
/codebadger/review-check""")
            sdk.append(("codebadger/sdk-workspace-init", 0o100500, workspace_init))
            if args.sdk_control_check:
                interactive_init = control_init.replace(b"/codebadger/control-check", b"""/codebadger/workspace-transfer
export CODEBADGER_SDK_WORKSPACE_CHECK=1
/codebadger/control-check
/codebadger/review-check""")
                sdk.append(("codebadger/sdk-interactive-init", 0o100500, interactive_init))
        if args.sdk_provider_proxy:
            binary = Path(args.sdk_provider_proxy).read_bytes()
            if len(binary) < 20 or len(binary) > 4 * 1024 * 1024 or binary[:6] != b"\x7fELF\x02\x01" or binary[18:20] != b"\xb7\x00":
                raise ValueError("Invalid static guest provider proxy")
            sdk.append(("codebadger/provider-proxy", 0o100500, binary))
            proxy_init = init.replace(b"/codebadger/node /codebadger/sdk-smoke.mjs", b"""/bin/busybox insmod /codebadger/vsock.ko
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport_common.ko
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport.ko
/bin/busybox mkdir -p /run/codebadger
/codebadger/provider-proxy &
proxy=$!
i=0
while [ ! -S /run/codebadger/provider.sock ]; do
  i=$((i + 1))
  [ "$i" -lt 100 ] || exit 2
  /bin/busybox sleep 0.05
done
export CODEBADGER_SDK_PROVIDER_CHECK=1
/codebadger/node /codebadger/sdk-smoke.mjs
kill "$proxy"
wait "$proxy" || true""")
            sdk.append(("codebadger/sdk-provider-init", 0o100500, proxy_init))
            if args.sdk_review_check:
                combined = proxy_init.replace(b"/bin/busybox mkdir -p /run/codebadger", b"/codebadger/workspace-transfer\n/bin/busybox mkdir -p /run/codebadger")
                combined = combined.replace(b"export CODEBADGER_SDK_PROVIDER_CHECK=1", b"export CODEBADGER_SDK_PROVIDER_CHECK=1\nexport CODEBADGER_SDK_WORKSPACE_CHECK=1")
                combined = combined.replace(b'wait "$proxy" || true', b'wait "$proxy" || true\n/codebadger/review-check')
                sdk.append(("codebadger/sdk-session-init", 0o100500, combined))
                if args.sdk_control_check:
                    multiplexed = combined.replace(b"/codebadger/node /codebadger/sdk-smoke.mjs", b"/codebadger/control-check")
                    sdk.append(("codebadger/sdk-mux-init", 0o100500, multiplexed))
        ramdisk += gzip.compress(cpio(sdk), mtime=0)
    (guest / "Image").write_bytes(image)
    (guest / "initramfs").write_bytes(ramdisk)
    (guest / "manifest.json").write_text(json.dumps({
        "schema": 1, "architecture": "aarch64",
        "vsockCheck": bool(args.vsock_check),
        "workspaceCheck": bool(args.workspace_check),
        "providerCheck": bool(args.provider_check),
        "runtimeCheck": bool(args.runtime_check),
        "sdkCheck": bool(args.sdk_runtime),
        "sdkProviderCheck": bool(args.sdk_provider_proxy),
        "sdkWorkspaceCheck": bool(args.sdk_review_check),
        "sdkSessionCheck": bool(args.sdk_review_check and args.sdk_provider_proxy),
        "sdkControlCheck": bool(args.sdk_control_check),
        "sdkInteractiveCheck": bool(args.sdk_control_check and args.sdk_review_check),
        "sdkMuxCheck": bool(args.sdk_control_check and args.sdk_review_check and args.sdk_provider_proxy),
        "sourceArchiveSha256": actual,
        "kernelSha256": hashlib.sha256(image).hexdigest(),
        "initramfsSha256": hashlib.sha256(ramdisk).hexdigest(),
    }, indent=2) + "\n")
    shutil.copyfile(source / "Info.plist", bundle / "Contents/Info.plist")
    if getattr(args, "launchservices_fixture", None):
        import plistlib
        import uuid
        fixture = uuid.UUID(hex=args.launchservices_fixture)
        if fixture.hex != args.launchservices_fixture or fixture.int == 0:
            raise ValueError("LaunchServices fixture requires a canonical nonempty UUID hex ID")
        info_path = bundle / "Contents/Info.plist"
        info = plistlib.loads(info_path.read_bytes())
        info["CodeBadgerLaunchServicesFixture"] = fixture.hex
        info_path.write_bytes(plistlib.dumps(info))
    isolation = bundle.parent / (bundle.stem + "-isolation.o")
    if isolation.exists():
        raise ValueError("Isolation build object already exists; choose another output name")
    try:
        subprocess.run(["xcrun", "clang", "-target", "arm64-apple-macos13.0", "-c",
                        str(source / "isolation.c"), "-o", str(isolation)], check=True)
        subprocess.run(["xcrun", "swiftc", "-O", "-target", "arm64-apple-macos13.0",
                        str(source / "main.swift"), str(source / "VsockCheck.swift"), str(source / "WorkspaceTransfer.swift"), str(source / "ProviderRelay.swift"), str(source / "ReviewCheck.swift"), str(source / "ReviewSpool.swift"), str(source / "ControlRelay.swift"), str(source / "HostInputMux.swift"), str(isolation), "-o", str(executable)], check=True)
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
    parser.add_argument("--provider-check", help="Static ARM64 provider diagnostic; requires --vsock-check")
    parser.add_argument("--runtime-check", help="Static ARM64 runtime diagnostic; requires --vsock-check and verified archives")
    parser.add_argument("--launchservices-fixture", help="Local boot-only independent-launch probe UUID hex; NEVER a distribution bundle")
    parser.add_argument("--sdk-runtime", help="Offline diagnostic Linux Node/SDK/runtime archive")
    parser.add_argument("--sdk-runtime-sha256", help="Trusted checksum of the offline SDK archive")
    parser.add_argument("--sdk-provider-proxy", help="Static guest provider proxy; requires --sdk-runtime and --vsock-check")
    parser.add_argument("--sdk-review-check", help="Static review diagnostic; requires SDK runtime, vsock and workspace transfer")
    parser.add_argument("--sdk-control-check", help="Static control executable; requires SDK runtime and vsock modules")
    for name in ("opencode", "libgcc", "libstdcpp"):
        parser.add_argument("--" + name + "-archive")
        parser.add_argument("--" + name + "-sha256")
    args = parser.parse_args()
    if bool(args.sdk_runtime) != bool(args.sdk_runtime_sha256):
        parser.error("SDK runtime path and trusted SHA-256 must be supplied together")
    if args.sdk_runtime and args.runtime_check:
        parser.error("Use separate diagnostic bundles for the CLI and SDK runtimes")
    if args.sdk_provider_proxy and (not args.sdk_runtime or not args.vsock_check):
        parser.error("SDK provider proxy requires an offline SDK runtime and vsock modules")
    if args.sdk_review_check and (not args.sdk_runtime or not args.vsock_check or not args.workspace_check):
        parser.error("SDK review diagnostic requires SDK runtime, vsock modules and workspace transfer")
    if args.sdk_control_check and (not args.sdk_runtime or not args.vsock_check):
        parser.error("SDK control diagnostic requires runtime and vsock modules")
    if (args.workspace_check or args.provider_check or args.runtime_check) and not args.vsock_check:
        parser.error("workspace/provider diagnostics require --vsock-check")
    if args.runtime_check and any(not getattr(args, name + suffix) for name in ("opencode", "libgcc", "libstdcpp") for suffix in ("_archive", "_sha256")):
        parser.error("Runtime diagnostics require all archive paths and trusted SHA-256 values")
    build(args)
