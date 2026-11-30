"""Combined real VM selected-file import, synthetic SDK edit and stopped-VM review."""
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


def transfer(path, content):
    path = path.encode("ascii")
    return (b"CBWS0001" + struct.pack("<III", 1, 1048576, 1048576) +
            struct.pack("<I", len(path)) + path + struct.pack("<I", len(content)) + content + b"CBWSDONE")


for attempt in range(3):
    result = subprocess.run([str(executable), "--sdk-workspace-check"],
                            input=transfer("selected.txt", b"selected original\n"), capture_output=True, timeout=75)
    events = [json.loads(line) for line in result.stdout.splitlines()]
    assert result.returncode == 0, (events, result.stderr)
    assert [event["event"] for event in events] == [
        "isolation-verified", "configuration-valid", "vm-started", "vm-stopped", "workspace-review"], events
    review = base64.b64decode(events[-1]["bodyBase64"], validate=True)
    assert review[:8] == b"CBRV0002"
    count, file_limit, total_limit, size = struct.unpack_from("<IIII", review, 8)
    assert (count, file_limit, total_limit) == (1, 1048576, 1048576)
    assert size == len(review) - 24
    assert review[24:] == b"selected reviewed edit\n", review

# An incorrect selection/fixture must never return a review or success. This
# exercises the fail-closed combined lifecycle rather than only its parser.
result = subprocess.run([str(executable), "--sdk-workspace-check"],
                        input=transfer("different.txt", b"selected original\n"), capture_output=True, timeout=75)
events = [json.loads(line) for line in result.stdout.splitlines()]
assert result.returncode != 0 and not any(event["event"] == "workspace-review" for event in events), events
assert any(event["event"] == "vm-stopped" for event in events), events
print("PASS: selected-only import, SDK edit tool, review after VM stop (three runs); wrong fixture refused without review")

# Keep snapshot stdin open and empty: cancel while the live VM is waiting for
# host-selected content. Must stop the VM and never publish partial review.
process = subprocess.Popen([str(executable), "--sdk-workspace-check"], stdin=subprocess.PIPE,
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE)
try:
    events = []
    while True:
        line = process.stdout.readline()
        if not line:
            raise RuntimeError("Helper exited before cancellation test started")
        event = json.loads(line)
        events.append(event)
        if event["event"] == "vm-started":
            break
    process.terminate()
    output, errors = process.communicate(timeout=15)
    events.extend(json.loads(line) for line in output.splitlines())
    assert process.returncode != 0, events
    assert any(event["event"] == "vm-stopped" for event in events), (events, errors)
    assert not any(event["event"] == "workspace-review" for event in events), events
finally:
    if process.poll() is None:
        process.kill()
        process.wait(timeout=10)
print("PASS: combined-flow cancellation stops VM without publishing a partial review")
