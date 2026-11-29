"""Load a checksum-verified, offline Linux SDK runtime archive for diagnostics.

Archive entries are allowlisted; no extraction into host paths or following
links. Checksum authenticity and dependency/license review remain caller duties.
"""
import json
import re
from MacSandboxRuntime import verified_archive, regular_entry


def sdk_entries(path, checksum):
    with verified_archive(path, checksum, 512 * 1024 * 1024) as archive:
        manifest = json.loads(regular_entry(archive, "runtime.json", 16384))
        if manifest.get("schema") != 1 or manifest.get("architecture") != "aarch64" or manifest.get("sdk") != "2.4.2":
            raise ValueError("Unsupported diagnostic SDK runtime manifest")
        icu = manifest.get("icu")
        if not isinstance(icu, str) or not re.fullmatch(r"[0-9]+\.[0-9]+", icu):
            raise ValueError("Invalid ICU runtime version")
        expected_icu = f"usr/share/icu/{icu}/icudt{icu.split('.')[0]}l.dat"
        entries = []
        seen = set()
        total = 0
        members = archive.getmembers()
        if len(members) > 50000:
            raise ValueError("SDK runtime exceeds entry limit")
        for entry in members:
            name = entry.name
            if name in seen:
                raise ValueError("Duplicate SDK runtime entry")
            seen.add(name)
            if name == "runtime.json":
                continue
            if not entry.isfile() or any(part in ("", ".", "..") for part in name.split("/")) or "\\" in name or ":" in name:
                raise ValueError("SDK runtime entries must be canonical regular files")
            allowed = name == "codebadger/node" or name.startswith("codebadger/node_modules/") or name == expected_icu or bool(re.fullmatch(r"usr/lib/[A-Za-z0-9._+-]+", name))
            if not allowed or entry.size < 0 or entry.size > 128 * 1024 * 1024:
                raise ValueError("Unexpected SDK runtime path or file size")
            total += entry.size
            if total > 1024 * 1024 * 1024:
                raise ValueError("SDK runtime expansion exceeds bound")
            with archive.extractfile(entry) as stream:
                content = stream.read()
            entries.append((name, 0o100500 if name != expected_icu else 0o100400, content))
        contents = {name: content for name, _, content in entries}
        required = {"codebadger/node", "codebadger/node_modules/@opencode/sdk/package.json", expected_icu}
        if not required.issubset(contents):
            raise ValueError("SDK runtime is missing Node, pinned SDK or ICU data")
        binary = contents["codebadger/node"]
        if binary[:6] != b"\x7fELF\x02\x01" or binary[18:20] != b"\xb7\x00":
            raise ValueError("SDK runtime requires ARM64 Linux Node")
        if json.loads(contents["codebadger/node_modules/@opencode/sdk/package.json"]).get("version") != "2.4.2":
            raise ValueError("SDK dependency version mismatch")
        if not 1024 <= len(contents[expected_icu]) <= 64 * 1024 * 1024:
            raise ValueError("ICU data size invalid")
        # Create only known parents. The source archive contains no directory
        # or symlink entries that could overwrite existing initramfs symlinks.
        directories = set()
        for name in contents:
            parts = name.split("/")
            for depth in range(1, len(parts)):
                directories.add("/".join(parts[:depth]))
        if directories.intersection(contents):
            raise ValueError("SDK archive contains conflicting file/directory paths")
        directories.discard("usr")
        directories.discard("usr/lib")
        directories.discard("codebadger")
        return [(name, 0o040700, b"") for name in sorted(directories, key=lambda n: (n.count("/"), n))] + entries, icu
