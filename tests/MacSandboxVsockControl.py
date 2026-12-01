"""Interactive control through a real no-network VM; synthetic SDK replies only."""
import argparse
import base64
import json
import struct
import subprocess
import hashlib
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
parser.add_argument("--malformed", action="store_true")
parser.add_argument("--interactive", action="store_true")
parser.add_argument("--cancel", action="store_true")
args = parser.parse_args()
process = subprocess.Popen([str(args.bundle.resolve() / "Contents/MacOS/CodeBadgerSandboxHelper"), "--sdk-interactive-check" if args.interactive else "--sdk-control-check"],
                           stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
events, turns = [], 0
review_stream = bytearray()
review_chunks = 0
if args.interactive:
    path, content = b"selected.txt", b"selected original\n"
    snapshot = b"CBWS0001" + struct.pack("<III", 1, 1048576, 1048576) + struct.pack("<I", len(path)) + path + struct.pack("<I", len(content)) + content + b"CBWSDONE"
    process.stdin.write(snapshot)
    process.stdin.flush()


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
        if event["event"] == "review-chunk":
            assert events[-1]["event"] == "vm-stopped" and event["sequence"] == review_chunks
            chunk = base64.b64decode(event["bodyBase64"], validate=True)
            assert 0 < len(chunk) <= 65536
            review_stream.extend(chunk)
            review_chunks += 1
            continue
        if event["event"] == "review-complete":
            assert event["chunks"] == review_chunks and event["length"] == len(review_stream)
            assert event["sha256"] == hashlib.sha256(review_stream).hexdigest()
            event = {"event": "workspace-review", "bodyBase64": base64.b64encode(review_stream).decode()}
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
        elif control["event"] == "busy" and args.cancel:
            process.terminate()
            remaining, errors = process.communicate(timeout=15)
            events.extend(json.loads(line) for line in remaining.splitlines())
            assert process.returncode != 0 and any(e["event"] == "vm-stopped" for e in events), (events, errors)
            assert not any(e["event"] == "workspace-review" for e in events), events
            print("PASS: cancellation during interactive turn stops VM without review")
            raise SystemExit(0)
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
    if args.interactive:
        assert [event["event"] for event in events][-3:] == ["sdk-closed", "vm-stopped", "workspace-review"], events
        review = base64.b64decode(events[-1]["bodyBase64"], validate=True)
        assert struct.unpack_from("<I", review)[0] == len(review) - 4
        assert review[4:] == b"selected reviewed edit\n", review
    else:
        assert [event["event"] for event in events][-3:] == ["sdk-closed", "control-verified", "vm-stopped"], events
    print("PASS: real vsock control, two host prompts/replies, interrupt and SDK-close before confirmed VM stop" +
          ("; selected-file edit returned for review after stop" if args.interactive else ""))
finally:
    if process.poll() is None:
        process.kill()
        process.wait(timeout=10)
