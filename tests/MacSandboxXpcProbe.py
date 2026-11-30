"""Local certificate-authenticated synthetic IPC; no VM/exit barrier proof."""
import argparse
from pathlib import Path
import plistlib
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
parser.add_argument("--expect-exit-blocked", action="store_true", help="Check known missing peer/process binding; NOT successful termination")
parser.add_argument("--expect-supervisor-blocked", action="store_true", help="Check known missing OS launch identity; NOT successful supervision")
parser.add_argument("--worker", action="store_true", help="Native supervisor observes synthetic worker kernel exit")
parser.add_argument("--worker-disconnect", action="store_true", help="Disconnected living worker must not count as exit")
parser.add_argument("--worker-lifecycle", action="store_true", help="Early death refusal, kernel-confirmed EOF cleanup and restart")
parser.add_argument("--supervisor-crash", action="store_true", help="Actual supervisor SIGKILL; host must report unknown termination")
parser.add_argument("--worker-vm", action="store_true", help="Worker-owned VM boot, explicit VZ stop and kernel workerexit")
parser.add_argument("--worker-vm-eof", action="store_true", help="Worker-owned VM cleanup on supervisor connection EOF")
parser.add_argument("--workspace", action="store_true", help="Selected-only anonymous snapshot transfer; fails until integrated import works")
parser.add_argument("--review", action="store_true", help="Selected-copy SDK edit/review after VM stop and workerexit, save/reload")
parser.add_argument("--provider", action="store_true", help="Host-bound provider requests with SDK edit and review")
parser.add_argument("--provider-cancel", action="store_true", help="Cancel pending hostrequest and confirm worker exit without review")
parser.add_argument("--revocation", action="store_true", help="Actual broker approval cancellation and private permissionstore revoke after workerexit")
parser.add_argument("--edited-revocation", action="store_true", help="Revoke during continuation after successful SDK edit")
parser.add_argument("--control", action="store_true", help="Two host prompts, interrupt, stop, SDK join/review/worker exit")
parser.add_argument("--control-invalid", action="store_true", help="Invalid prompt ID refused without review")
parser.add_argument("--general-control", action="store_true", help="General host controller: three arbitrary prompts, interrupt/stop and review")
parser.add_argument("--session", action="store_true", help="Host-owned session component: snapshot, prompts, lifetime, termination and review")
parser.add_argument("--session-cancel", action="store_true", help="Host-owned session active request cancellation; no review")
parser.add_argument("--session-revoke", action="store_true", help="Owned general session: broker revocation after SDK edit and durable reload")
parser.add_argument("--expect-supervisor-watch-blocked", action="store_true", help="Known-negative XPC kqueue capability handoff; not termination success")
parser.add_argument("--expect-endpoint-blocked", action="store_true", help="Known-negative secure endpoint archival over plain C-XPC")
parser.add_argument("--ui-service", action="store_true", help="Synthetic UI service start/chat/interrupt/stop with non-fixture-selected filename")
parser.add_argument("--supervisor-socket", action="store_true", help="Kernel socket peer identity and kernel-confirmed supervisor exit")
parser.add_argument("--debug-ui-parent", action="store_true", help="Explicit unsandboxed Debug UI parent; never a Release sandbox proof")
args = parser.parse_args()
bundle = args.bundle.resolve()
service = bundle / "Contents/XPCServices/CodeBadgerXpcProbe.xpc"
worker = service / "Contents/XPCServices/CodeBadgerXpcWorker.xpc"
for path in (bundle, service, worker):
    subprocess.run(["codesign", "--verify", "--strict", str(path)], check=True)
    result = subprocess.run(["codesign", "-d", "--entitlements", ":-", str(path)], check=True, capture_output=True)
    entitlements = plistlib.loads(result.stdout)
    if path != bundle:
        if entitlements != {"com.apple.security.app-sandbox": True, "com.apple.security.virtualization": True}:
            raise RuntimeError("XPC service privileges changed")
    elif args.debug_ui_parent:
        if not args.ui_service or entitlements.get("com.apple.security.app-sandbox") is True or set(entitlements) - {
                "com.apple.security.network.client", "com.apple.security.cs.allow-jit", "get-task-allow", "com.apple.security.get-task-allow"}:
            raise RuntimeError("Unexpected explicit Debug UI parent privileges")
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
for path in (bundle, service, worker):
    subprocess.run(["codesign", "--verify", "--strict", "-R", '=certificate leaf = H"' + pin + '"', str(path)], check=True)
argument = "--mac-sandbox-supervisor-check" if args.expect_supervisor_blocked else "--mac-sandbox-xpc-exit-check" if args.expect_exit_blocked else "--mac-sandbox-xpc-check"
if args.worker: argument = "--mac-sandbox-worker-check"
if args.worker_disconnect: argument = "--mac-sandbox-worker-disconnect-check"
if args.worker_lifecycle: argument = "--mac-sandbox-worker-lifecycle-check"
if args.supervisor_crash: argument = "--mac-sandbox-supervisor-crash-check"
if args.worker_vm: argument = "--mac-sandbox-worker-vm-check"
if args.worker_vm_eof: argument = "--mac-sandbox-worker-vm-eof-check"
if args.workspace: argument = "--mac-sandbox-worker-workspace-check"
if args.review: argument = "--mac-sandbox-worker-review-check"
if args.provider: argument = "--mac-sandbox-worker-provider-check"
if args.provider_cancel: argument = "--mac-sandbox-worker-provider-cancel-check"
if args.revocation: argument = "--mac-sandbox-xpc-revocation-check"
if args.edited_revocation: argument = "--mac-sandbox-xpc-edited-revocation-check"
if args.control: argument = "--mac-sandbox-xpc-control-check"
if args.control_invalid: argument = "--mac-sandbox-xpc-control-invalid-check"
if args.general_control: argument = "--mac-sandbox-xpc-general-control-check"
if args.session: argument = "--mac-sandbox-xpc-session-check"
if args.session_cancel: argument = "--mac-sandbox-xpc-session-cancel-check"
if args.session_revoke: argument = "--mac-sandbox-xpc-session-revoke-check"
if args.expect_supervisor_watch_blocked: argument = "--mac-sandbox-supervisor-watch-check"
if args.expect_endpoint_blocked: argument = "--mac-sandbox-supervisor-endpoint-check"
if args.ui_service: argument = "--mac-sandbox-ui-service-check"
if args.supervisor_socket: argument = "--mac-sandbox-supervisor-socket-check"
result = subprocess.run([str(bundle / "Contents/MacOS" / executable), argument],
                        capture_output=True, text=True, timeout=115 if args.review or args.provider else 95)
output = result.stdout + result.stderr
if args.supervisor_socket:
    if result.returncode != 0 or "MAC_SUPERVISOR_SOCKET result=0 " not in output or "MAC_SUPERVISOR_SOCKET_EXIT_PASS" not in output:
        raise RuntimeError("Supervisor socket identity/exit failed:\n" + output[-5000:])
    print("PASS: kernel LOCAL_PEERPID after authenticated XPC descriptor handoff; supervisor NOTE_EXIT observed, no reported-PID signaling")
    raise SystemExit(0)
if args.ui_service:
    if result.returncode != 0 or "MAC_SANDBOX_UI_SERVICE_PASS" not in output:
        raise RuntimeError("Synthetic UI service failed:\n" + output[-5000:])
    print("PASS: UI service selected-copy startup/chat/interrupt/stop, empty read-only review and unchanged source; no credentials/approval/revocation")
    raise SystemExit(0)
if args.expect_endpoint_blocked:
    if result.returncode != 2 or "MAC_SUPERVISOR_ENDPOINT result=75 " not in output or "Supervisor endpoint identity probe failed: 75" not in output:
        raise RuntimeError("Expected supervisor endpoint archive refusal missing:\n" + output[-5000:])
    print("PASS: secure endpoint archive handoff refused; no private API/PID fallback or supervisor exit success")
    raise SystemExit(0)
if args.expect_supervisor_watch_blocked:
    if result.returncode != 2 or "MAC_SUPERVISOR_WATCH result=62 " not in output or "Supervisor kernel watch capability transfer failed: 62" not in output:
        raise RuntimeError("Expected supervisor watch transfer refusal missing:\n" + output[-5000:])
    print("PASS: supervisor kqueue capability is not delivered through XPC; termination not claimed, production remains blocked")
    raise SystemExit(0)
if args.session_revoke:
    if result.returncode != 0 or "MAC_SANDBOX_XPC_SESSION_REVOKE_PASS" not in output:
        raise RuntimeError("Owned-session post-edit revocation failed:\n" + output[-5000:])
    print("PASS: general owned session SDK edit -> actual broker approval cancellation -> kernel workerexit -> permission flush/publication/reload; review/restart refused, source unchanged")
    raise SystemExit(0)
if args.session_cancel:
    if result.returncode != 0 or "MAC_SANDBOX_XPC_SESSION_CANCEL_PASS" not in output:
        raise RuntimeError("Host-owned XPC cancellation failed:\n" + output[-5000:])
    print("PASS: host-owned session pending provider canceled, lifetime waits for kernel workerexit, review refused and source unchanged")
    raise SystemExit(0)
if args.session:
    if result.returncode != 0 or "MAC_SANDBOX_XPC_SESSION_PASS" not in output:
        raise RuntimeError("Host-owned XPC session failed:\n" + output[-5000:])
    print("PASS: host-owned session selected-copy startup, model/prompts, interrupt/stop, lifetime workerexit barrier, validated saved review; source unchanged, no credentials/costs")
    raise SystemExit(0)
if args.general_control:
    if result.returncode != 0 or "mode=18 result=0 " not in output or "MAC_SANDBOX_XPC_GENERAL_CONTROL_PASS" not in output:
        raise RuntimeError("General XPC host controller failed:\n" + output[-5000:])
    print("PASS: general host controller sends three host prompts incl Unicode; correlated replies, interrupt/stop, SDK edit, VM/workerexit and validated persisted review")
    raise SystemExit(0)
if args.control_invalid:
    if result.returncode != 0 or "mode=18 result=52 " not in output or "MAC_SANDBOX_XPC_CONTROL_INVALID_PASS" not in output:
        raise RuntimeError("Invalid XPC control was not safely refused:\n" + output[-5000:])
    print("PASS: invalid prompt ID rejected, IPC failure stops flow, no review/source changes; not successful session/revocation")
    raise SystemExit(0)
if args.control:
    if result.returncode != 0 or "mode=18 result=0 " not in output or "MAC_SANDBOX_XPC_CONTROL_PASS" not in output:
        raise RuntimeError("Integrated XPC control failed:\n" + output[-5000:])
    print("PASS: two prompts, interrupt/stop over separate host control/provider socketpairs; SDK edit, join, VM-stop, kernel workerexit and persisted review; no keys/costs")
    raise SystemExit(0)
if args.revocation or args.edited_revocation:
    marker = "MAC_SANDBOX_XPC_EDITED_REVOCATION_PASS" if args.edited_revocation else "MAC_SANDBOX_XPC_REVOCATION_PASS"
    if result.returncode != 0 or "mode=17 result=55 " not in output or marker not in output:
        raise RuntimeError("Integrated broker revocation is BLOCKED:\n" + output[-5000:])
    print("PASS: actual broker cancels pending approval " + ("after successful guest SDK edit" if args.edited_revocation else "before first modelresponse") + "; kernel workerexit precedes persisted revocation/reload, racing restart refused, no review/source edits/keys/network/costs")
    raise SystemExit(0)
if args.provider_cancel:
    if result.returncode != 0 or "mode=17 result=55 " not in output or "MAC_SANDBOX_WORKER_PROVIDER_CANCEL_PASS" not in output:
        raise RuntimeError("Provider cancellation cleanup is BLOCKED:\n" + output[-5000:])
    print("PASS: canceled pending host provider; Mac lifetime barrier waits for kernel workerexit; no review/original edits/keys/costs")
    raise SystemExit(0)
if args.provider:
    if result.returncode != 0 or "mode=17 result=0 " not in output or "MAC_SANDBOX_WORKER_PROVIDER_PASS" not in output:
        raise RuntimeError("Integrated host provider is BLOCKED:\n" + output[-5000:])
    print("PASS: selected snapshot -> SDK -> host-bound provider socketpair -> edit -> VM/worker stop -> validated persisted review; no keys/network/costs")
    raise SystemExit(0)
if args.review:
    if result.returncode != 0 or "mode=16 result=0 " not in output or "MAC_SANDBOX_WORKER_REVIEW_PASS" not in output:
        raise RuntimeError("Integrated SDK edit/review is BLOCKED:\n" + output[-5000:])
    print("PASS: selected snapshot -> isolated XPC VM SDK edit -> stopped VM/worker -> host manifest/content validation and save/reload; original unchanged, synthetic provider only")
    raise SystemExit(0)
if args.workspace:
    if result.returncode != 0 or "mode=15 result=0 " not in output or "MAC_SANDBOX_WORKER_WORKSPACE_PASS" not in output:
        raise RuntimeError("Integrated workspace transfer is BLOCKED:\n" + output[-5000:])
    print("PASS: selected host snapshot -> anonymous fd -> XPC worker -> no-network guest; original unchanged, VM/worker stopped")
    raise SystemExit(0)
if args.worker_vm or args.worker_vm_eof:
    mode = 14 if args.worker_vm_eof else 13
    marker = "MAC_SANDBOX_WORKER_VM_EOF_EXIT_PASS" if args.worker_vm_eof else "MAC_SANDBOX_WORKER_VM_STOP_EXIT_PASS"
    if result.returncode != 0 or f"mode={mode} result=0 " not in output or marker not in output:
        raise RuntimeError("Worker VM integration failed; production startup remains blocked:\n" + output[-5000:])
    print("PASS: worker-owned isolated VM boot and kernel workerexit" + (" on connection EOF" if args.worker_vm_eof else " after acknowledged VZ stop") + "; not general repository/revocation flow")
    raise SystemExit(0)
if args.supervisor_crash:
    if result.returncode != 2 or "mode=12 result=11 pid=0" not in output or "Supervisor lost; termination unconfirmed" not in output:
        raise RuntimeError("Supervisor crash was not fail-closed:\n" + output[-5000:])
    print("PASS: actual supervisor SIGKILL -> host refuses termination success. Worker cleanup remains UNCONFIRMED; no VM/revocation proof.")
    raise SystemExit(0)
if args.worker_lifecycle:
    if result.returncode != 0 or "mode=11 result=0 " not in output or "MAC_SANDBOX_WORKER_LIFECYCLE_PASS" not in output:
        raise RuntimeError("Worker lifecycle failed:\n" + output[-5000:])
    print("PASS: pre-ready/pre-watch death fail closed; cooperative exit, connection-EOF cleanup and fresh restart kernel-confirmed. No VM/revocation claim.")
    raise SystemExit(0)
if args.worker or args.worker_disconnect:
    marker = "MAC_SANDBOX_WORKER_DISCONNECT_NOT_EXIT" if args.worker_disconnect else "MAC_SANDBOX_WORKER_KERNEL_EXIT_OBSERVED"
    expected = "mode=10 result=47 " if args.worker_disconnect else "mode=9 result=0 "
    if result.returncode != 0 or marker not in output or expected not in output:
        raise RuntimeError("Worker supervision failed:\n" + output[-5000:])
    print("PASS: " + ("living disconnected worker NOT accepted as exit" if args.worker_disconnect else "native supervisor kernel-observed synthetic XPC worker exit") + "; no VM/durable-revocation claim")
    raise SystemExit(0)
if args.expect_supervisor_blocked:
    if result.returncode != 2 or "mode=8 result=31 " not in output or "Native supervisor blocked: 31" not in output:
        raise RuntimeError("Expected fail-closed supervisor launch identity refusal missing:\n" + output[-5000:])
    print("PASS: native supervisor refuses unusable LaunchServices process identity; no exit/revocation success claimed. Supervision remains BLOCKED.")
    raise SystemExit(0)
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
