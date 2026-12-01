"""Run the real Apple Silicon boot check against a previously built helper."""
import argparse
import json
from pathlib import Path
import plistlib
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
parser.add_argument("--vsock", action="store_true")
parser.add_argument("--runtime", action="store_true")
parser.add_argument("--sdk", action="store_true")
args = parser.parse_args()
bundle = args.bundle.resolve()
executable = bundle / "Contents/MacOS/CodeBadgerSandboxHelper"
subprocess.run(["codesign", "--verify", "--strict", str(bundle)], check=True)
signed = subprocess.run(["codesign", "-d", "--entitlements", ":-", str(bundle)],
                        check=True, capture_output=True)
entitlements = plistlib.loads(signed.stdout)
assert entitlements == {
    "com.apple.security.app-sandbox": True,
    "com.apple.security.virtualization": True,
}, entitlements
boot = subprocess.run([str(executable), "--sdk-check" if args.sdk else "--runtime-check" if args.runtime else "--vsock-check" if args.vsock else "--boot-check"],
                      check=True, capture_output=True, text=True, timeout=75)
events = [json.loads(line) for line in boot.stdout.splitlines()]
assert [event["event"] for event in events] == [
    "isolation-verified", "configuration-valid", "vm-started", "sdk-verified" if args.sdk else "runtime-verified" if args.runtime else "vsock-verified" if args.vsock else "guest-booted", "vm-stopped",
], events
assert events[0]["hostFilesDenied"] is True
assert events[0]["networkDenied"] is True
assert events[1]["networkDevices"] == 0
assert events[1]["sharedDirectories"] == 0
assert events[1]["socketDevices"] == 1
for arguments in ([], ["--start"], ["--boot-check", "/a/repository"]):
    refused = subprocess.run([str(executable), *arguments],
                             capture_output=True, text=True, timeout=10)
    assert refused.returncode == 2, refused
    assert json.loads(refused.stdout)["event"] == "failed", refused.stdout
print("PASS: signed sandboxed helper boots/stops Linux; no network/shared directories; session arguments refused")
