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
                str(source / "XpcProbeService.m"), str(source / "XpcSupervisorProbe.m"), str(source / "XpcWorkerSupervisorProbe.m"), str(isolation),
                "-framework", "Foundation", "-framework", "Security", "-framework", "AppKit",
                "-o", str(service / "Contents/MacOS/CodeBadgerXpcProbe")], check=True)
subprocess.run(["codesign", "--sign", args.sign, "--entitlements", str(source / "Entitlements.plist"), str(service)], check=True)
worker = service / "Contents/XPCServices/CodeBadgerXpcWorker.xpc"
(worker / "Contents/MacOS").mkdir(parents=True)
worker_info = {**info, "CFBundleIdentifier": "com.local.codebadger.sandbox-xpc-worker", "CFBundleExecutable": "CodeBadgerXpcWorker"}
(worker / "Contents/Info.plist").write_bytes(plistlib.dumps(worker_info))
import shutil
guest_helper = args.guest_helper.resolve()
subprocess.run(["codesign", "--verify", "--strict", str(guest_helper)], check=True)
shutil.copytree(guest_helper / "Contents/Resources/guest", worker / "Contents/Resources/guest")
worker_object = root / "worker.o"
subprocess.run(["xcrun", "clang", "-target", "arm64-apple-macos13.0", "-fobjc-arc", "-fblocks", "-Wall", "-Wextra", "-Werror",
                "-c", str(source / "XpcWorkerProbe.m"), "-o", str(worker_object)], check=True)
subprocess.run(["xcrun", "swiftc", "-O", "-D", "CODEBADGER_XPC_WORKER", "-parse-as-library", "-target", "arm64-apple-macos13.0",
                str(source / "XpcWorkerVm.swift"), str(source / "VsockCheck.swift"), str(source / "WorkspaceTransfer.swift"),
                str(source / "ReviewCheck.swift"), str(source / "ReviewSpool.swift"), str(worker_object), str(isolation),
                str(source / "XpcProviderRelay.swift"),
                str(source / "XpcControlRelay.swift"),
                "-o", str(worker / "Contents/MacOS/CodeBadgerXpcWorker")], check=True)
subprocess.run(["codesign", "--sign", args.sign, "--entitlements", str(source / "Entitlements.plist"), str(worker)], check=True)
subprocess.run(["codesign", "--force", "--sign", args.sign, "--entitlements", str(source / "Entitlements.plist"), str(service)], check=True)
obj = root / "XpcProbeBridge.o"
subprocess.run(["xcrun", "clang", "-target", "arm64-apple-ios17.0-macabi", "-fobjc-arc", "-fblocks", "-Wall", "-Wextra", "-Werror",
                "-c", str(source / "XpcProbeBridge.m"), "-o", str(obj)], check=True)
subprocess.run(["xcrun", "ar", "rcs", str(root / "libCodeBadgerXpcProbe.a"), str(obj)], check=True)
print(root)
