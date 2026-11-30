"""Build a local synthetic XPC service + Catalyst bridge, not a VM runtime."""
import argparse
from pathlib import Path
import plistlib
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("output", type=Path)
parser.add_argument("--sign", required=True, help="Explicit local test signing certificate identity")
parser.add_argument("--certificate-sha1", required=True, help="Exact lowercase test certificate SHA-1 pin")
parser.add_argument("--guest-helper", required=True, type=Path, help="Verified local helper bundle supplying fixed guest resources")
parser.add_argument("--general-control", type=Path, help="Static ARM64 guest control parent compiled with CODEBADGER_GENERAL_RUNNER")
args = parser.parse_args()
if len(args.certificate_sha1) != 40 or any(c not in "0123456789abcdef" for c in args.certificate_sha1):
    raise ValueError("Canonical certificate pin required")
root = args.output.resolve()
repository = Path(__file__).resolve().parents[1]
if root == repository or repository in root.parents:
    raise ValueError("Choose a diagnostic output directory outside the repository")
if root.exists():
    raise ValueError("Choose a new approved output directory; nothing is overwritten")
source = Path(__file__).resolve().parents[1] / "Platforms/MacCatalyst/SandboxHelper"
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
guest_helper = args.guest_helper.resolve()
subprocess.run(["codesign", "--verify", "--strict", str(guest_helper)], check=True)
shutil.copytree(guest_helper / "Contents/Resources/guest", worker / "Contents/Resources/guest")
if args.general_control:
    import gzip
    import hashlib
    import json
    from MacSandboxGuest import cpio
    binary = args.general_control.read_bytes()
    if len(binary) < 20 or len(binary) > 4 * 1024 * 1024 or binary[:6] != b"\x7fELF\x02\x01" or binary[18:20] != b"\xb7\x00":
        raise ValueError("Bounded static ARM64 guest parent required")
    guest = worker / "Contents/Resources/guest"
    ramdisk = guest / "initramfs"
    runtime_bytes = gzip.decompress(ramdisk.read_bytes())
    import re
    versions = set(re.findall(rb"export ICU_DATA=/usr/share/icu/([0-9]+\.[0-9]+)", runtime_bytes))
    if len(versions) != 1:
        raise ValueError("Exactly one bundled ICU version required for general init")
    icu = versions.pop().decode("ascii")
    init = f"""#!/bin/sh
set -e
/bin/busybox mkdir -p /root /tmp /proc /sys /dev
/bin/busybox mount -t proc proc /proc
/bin/busybox mount -t sysfs sysfs /sys
/bin/busybox mount -t devtmpfs devtmpfs /dev
/bin/busybox mkdir -p /dev/shm /run/codebadger
/bin/busybox mount -t tmpfs tmpfs /dev/shm
export HOME=/root
export LD_LIBRARY_PATH=/usr/lib
export ICU_DATA=/usr/share/icu/{icu}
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
""".encode()
    ramdisk.write_bytes(ramdisk.read_bytes() + gzip.compress(cpio([
        ("codebadger/general-control", 0o100500, binary),
        ("codebadger/general-session-init", 0o100500, init),
        ("codebadger/sdk-runner.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/sdk-runner.mjs").read_bytes()),
        ("codebadger/session-config.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/session-config.mjs").read_bytes()),
        ("codebadger/session-control.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/session-control.mjs").read_bytes()),
        ("codebadger/provider-transport.mjs", 0o100500, (repository / "Resources/Raw/mac-sandbox/provider-transport.mjs").read_bytes()),
    ]), mtime=0))
    manifest_file = guest / "manifest.json"
    manifest = json.loads(manifest_file.read_text())
    manifest["initramfsSha256"] = hashlib.sha256(ramdisk.read_bytes()).hexdigest()
    manifest["generalRunner"] = True
    manifest_file.write_text(json.dumps(manifest, indent=2))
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
