"""Real combined VM diagnostic with a synthetic host provider; no network/key."""
import argparse
import base64
import json
import struct
import subprocess
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
parser.add_argument("--cancel", action="store_true")
args = parser.parse_args()
process = subprocess.Popen([str(args.bundle.resolve() / "Contents/MacOS/CodeBadgerSandboxHelper"), "--sdk-session-check"],
                           stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
path = b"selected.txt"
content = b"selected original\n"
snapshot = b"CBWS0001" + struct.pack("<III", 1, 1048576, 1048576) + struct.pack("<I", len(path)) + path + struct.pack("<I", len(content)) + content + b"CBWSDONE"
process.stdin.write(snapshot)
process.stdin.flush()
events, count, issued = [], 0, False
try:
    while True:
        line = process.stdout.readline()
        if not line:
            break
        event = json.loads(line)
        if event["event"] != "provider-request":
            events.append(event)
            continue
        count += 1
        assert count <= 100
        if args.cancel and count == 2:
            process.terminate()
            output, errors = process.communicate(timeout=15)
            events.extend(json.loads(line) for line in output.splitlines())
            assert process.returncode != 0
            assert any(event["event"] == "vm-stopped" for event in events), (events, errors)
            assert not any(event["event"] == "workspace-review" for event in events), events
            print("PASS: cancellation during second host provider request stops VM without review")
            raise SystemExit(0)
        request = json.loads(base64.b64decode(event["bodyBase64"], validate=True))
        assert request["operation"] == "complete" and request["body"]["model"] == "fixture-model"
        can_edit = any(tool.get("function", {}).get("name") == "edit" for tool in request["body"].get("tools", []))
        tool_call = can_edit and not issued
        if tool_call:
            issued = True
            message = {"role": "assistant", "content": None, "tool_calls": [{"id": "fixture-edit", "type": "function", "function": {"name": "edit", "arguments": json.dumps({"path": "/workspace/selected.txt", "oldString": "selected original", "newString": "selected reviewed edit"})}}]}
        else:
            message = {"role": "assistant", "content": "guest synthetic reply"}
        reply = json.dumps({"response": {"id": "fixture", "object": "chat.completion", "created": 1, "model": "fixture-model", "choices": [{"index": 0, "message": message, "finish_reason": "tool_calls" if tool_call else "stop"}], "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}}}, separators=(",", ":")).encode()
        process.stdin.write(struct.pack("<I", len(reply)) + reply)
        process.stdin.flush()
    code = process.wait(timeout=10)
    assert code == 0, (code, count, events, process.stderr.read())
    assert issued and count >= 2
    assert [event["event"] for event in events] == ["isolation-verified", "configuration-valid", "vm-started", "vm-stopped", "workspace-review"], events
    review = base64.b64decode(events[-1]["bodyBase64"], validate=True)
    assert review[4:] == b"selected reviewed edit\n"
    print("PASS: selected-only import, multiple host provider requests, SDK edit and review after VM stop; requests=" + str(count))
finally:
    if process.poll() is None:
        process.kill()
        process.wait(timeout=10)
