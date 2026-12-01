"""Exercise the boot check from the actual Debug CodeBadger Catalyst bundle."""
import argparse
from pathlib import Path
import plistlib
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
parser.add_argument("--vsock", action="store_true")
parser.add_argument("--workspace", action="store_true")
parser.add_argument("--provider", action="store_true")
parser.add_argument("--cancellation", action="store_true")
parser.add_argument("--runtime", action="store_true")
parser.add_argument("--sdk", action="store_true")
parser.add_argument("--sdk-provider", action="store_true")
parser.add_argument("--sdk-workspace", action="store_true")
parser.add_argument("--sdk-session", action="store_true")
parser.add_argument("--revocation", action="store_true")
parser.add_argument("--https", action="store_true", help="Opt-in fixed key-free HTTPS GET to example.com using isolated approvals")
parser.add_argument("--control", action="store_true")
parser.add_argument("--interactive", action="store_true")
parser.add_argument("--mux", action="store_true")
parser.add_argument("--mux-revocation", action="store_true")
parser.add_argument("--edited-revocation", action="store_true")
args = parser.parse_args()
bundle = args.bundle.resolve()
subprocess.run(["codesign", "--verify", "--strict", str(bundle)], check=True)
with (bundle / "Contents/Info.plist").open("rb") as stream:
    executable = plistlib.load(stream)["CFBundleExecutable"]
argument = "--mac-sandbox-vsock-check" if args.vsock else "--mac-sandbox-boot-check"
marker = "MAC_SANDBOX_VSOCK_CHECK_PASS" if args.vsock else "MAC_SANDBOX_BOOT_CHECK_PASS"
if args.workspace:
    argument, marker = "--mac-sandbox-workspace-check", "MAC_SANDBOX_WORKSPACE_CHECK_PASS"
if args.provider:
    argument, marker = "--mac-sandbox-provider-check", "MAC_SANDBOX_PROVIDER_CHECK_PASS"
if args.cancellation:
    argument, marker = "--mac-sandbox-cancellation-check", "MAC_SANDBOX_CANCELLATION_CHECK_PASS"
if args.runtime:
    argument, marker = "--mac-sandbox-runtime-check", "MAC_SANDBOX_RUNTIME_CHECK_PASS"
if args.sdk:
    argument, marker = "--mac-sandbox-sdk-check", "MAC_SANDBOX_SDK_CHECK_PASS"
if args.sdk_provider:
    argument, marker = "--mac-sandbox-sdk-provider-check", "MAC_SANDBOX_SDK_PROVIDER_CHECK_PASS"
if args.sdk_workspace:
    argument, marker = "--mac-sandbox-sdk-workspace-check", "MAC_SANDBOX_SDK_WORKSPACE_CHECK_PASS"
if args.sdk_session:
    argument, marker = "--mac-sandbox-sdk-session-check", "MAC_SANDBOX_SDK_SESSION_CHECK_PASS"
if args.revocation:
    argument, marker = "--mac-sandbox-revocation-check", "MAC_SANDBOX_REVOCATION_CHECK_PASS"
if args.https:
    argument, marker = "--mac-sandbox-https-check", "MAC_SANDBOX_HTTPS_CHECK_PASS"
if args.control:
    argument, marker = "--mac-sandbox-control-check", "MAC_SANDBOX_CONTROL_CHECK_PASS"
if args.interactive:
    argument, marker = "--mac-sandbox-interactive-check", "MAC_SANDBOX_INTERACTIVE_CHECK_PASS"
if args.mux:
    argument, marker = "--mac-sandbox-mux-check", "MAC_SANDBOX_MUX_CHECK_PASS"
if args.mux_revocation:
    argument, marker = "--mac-sandbox-mux-revocation-check", "MAC_SANDBOX_MUX_REVOCATION_CHECK_PASS"
if args.edited_revocation:
    argument, marker = "--mac-sandbox-edited-revocation-check", "MAC_SANDBOX_EDITED_REVOCATION_CHECK_PASS"
process = subprocess.run([str(bundle / "Contents/MacOS" / executable), argument],
                         capture_output=True, text=True, timeout=95)
output = process.stdout + process.stderr
if process.returncode != 0 or marker not in output:
    raise RuntimeError("Catalyst boot check failed:\n" + output[-4000:])
if args.https:
    print("PASS: actual Catalyst guest relay -> approved host HTTPS GET; VM stopped, durable test approval revoked; denied/private/HTTP destinations refused; no credentials/model costs")
elif args.mux_revocation or args.edited_revocation:
    print("PASS: interactive mux session revoked during " + ("continuation after successful SDK edit" if args.edited_revocation else "pending provider approval") + "; helper terminated before durable revocation, source unchanged, no review delivered")
else:
    print("PASS: actual Catalyst app verifies nested signatures/privileges; isolated helper completes diagnostic and stops VM")
