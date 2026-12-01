"""Real VM transfer checks; only synthetic fixture bytes, no repository access."""
import argparse
import json
import struct
import subprocess
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("bundle", type=Path)
args = parser.parse_args()
executable = args.bundle.resolve() / "Contents/MacOS/CodeBadgerSandboxHelper"


def stream(files, file_limit=1024 * 1024, total_limit=2 * 1024 * 1024):
    data = b"CBWS0001" + struct.pack("<III", len(files), file_limit, total_limit)
    for path, content in files:
        path = path.encode("ascii")
        data += struct.pack("<I", len(path)) + path + struct.pack("<I", len(content)) + content
    return data + b"CBWSDONE"


def run(data, success):
    process = subprocess.run([str(executable), "--workspace-check"], input=data,
                             capture_output=True, timeout=45)
    events = [json.loads(line) for line in process.stdout.splitlines()]
    if success:
        assert process.returncode == 0, (process.returncode, events, process.stderr)
        assert [event["event"] for event in events] == [
            "isolation-verified", "configuration-valid", "vm-started", "workspace-verified", "vm-stopped"], events
    else:
        assert process.returncode != 0 and not any(e["event"] == "workspace-verified" for e in events), events


run(stream([("src/one.txt", b"selected fixture"), ("empty.txt", b""), ("data.bin", bytes(range(256)) * 4096)]), True)
for data in (
    stream([("../escape", b"x")]),
    stream([("/absolute", b"x")]),
    stream([("a//b", b"x")]),
    stream([(".env", b"x")]),
    stream([(".git/config", b"x")]),
    stream([("src/opencode.json", b"x")]),
    stream([("same.txt", b"x"), ("same.txt", b"y")]),
    stream([("one", b"xx")], file_limit=1),
    stream([("one", b"xx"), ("two", b"xx")], total_limit=3),
    stream([("one", b"x")])[:-9],
    stream([("one", b"x")]) + b"unsolicited",
):
    run(data, False)
print("PASS: VM stores/reads back selected fixture files, empty/binary/multi-chunk content; traversal/duplicates/limits/truncation/trailing input refused")
