"""Build a local synthetic XPC service + Catalyst bridge, not a VM runtime."""
import argparse
import gzip
import hashlib
import json
from pathlib import Path
import plistlib
import re
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
from MacSandboxGuest import cpio
from MacSandboxSdkRuntime import sdk_entries

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("output", type=Path)
parser.add_argument("--sign", required=True, help="Explicit local test signing certificate identity")
parser.add_argument("--certificate-sha1", required=True, help="Exact lowercase test certificate SHA-1 pin")
parser.add_argument("--guest-helper", required=True, type=Path, help="Verified local helper bundle supplying fixed guest resources")
parser.add_argument("--general-control", type=Path, help="Static ARM64 guest control parent compiled with CODEBADGER_GENERAL_RUNNER")
parser.add_argument("--workspace-transfer", type=Path, help="Static ARM64 selected snapshot import executable")
parser.add_argument("--review-check", type=Path, help="Static ARM64 bounded review capture executable")
parser.add_argument("--provider-proxy", type=Path, help="Static ARM64 host-provider relay executable")
parser.add_argument("--vsock-check", type=Path, help="Static ARM64 vsock module/boot check executable")
parser.add_argument("--sdk-runtime", type=Path, help="Offline SDK runtime archive")
parser.add_argument("--sdk-runtime-sha256", help="Trusted SHA-256 for offline SDK runtime archive")
args = parser.parse_args()
args.output = Path(args.output).resolve()
if len(args.certificate_sha1) != 40 or any(c not in "0123456789abcdef" for c in args.certificate_sha1):
    raise ValueError("Canonical certificate pin required")
if bool(args.sdk_runtime) != bool(args.sdk_runtime_sha256):
    raise ValueError("SDK runtime archive and trusted checksum must be supplied together")
if not args.general_control and any((args.provider_proxy, args.vsock_check, args.sdk_runtime)):
    raise ValueError("Provider, vsock and SDK runtime inputs require --general-control")
if args.general_control and any(value is None for value in
        (args.workspace_transfer, args.review_check, args.provider_proxy, args.vsock_check, args.sdk_runtime)):
    raise ValueError("General owned-session runner requires explicit workspace/review/provider/vsock binaries and SDK archive")

def read_guest_binary(path, label):
    binary = path.read_bytes()
    if len(binary) < 20 or len(binary) > 4 * 1024 * 1024 or binary[:6] != b"\x7fELF\x02\x01" or binary[18:20] != b"\xb7\x00":
        raise ValueError("Invalid static ARM64 guest " + label)
    return binary

guest_binaries = {label: read_guest_binary(path, label) for label, path in (
    ("general-control", args.general_control), ("workspace-transfer", args.workspace_transfer),
    ("review-check", args.review_check), ("provider-proxy", args.provider_proxy), ("vsock-check", args.vsock_check)) if path}
sdk_runtime = []
sdk_icu = None
if args.sdk_runtime:
    sdk_archive = args.sdk_runtime.resolve()
    if not sdk_archive.is_file():
        raise ValueError("SDK diagnostic archive missing")
    sdk_sha = hashlib.sha256(sdk_archive.read_bytes()).hexdigest()
    if sdk_sha != args.sdk_runtime_sha256.lower():
        raise ValueError("SDK runtime checksum mismatch")
    sdk_runtime, sdk_icu = sdk_entries(sdk_archive, sdk_sha)

guest_entries = []
if args.general_control:
    repository = Path(__file__).resolve().parents[1]
    guest_entries = [
        ("codebadger/general-control", 0o100500, guest_binaries["general-control"]),
        ("codebadger/general-session-init", 0o100500, b""),
        ("codebadger/sdk-runner.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/sdk-runner.mjs").read_bytes()),
        ("codebadger/session-config.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/session-config.mjs").read_bytes()),
        ("codebadger/session-control.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/session-control.mjs").read_bytes()),
        ("codebadger/provider-transport.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/provider-transport.mjs").read_bytes()),
        ("codebadger/provider-proxy", 0o100500, guest_binaries["provider-proxy"]),
        ("codebadger/workspace-transfer", 0o100500, guest_binaries["workspace-transfer"]),
        ("codebadger/review-check", 0o100500, guest_binaries["review-check"]),
        ("codebadger/vsock-check", 0o100500, guest_binaries["vsock-check"]),
        *sdk_runtime,
    ]
else:
    guest_entries = [("codebadger/" + name, 0o100500, guest_binaries[name])
                     for name in ("workspace-transfer", "review-check") if name in guest_binaries]
guest_names = [name for name, _, _ in guest_entries]
if len(guest_names) != len(set(guest_names)):
    raise ValueError("Guest initramfs overlays contain duplicate paths")

root = args.output.resolve()
repository = Path(__file__).resolve().parents[1]
if root == repository or repository in root.parents:
    raise ValueError("Choose a diagnostic output directory outside the repository")
if root.exists():
    raise ValueError("Choose a new approved output directory; nothing is overwritten")
source = Path(__file__).resolve().parents[1] / "Platforms/MacCatalyst/SandboxHelper"
guest_helper = args.guest_helper.resolve()
subprocess.run(["codesign", "--verify", "--strict", str(guest_helper)], check=True)
helper_guest = guest_helper / "Contents/Resources/guest"
if not (helper_guest / "initramfs").is_file() or not (helper_guest / "manifest.json").is_file():
    raise ValueError("Verified helper guest image is incomplete")
if args.general_control:
    runtime_bytes = gzip.decompress((helper_guest / "initramfs").read_bytes())
    versions = set(re.findall(rb"export ICU_DATA=/usr/share/icu/([0-9]+\.[0-9]+)", runtime_bytes))
    if len(versions) != 1:
        raise ValueError("Exactly one bundled ICU version required for general init")
    icu = versions.pop().decode("ascii")
    if sdk_icu != icu:
        raise ValueError("SDK archive ICU version does not match helper runtime")
    bootstrap = b"""#!/bin/sh
set -e
/bin/busybox mkdir -p /root /tmp /proc /sys /dev
/bin/busybox mount -t proc proc /proc
/bin/busybox mount -t sysfs sysfs /sys
/bin/busybox mount -t devtmpfs devtmpfs /dev
/bin/busybox mkdir -p /dev/shm /run/codebadger
/bin/busybox mount -t tmpfs tmpfs /dev/shm
export HOME=/root
export LD_LIBRARY_PATH=/usr/lib
"""
init = bootstrap + (f"export ICU_DATA=/usr/share/icu/{icu}\n".encode()) + b"""
/bin/busybox insmod /codebadger/vsock.ko
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport_common.ko
/bin/busybox insmod /codebadger/vmw_vsock_virtio_transport.ko
/codebadger/workspace-transfer
/codebadger/provider-proxy &
proxy=$!
i=0
while [ ! -S /run/codebadger/provider.sock ]; do
  i=$((i + 1))
  [ "$i" -lt 100 ] || exit 2
  /bin/busybox sleep 0.05
done
/codebadger/general-control
kill "$proxy"
wait "$proxy" || true
/codebadger/review-check
while :; do /bin/busybox sleep 60; done
"""
guest_entries[1] = ("codebadger/general-session-init", 0o100500, init)
service = root / "CodeBadgerXpcProbe.xpc"
(service / "Contents/MacOS").mkdir(parents=True)
info = {"CFBundleIdentifier": "com.local.codebadger.sandbox-xpc-probe", "CFBundleExecutable": "CodeBadgerXpcProbe",
        "CFBundlePackageType": "XPC!", "CFBundleVersion": "1", "XPCService": {"ServiceType": "Application"},
        "CodeBadgerXpcCertificateSha1": args.certificate_sha1}
(service / "Contents/Info.plist").write_bytes(plistlib.dumps(info))
isolation = root / "isolation.o"
subprocess.run(["xcrun", "clang", "-target", "arm64-apple-macos13.0", "-c", str(source / "isolation.c"), "-o", str(isolation)], check=True)
subprocess.run(["xcrun", "clang", "-target", "arm64-apple-macos13.0", "-fobjc-arc", "-fblocks", "-Wall", "-Wextra", "-Werror",
                str(source / "XpcProbeService.m"), str(source / "XpcSupervisorProbe.m"), str(source / "XpcWorkerSupervisorProbe.m"),
                str(source / "XpcSupervisorEndpoint.m"), str(isolation),
                "-framework", "Foundation", "-framework", "Security", "-framework", "AppKit",
                "-o", str(service / "Contents/MacOS/CodeBadgerXpcProbe")], check=True)
subprocess.run(["codesign", "--sign", args.sign, "--entitlements", str(source / "Entitlements.plist"), str(service)], check=True)
worker = service / "Contents/XPCServices/CodeBadgerXpcWorker.xpc"
(worker / "Contents/MacOS").mkdir(parents=True)
worker_info = {**info, "CFBundleIdentifier": "com.local.codebadger.sandbox-xpc-worker", "CFBundleExecutable": "CodeBadgerXpcWorker"}
if args.general_control:
    worker_info["CodeBadgerGeneralRunner"] = True
(worker / "Contents/Info.plist").write_bytes(plistlib.dumps(worker_info))
import shutil
shutil.copytree(guest_helper / "Contents/Resources/guest", worker / "Contents/Resources/guest")
guest = worker / "Contents/Resources/guest"
ramdisk = guest / "initramfs"
if guest_entries:
    ramdisk.write_bytes(ramdisk.read_bytes() + gzip.compress(cpio(guest_entries), mtime=0))
    manifest_file = guest / "manifest.json"
    manifest = json.loads(manifest_file.read_text())
    manifest["initramfsSha256"] = hashlib.sha256(ramdisk.read_bytes()).hexdigest()
    if args.general_control:
        manifest["generalRunner"] = True
        manifest["sdkWorkspaceCheck"] = True
        manifest["sdkProviderCheck"] = True
        manifest["sdkSessionCheck"] = True
        manifest["sdkInteractiveCheck"] = True
        manifest["sdkMuxCheck"] = True
    manifest_file.write_text(json.dumps(manifest, indent=2) + "\n")
worker_object = root / "worker.o"
limits_object = root / "worker-limits.o"
subprocess.run(["xcrun", "clang", "-target", "arm64-apple-macos13.0", "-Wall", "-Wextra", "-Werror", "-c",
                str(source / "XpcWorkerLimits.c"), "-o", str(limits_object)], check=True)
subprocess.run(["xcrun", "clang", "-target", "arm64-apple-macos13.0", "-fobjc-arc", "-fblocks", "-Wall", "-Wextra", "-Werror",
                "-c", str(source / "XpcWorkerProbe.m"), "-o", str(worker_object)], check=True)
subprocess.run(["xcrun", "swiftc", "-O", "-D", "CODEBADGER_XPC_WORKER", "-parse-as-library", "-target", "arm64-apple-macos13.0",
                str(source / "XpcWorkerVm.swift"), str(source / "VsockCheck.swift"), str(source / "WorkspaceTransfer.swift"),
                str(source / "ReviewCheck.swift"), str(source / "ReviewSpool.swift"), str(worker_object), str(isolation),
                str(limits_object),
                str(source / "XpcProviderRelay.swift"),
                str(source / "XpcControlRelay.swift"),
                "-o", str(worker / "Contents/MacOS/CodeBadgerXpcWorker")], check=True)
subprocess.run(["codesign", "--sign", args.sign, "--entitlements", str(source / "Entitlements.plist"), str(worker)], check=True)
subprocess.run(["codesign", "--force", "--sign", args.sign, "--entitlements", str(source / "Entitlements.plist"), str(service)], check=True)
obj = root / "XpcProbeBridge.o"
subprocess.run(["xcrun", "clang", "-target", "arm64-apple-ios17.0-macabi", "-fobjc-arc", "-fblocks", "-Wall", "-Wextra", "-Werror",
                "-c", str(source / "XpcProbeBridge.m"), "-o", str(obj)], check=True)
endpoint_object = root / "endpoint.o"
subprocess.run(["xcrun", "clang", "-target", "arm64-apple-ios17.0-macabi", "-fobjc-arc", "-fblocks", "-Wall", "-Wextra", "-Werror",
                "-DCODEBADGER_CATALYST_ENDPOINT", "-c", str(source / "XpcSupervisorEndpoint.m"), "-o", str(endpoint_object)], check=True)
subprocess.run(["xcrun", "ar", "rcs", str(root / "libCodeBadgerXpcProbe.a"), str(obj), str(endpoint_object)], check=True)
print(root)
