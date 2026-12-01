"""External evidence for native LS launch from a sandboxed Catalyst parent.

Not authenticated production IPC and not a revocation/termination barrier test.
"""
import argparse
import json
from pathlib import Path
import plistlib
import subprocess
import time
import uuid

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
args = parser.parse_args()
bundle = args.bundle.resolve()
helper = bundle / "Contents/Helpers/CodeBadgerSandboxHelper.app"
for path in (bundle, helper):
    subprocess.run(["codesign", "--verify", "--strict", str(path)], check=True)
    result = subprocess.run(["codesign", "-d", "--entitlements", ":-", str(path)],
                            check=True, capture_output=True)
    entitlements = plistlib.loads(result.stdout)
    if path == helper:
        if entitlements != {"com.apple.security.app-sandbox": True, "com.apple.security.virtualization": True}:
            raise RuntimeError("Helper rights changed")
    elif entitlements.get("com.apple.security.app-sandbox") is not True or set(entitlements) - {
            "com.apple.security.app-sandbox", "com.apple.security.network.client", "com.apple.security.cs.allow-jit"}:
        raise RuntimeError("Parent rights changed")
with (helper / "Contents/Info.plist").open("rb") as stream:
    info = plistlib.load(stream)
fixture = info["CodeBadgerLaunchServicesFixture"]
if uuid.UUID(hex=fixture).hex != fixture:
    raise RuntimeError("Invalid diagnostic fixture")
record = Path.home() / "Library/Containers" / info["CFBundleIdentifier"] / "Data/Library/Caches" / ("codebadger-ls-" + fixture + ".jsonl")
previous = record.stat().st_mtime_ns if record.exists() else None
with (bundle / "Contents/Info.plist").open("rb") as stream:
    executable = plistlib.load(stream)["CFBundleExecutable"]
process = subprocess.run([str(bundle / "Contents/MacOS" / executable), "--mac-sandbox-launchservices-check"],
                         capture_output=True, text=True, timeout=90)
if process.returncode != 0 or "LAUNCHSERVICES_REQUEST_ACCEPTED_NOT_BOOT_PROOF" not in process.stdout + process.stderr:
    raise RuntimeError("Parent launch failed:\n" + process.stdout + process.stderr)
deadline = time.monotonic() + 60
while time.monotonic() < deadline:
    if record.exists() and record.stat().st_mtime_ns != previous:
        data = record.read_bytes()
        if len(data) > 16384:
            raise RuntimeError("Unbounded diagnostic evidence")
        events = [json.loads(line) for line in data.splitlines()]
        if events and events[-1].get("event") == "vm-stopped":
            break
    time.sleep(0.1)
else:
    raise RuntimeError("No fresh completed boot evidence after native LS launch")
if [event["event"] for event in events] != ["isolation-verified", "configuration-valid", "vm-started", "guest-booted", "vm-stopped"] or \
        events[0] != {"event": "isolation-verified", "hostFilesDenied": True, "networkDenied": True} or \
        events[1] != {"event": "configuration-valid", "networkDevices": 0, "sharedDirectories": 0, "socketDevices": 1}:
    raise RuntimeError("Isolation/boot/shutdown mismatch")
print("PASS: native LaunchServices from sandboxed Catalyst independently boots/stops isolated helper; external evidence only, no authenticated IPC/process-exit/revocation proof")
