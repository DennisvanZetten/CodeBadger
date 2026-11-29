"""Interactive control through a real no-network VM; synthetic SDK replies only."""
import argparse
import base64
import json
import struct
import subprocess
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
parser.add_argument("--malformed", action="store_true")
args = parser.parse_args()
process = subprocess.Popen([str(args.bundle.resolve() / "Contents/MacOS/CodeBadgerSandboxHelper"), "--sdk-control-check"],
                           stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
events, turns = [], 0


def send(command):
    body = json.dumps(command, separators=(",", ":")).encode()
    frame = struct.pack("<I", len(body)) + body
    # Deliberately fragment command header/body across host writes.
    for chunk in (frame[:2], frame[2:5], frame[5:]):
        process.stdin.write(chunk)
        process.stdin.flush()


try:
    while True:
        line = process.stdout.readline()
        if not line:
            break
        event = json.loads(line)
        if event["event"] != "control-event":
            events.append(event)
            continue
        control = json.loads(base64.b64decode(event["bodyBase64"], validate=True))
        events.append(control)
        if control["event"] == "ready":
            if args.malformed:
                process.stdin.write(struct.pack("<I", 65537))
                process.stdin.close()
            else:
                send({"id": 1, "operation": "prompt", "text": "First synthetic turn"})
        elif control["event"] == "text":
            assert control["text"] == "guest synthetic reply", control
        elif control["event"] == "idle":
            turns += 1
            if turns == 1:
                send({"id": 2, "operation": "prompt", "text": "Second synthetic turn"})
            else:
                send({"id": 3, "operation": "interrupt"})
        elif control["event"] == "interrupted":
            send({"id": 4, "operation": "stop"})
            process.stdin.close()
    code = process.wait(timeout=10)
    if args.malformed:
        assert code != 0 and any(event["event"] == "vm-stopped" for event in events), events
        assert not any(event["event"] == "control-verified" for event in events), events
        print("PASS: oversized control frame stops VM without reporting control success")
        raise SystemExit(0)
    assert code == 0, (code, events, process.stderr.read())
    assert turns == 2, events
    assert [event["event"] for event in events][-3:] == ["sdk-closed", "control-verified", "vm-stopped"], events
    print("PASS: real vsock control, two host prompts/replies, interrupt and SDK-close before confirmed VM stop")
finally:
    if process.poll() is None:
        process.kill()
        process.wait(timeout=10)
