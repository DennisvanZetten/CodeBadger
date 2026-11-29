"""Exercise the boot check from the actual Debug CodeBadger Catalyst bundle."""
import argparse
from pathlib import Path
import plistlib
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
args = parser.parse_args()
bundle = args.bundle.resolve()
subprocess.run(["codesign", "--verify", "--strict", str(bundle)], check=True)
with (bundle / "Contents/Info.plist").open("rb") as stream:
    executable = plistlib.load(stream)["CFBundleExecutable"]
process = subprocess.run([str(bundle / "Contents/MacOS" / executable), "--mac-sandbox-boot-check"],
                         capture_output=True, text=True, timeout=70)
output = process.stdout + process.stderr
if process.returncode != 0 or "MAC_SANDBOX_BOOT_CHECK_PASS" not in output:
    raise RuntimeError("Catalyst boot check failed:\n" + output[-4000:])
print("PASS: actual Catalyst app verifies nested signatures/privileges; isolated helper boots and stops VM")
