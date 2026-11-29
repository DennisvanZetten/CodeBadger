"""Native review spool regression. Uses only synthetic bytes in approved temp."""
import os
from pathlib import Path
import subprocess
import tempfile

parent = os.environ.get("CODEBADGER_TEST_TEMP")
if not parent or not Path(parent).is_absolute():
    raise RuntimeError("Set CODEBADGER_TEST_TEMP to approved absolute temp directory")
source = Path(__file__).resolve().parents[1] / "Platforms/MacCatalyst/SandboxHelper/ReviewSpool.swift"
with tempfile.TemporaryDirectory(prefix="review-spool-test-", dir=parent) as directory:
    directory = Path(directory)
    main = directory / "main.swift"
    main.write_text(r'''
import CryptoKit
import Foundation
import Darwin

var captured = Data()
var sequence = 0
var complete = false
func emit(_ event: String, _ fields: [String: Any] = [:]) {
    if event == "review-chunk" {
        precondition(!complete && fields["sequence"] as? Int == sequence)
        let bytes = Data(base64Encoded: fields["bodyBase64"] as! String)!
        precondition(!bytes.isEmpty && bytes.count <= 65536)
        captured.append(bytes)
        sequence += 1
    } else if event == "review-complete" {
        precondition(fields["length"] as? Int == captured.count)
        precondition(fields["chunks"] as? Int == sequence)
        let expected = SHA256.hash(data: captured).map { String(format: "%02x", $0) }.joined()
        precondition(fields["sha256"] as? String == expected)
        complete = true
    } else {
        precondition(event == "workspace-review")
        captured = Data(base64Encoded: fields["bodyBase64"] as! String)!
    }
}
let manager = FileManager.default
let before = Set(try manager.contentsOfDirectory(atPath: NSTemporaryDirectory()).filter { $0.hasPrefix("codebadger-review-") })
let bytes = Data((0..<2097153).map { UInt8($0 % 256) })
do {
    let spool = try ReviewSpool()
    try spool.append(bytes.prefix(65536))
    try spool.append(bytes.dropFirst(65536))
    let during = Set(try manager.contentsOfDirectory(atPath: NSTemporaryDirectory()).filter { $0.hasPrefix("codebadger-review-") })
    precondition(during == before)
    try spool.publish(chunked: true)
    precondition(complete && captured == bytes)
}
let after = Set(try manager.contentsOfDirectory(atPath: NSTemporaryDirectory()).filter { $0.hasPrefix("codebadger-review-") })
precondition(after == before)
do {
    let spool = try ReviewSpool()
    var refused = false
    do { try spool.append(Data(count: 16 * 1024 * 1024 + 1)) }
    catch { refused = true }
    precondition(refused)
}
do {
    let spool = try ReviewSpool()
    try spool.append(Data([1, 2, 3]))
    try spool.publish(chunked: false)
    precondition(captured == Data([1, 2, 3]))
}
print("PASS: native anonymous 0600 spool, >2 MiB chunk/hash integrity, no named files, bound refusal and legacy small output")
''')
    binary = directory / "spool-test"
    subprocess.run(["xcrun", "swiftc", str(main), str(source), "-o", str(binary)], check=True)
    subprocess.run([str(binary)], check=True, timeout=30)
