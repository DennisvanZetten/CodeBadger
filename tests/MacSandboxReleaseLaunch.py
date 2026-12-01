"""Fixed local Release launch probe; does not approve release distribution."""
import argparse
from pathlib import Path
import plistlib
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
parser.add_argument("--expect-spawn-refusal", action="store_true",
                    help="Regression check for the currently known sandboxed-parent refusal")
args = parser.parse_args()
bundle = args.bundle.resolve()
helper = bundle / "Contents/Helpers/CodeBadgerSandboxHelper.app"


def signature(path):
    subprocess.run(["codesign", "--verify", "--strict", str(path)], check=True)
    result = subprocess.run(["codesign", "-d", "--entitlements", ":-", str(path)],
                            check=True, capture_output=True)
    return plistlib.loads(result.stdout)


parent_entitlements = signature(bundle)
if parent_entitlements.get("com.apple.security.app-sandbox") is not True:
    raise RuntimeError("Parent is not sandboxed")
if set(parent_entitlements) - {"com.apple.security.app-sandbox", "com.apple.security.network.client",
                               "com.apple.security.cs.allow-jit"}:
    raise RuntimeError("Unexpected parent privilege")
if signature(helper) != {"com.apple.security.app-sandbox": True,
                          "com.apple.security.virtualization": True}:
    raise RuntimeError("Helper privileges changed")
standalone = subprocess.run([str(helper / "Contents/MacOS/CodeBadgerSandboxHelper"), "--boot-check"],
                            capture_output=True, text=True, timeout=65)
events = [line for line in standalone.stdout.splitlines() if line]
expected = ["isolation-verified", "configuration-valid", "vm-started", "guest-booted", "vm-stopped"]
import json
decoded = [json.loads(line) for line in events]
if standalone.returncode != 0 or [item["event"] for item in decoded] != expected:
    raise RuntimeError("Standalone Release helper failed:\n" + standalone.stdout + standalone.stderr)
if decoded[0] != {"event": "isolation-verified", "hostFilesDenied": True, "networkDenied": True} or \
        decoded[1] != {"event": "configuration-valid", "networkDevices": 0, "sharedDirectories": 0, "socketDevices": 1}:
    raise RuntimeError("Standalone helper isolation mismatch")
with (bundle / "Contents/Info.plist").open("rb") as stream:
    executable = plistlib.load(stream)["CFBundleExecutable"]
process = subprocess.run([str(bundle / "Contents/MacOS" / executable)],
                         capture_output=True, text=True, timeout=95)
output = process.stdout + process.stderr
if args.expect_spawn_refusal:
    if process.returncode != 2 or "MAC_SANDBOX_RELEASE_LAUNCH_CHECK_FAILED" not in output or \
            "RELEASE_LAUNCH_CHILD_FAILED" not in output or "exit=133 stdout= stderr=" not in output:
        raise RuntimeError("Known refusal not reproduced:\n" + output[-6000:])
    print("PASS: known Release spawn refusal reproduced; same helper boots standalone, parent/helper privileges unchanged. Release launch remains BLOCKED.")
elif process.returncode != 0 or "MAC_SANDBOX_RELEASE_LAUNCH_CHECK_PASS" not in output:
    raise RuntimeError("Release launch BLOCKED:\n" + output[-6000:])
else:
    print("PASS: local fixed Release boot launch; NOT distribution, hardened-runtime or session approval")
