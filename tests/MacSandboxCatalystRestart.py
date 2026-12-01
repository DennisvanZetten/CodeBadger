"""Three actual Catalyst launches; fixed private fixture, no VM/network/keys."""
import argparse
from pathlib import Path
import plistlib
import subprocess
import uuid

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
args = parser.parse_args()
bundle = args.bundle.resolve()
subprocess.run(["codesign", "--verify", "--strict", str(bundle)], check=True)
with (bundle / "Contents/Info.plist").open("rb") as stream:
    executable = plistlib.load(stream)["CFBundleExecutable"]
fixture = uuid.uuid4().hex
for stage in ("prepare", "discard", "empty"):
    process = subprocess.run([str(bundle / "Contents/MacOS" / executable),
                              "--mac-sandbox-restart-check", stage, fixture],
                             capture_output=True, text=True, timeout=45)
    output = process.stdout + process.stderr
    if process.returncode != 0 or "MAC_SANDBOX_RESTART_CHECK_PASS " + stage not in output:
        raise RuntimeError("Catalyst restart failed at " + stage + ":\n" + output[-4000:])
print("PASS: three independent Catalyst launches; completed review discovery/reload, explicit durable discard, repository unchanged; no VM/network/keys")
