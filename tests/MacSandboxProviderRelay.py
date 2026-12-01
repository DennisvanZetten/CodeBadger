"""Real VM relay tests with synthetic responses only; never uses a provider key."""
import argparse
import base64
import json
import struct
import subprocess
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
args = parser.parse_args()
executable = args.bundle.resolve() / "Contents/MacOS/CodeBadgerSandboxHelper"
reply = b'{"response":{"choices":[{"message":{"content":"synthetic provider reply"}}]}}'


def run(frame, success):
    process = subprocess.run([str(executable), "--provider-check"], input=frame,
                             capture_output=True, timeout=45)
    events = [json.loads(line) for line in process.stdout.splitlines()]
    request = next(event for event in events if event["event"] == "provider-request")
    body = json.loads(base64.b64decode(request["bodyBase64"]))
    assert body["operation"] == "complete" and body["body"]["model"] == "fixture-model"
    if success:
        assert process.returncode == 0, events
        assert [event["event"] for event in events] == ["isolation-verified", "configuration-valid", "vm-started", "provider-request", "provider-verified", "vm-stopped"], events
    else:
        assert process.returncode != 0 and not any(event["event"] == "provider-verified" for event in events), events


run(struct.pack("<I", len(reply)) + reply, True)
for frame in (b"", struct.pack("<I", 0), struct.pack("<I", 1024 * 1024 + 1),
              struct.pack("<I", len(reply)) + reply[:-1],
              struct.pack("<I", 2) + b"{}",
              struct.pack("<I", len(reply)) + reply + b"trailing"):
    run(frame, False)
print("PASS: real VM provider relay and guest acknowledgment; absent/oversized/truncated/invalid/trailing responses refused")

# Cancel while the helper is awaiting a host response. Success must not be
# emitted; vm-stopped proves the native termination path completed first.
process = subprocess.Popen([str(executable), "--provider-check"], stdin=subprocess.PIPE,
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE)
try:
    events = []
    while True:
        event = json.loads(process.stdout.readline())
        events.append(event)
        if event["event"] == "provider-request":
            break
    process.terminate()
    remaining, errors = process.communicate(timeout=15)
    events.extend(json.loads(line) for line in remaining.splitlines())
    assert process.returncode != 0, events
    assert any(event["event"] == "vm-stopped" for event in events), (events, errors)
    assert not any(event["event"] == "provider-verified" for event in events), events
finally:
    if process.poll() is None:
        process.kill()
        process.wait(timeout=10)
print("PASS: SIGTERM while provider callback is pending stops VM before unsuccessful helper exit")
