"""Local test-only certificate pin bootstrap; no keychain changes here."""
import argparse
from pathlib import Path
import plistlib
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("app", type=Path)
parser.add_argument("entitlements", type=Path)
parser.add_argument("identity")
args = parser.parse_args()
if args.identity == "-":
    raise ValueError("Certificate-based probe cannot use ad-hoc signing")
app = args.app.resolve()
service = app / "Contents/XPCServices/CodeBadgerXpcProbe.xpc"
info = plistlib.loads((service / "Contents/Info.plist").read_bytes())
pin = info["CodeBadgerXpcCertificateSha1"]
if len(pin) != 40 or any(c not in "0123456789abcdef" for c in pin):
    raise ValueError("Invalid certificate pin")
path = app / "Contents/Info.plist"
parent = plistlib.loads(path.read_bytes())
parent["CodeBadgerXpcCertificateSha1"] = pin
path.write_bytes(plistlib.dumps(parent))
worker = service / "Contents/XPCServices/CodeBadgerXpcWorker.xpc"
subprocess.run(["codesign", "--force", "--sign", args.identity, "--entitlements", str(args.entitlements.resolve()), str(worker)], check=True)
subprocess.run(["codesign", "--force", "--sign", args.identity, "--entitlements", str(args.entitlements.resolve()), str(service)], check=True)
subprocess.run(["codesign", "--force", "--sign", args.identity, "--preserve-metadata=entitlements", str(app)], check=True)
for bundle in (worker, service, app):
    subprocess.run(["codesign", "--verify", "--strict", "-R", '=certificate leaf = H"' + pin + '"', str(bundle)], check=True)
