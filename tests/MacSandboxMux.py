"""Interactive selected-file SDK edit with host provider replies on tagged lanes."""
import argparse
import base64
import json
import struct
import subprocess
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
parser.add_argument("--wrong-id", action="store_true")
parser.add_argument("--cancel", action="store_true")
parser.add_argument("--invalid-lane", action="store_true")
parser.add_argument("--unsolicited", action="store_true")
parser.add_argument("--truncated", action="store_true")
args = parser.parse_args()
p = subprocess.Popen([str(args.bundle.resolve() / "Contents/MacOS/CodeBadgerSandboxHelper"), "--sdk-mux-check"],
                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
path, original = b"selected.txt", b"selected original\n"
p.stdin.write(b"CBWS0001" + struct.pack("<III", 1, 1048576, 1048576) + struct.pack("<I", len(path)) + path + struct.pack("<I", len(original)) + original + b"CBWSDONE")
p.stdin.flush()
events, turns, requests, issued = [], 0, 0, False


def send(lane, identifier, body):
    payload = json.dumps(body, separators=(",", ":")).encode()
    frame = struct.pack("<BII", lane, identifier, len(payload)) + payload
    for chunk in (frame[:3], frame[3:10], frame[10:]):
        p.stdin.write(chunk)
        p.stdin.flush()


try:
    for line in p.stdout:
        event = json.loads(line)
        if event["event"] == "provider-request":
            requests += 1
            assert event["requestId"] == requests and requests <= 100
            body = json.loads(base64.b64decode(event["bodyBase64"], validate=True))["body"]
            assert body["model"] == "fixture-model" and body["stream"] is False
            if args.cancel:
                p.terminate()
                rest, errors = p.communicate(timeout=15)
                events.extend(json.loads(line) for line in rest.splitlines())
                break
            edit = not issued and any(tool.get("function", {}).get("name") == "edit" for tool in body.get("tools", []))
            if edit:
                issued = True
                message = {"role": "assistant", "content": None, "tool_calls": [{"id": "fixture-edit", "type": "function", "function": {"name": "edit", "arguments": json.dumps({"path": "/workspace/selected.txt", "oldString": "selected original", "newString": "selected reviewed edit"})}}]}
            else:
                message = {"role": "assistant", "content": "guest synthetic reply"}
            reply = {"response": {"id": "fixture", "object": "chat.completion", "created": 1, "model": "fixture-model", "choices": [{"index": 0, "message": message, "finish_reason": "tool_calls" if edit else "stop"}], "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}}}
            send(2, event["requestId"] + (1 if args.wrong_id else 0), reply)
            continue
        if event["event"] == "control-event":
            event = json.loads(base64.b64decode(event["bodyBase64"], validate=True))
            if event["event"] == "ready":
                if args.invalid_lane: send(3, 0, {"id": 1, "operation": "prompt", "text": "fixture"})
                elif args.unsolicited: send(2, 1, {"response": {}})
                elif args.truncated:
                    p.stdin.write(struct.pack("<BII", 1, 0, 100) + b"short")
                    p.stdin.close()
                else: send(1, 0, {"id": 1, "operation": "prompt", "text": "First synthetic turn"})
            elif event["event"] == "idle":
                turns += 1
                if turns == 1: send(1, 0, {"id": 2, "operation": "prompt", "text": "Second synthetic turn"})
                else: send(1, 0, {"id": 3, "operation": "stop"})
            elif event["event"] == "text": assert event["text"] == "guest synthetic reply"
        events.append(event)
    code = p.wait(timeout=10)
    if args.wrong_id or args.cancel or args.invalid_lane or args.unsolicited or args.truncated:
        assert code != 0 and any(e["event"] == "vm-stopped" for e in events), events
        assert not any(e["event"] == "workspace-review" for e in events), events
        print("PASS: invalid correlated reply/cancellation fails closed and stops VM without review")
    else:
        assert code == 0 and issued and turns == 2 and requests >= 3, (code, events, p.stderr.read())
        assert [e["event"] for e in events][-3:] == ["sdk-closed", "vm-stopped", "workspace-review"], events
        assert base64.b64decode(events[-1]["bodyBase64"])[4:] == b"selected reviewed edit\n"
        print("PASS: tagged control/provider lanes, two prompts, host-selected edit and review after VM stop; requests=" + str(requests))
finally:
    if p.poll() is None:
        p.kill()
        p.wait(timeout=10)
