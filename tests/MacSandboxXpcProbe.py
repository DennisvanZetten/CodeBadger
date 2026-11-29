"""Local certificate-authenticated synthetic IPC; no VM/exit barrier proof."""
import argparse
from pathlib import Path
import plistlib
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
parser.add_argument("--expect-exit-blocked", action="store_true", help="Check known missing peer/process binding; NOT successful termination")
args = parser.parse_args()
bundle = args.bundle.resolve()
service = bundle / "Contents/XPCServices/CodeBadgerXpcProbe.xpc"
for path in (bundle, service):
    subprocess.run(["codesign", "--verify", "--strict", str(path)], check=True)
    result = subprocess.run(["codesign", "-d", "--entitlements", ":-", str(path)], check=True, capture_output=True)
    entitlements = plistlib.loads(result.stdout)
    if path == service:
        if entitlements != {"com.apple.security.app-sandbox": True, "com.apple.security.virtualization": True}:
            raise RuntimeError("XPC service privileges changed")
    elif entitlements.get("com.apple.security.app-sandbox") is not True or set(entitlements) - {
            "com.apple.security.app-sandbox", "com.apple.security.network.client", "com.apple.security.cs.allow-jit"}:
        raise RuntimeError("Parent privileges changed")
with (service / "Contents/Info.plist").open("rb") as stream:
    info = plistlib.load(stream)
    pin = info["CodeBadgerXpcCertificateSha1"]
if len(pin) != 40 or any(c not in "0123456789abcdef" for c in pin):
    raise RuntimeError("Invalid local certificate pin")
with (bundle / "Contents/Info.plist").open("rb") as stream:
    parent = plistlib.load(stream)
    executable = parent["CFBundleExecutable"]
if parent.get("CodeBadgerXpcCertificateSha1") != pin:
    raise RuntimeError("Parent/service certificate pin mismatch")
for path in (bundle, service):
    subprocess.run(["codesign", "--verify", "--strict", "-R", '=certificate leaf = H"' + pin + '"', str(path)], check=True)
result = subprocess.run([str(bundle / "Contents/MacOS" / executable), "--mac-sandbox-xpc-exit-check" if args.expect_exit_blocked else "--mac-sandbox-xpc-check"],
                        capture_output=True, text=True, timeout=45)
output = result.stdout + result.stderr
if args.expect_exit_blocked:
    if result.returncode != 2 or "mode=7 result=22 " not in output or "XPC process exit observation blocked: 22" not in output:
        raise RuntimeError("Expected fail-closed exit binding refusal missing:\n" + output[-5000:])
    print("PASS: kernel watch registration possible, authenticated peer/process binding missing; no exit command or successful revocation reported. Termination remains BLOCKED.")
    raise SystemExit(0)
if result.returncode != 0 or "MAC_SANDBOX_XPC_CHECK_PASS_NOT_VM_OR_TERMINATION_PROOF" not in output:
    raise RuntimeError("Certificate XPC probe failed:\n" + output[-5000:])
for mode, expected in ((0, 0), (1, 10), (4, 10), (2, 11), (5, 11), (6, 11), (3, 0)):
    if f"mode={mode} result={expected} " not in output:
        raise RuntimeError("Missing expected XPC result:\n" + output[-5000:])
print("PASS: isolated certificate-pinned XPC echo/stop-protocol; wrong identifier/certificate, sequence, extra fields and >64KiB refused. NOT VM/process-exit/revocation proof.")
