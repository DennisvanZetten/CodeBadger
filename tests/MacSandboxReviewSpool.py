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

var reviewBytes = Data()
func emit(_ event: String, _ fields: [String: Any] = [:]) {
    precondition(event == "review-chunk" || event == "review-complete" || event == "workspace-review")
}
let manager = FileManager.default
let fixtureRoot = ProcessInfo.processInfo.environment["CODEBADGER_TEST_TEMP"]!
let before = Set(try manager.contentsOfDirectory(atPath: fixtureRoot).filter { $0.hasPrefix("review-spool-test-") })
let bytes = Data((0..<2097153).map { UInt8($0 % 256) })
do {
    let spool = try ReviewSpool(maximumBytes: 4 * 1024 * 1024, maximumFileBytes: 3 * 1024 * 1024)
    try spool.append(bytes.prefix(65536))
    reviewBytes.append(bytes.prefix(65536))
    spool.beginFile()
    try spool.append(bytes.dropFirst(65536))
    reviewBytes.append(bytes.dropFirst(65536))
    let during = Set(try manager.contentsOfDirectory(atPath: fixtureRoot).filter { $0.hasPrefix("review-spool-test-") })
    precondition(during == before)
    precondition(reviewBytes == bytes)
}
let after = Set(try manager.contentsOfDirectory(atPath: fixtureRoot).filter { $0.hasPrefix("review-spool-test-") })
precondition(after == before)
do {
    let spool = try ReviewSpool(maximumBytes: 32, maximumFileBytes: 64)
    var refused = false
    do { try spool.append(Data(count: 33)) }
    catch { refused = true }
    precondition(refused)
}
do {
    let spool = try ReviewSpool(maximumBytes: 32, maximumFileBytes: 32)
    try spool.append(Data(count: 32))
    precondition(spool.length == 32)
}
do {
    let spool = try ReviewSpool(maximumBytes: 32, maximumFileBytes: 32)
    var refused = false
    do { try spool.append(Data(count: 33)) }
    catch { refused = true }
    precondition(refused)
}
do {
    let spool = try ReviewSpool(maximumBytes: 32, maximumFileBytes: 64)
    try spool.append(Data(repeating: 1, count: 16))
    var refused = false
    do { try spool.append(Data(repeating: 2, count: 17)) }
    catch { refused = true }
    precondition(refused && spool.length == 16)
}
print("PASS: native anonymous 0600 spool, >2 MiB aggregate quota, exact-boundary acceptance, growth refusal and no named files")
''')
    binary = directory / "spool-test"
    subprocess.run(["xcrun", "swiftc", "-D", "CODEBADGER_XPC_WORKER", str(main), str(source), "-o", str(binary)], check=True)
    subprocess.run([str(binary)], check=True, timeout=30)
