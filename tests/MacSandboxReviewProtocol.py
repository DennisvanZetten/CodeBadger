"""Native host/guest review framing regression using local socketpairs only."""
import os
from pathlib import Path
import subprocess
import tempfile

parent = os.environ.get("CODEBADGER_TEST_TEMP")
if not parent or not Path(parent).is_absolute():
    raise RuntimeError("Set CODEBADGER_TEST_TEMP to approved absolute temp directory")
repository = Path(__file__).resolve().parents[1]
source = repository / "Platforms/MacCatalyst/SandboxHelper"

with tempfile.TemporaryDirectory(prefix="review-protocol-test-", dir=parent) as directory:
    directory = Path(directory)
    main = directory / "main.swift"
    main.write_text(r'''
import Darwin
import Foundation
import Dispatch

func u32(_ value: UInt32) -> Data {
    Data((0..<4).map { UInt8(truncatingIfNeeded: value >> (8 * $0)) })
}
func frame(_ magic: Data = Data("CBRV0002".utf8), _ payload: Data = Data("review payload".utf8), trailing: Data = Data()) -> Data {
    magic + u32(1) + u32(32 * 1024 * 1024) + u32(32 * 1024 * 1024) +
        u32(UInt32(payload.count)) + payload + Data("CBRVDONE".utf8) + trailing
}
func exercise(_ bytes: Data, succeeds: Bool, expectedRecord: Data? = nil) throws {
    var fds: [Int32] = [0, 0]
    guard socketpair(AF_UNIX, SOCK_STREAM, 0, &fds) == 0 else { fatalError("socketpair") }
    defer { close(fds[0]); close(fds[1]) }
    let sent = DispatchSemaphore(value: 0)
    DispatchQueue.global().async {
        do {
            try bytes.withUnsafeBytes { raw in
                var offset = 0
                while offset < raw.count {
                    let n = Darwin.write(fds[1], raw.baseAddress!.advanced(by: offset), raw.count - offset)
                    guard n > 0 else { throw NSError(domain: "test", code: 1) }
                    offset += n
                }
            }
            _ = shutdown(fds[1], SHUT_WR)
        } catch { }
        sent.signal()
    }
    var accepted = false
    do {
        let spool = try ReviewCheck.capture(fds[0])
        accepted = true
        guard let expectedRecord, spool.length == Int64(expectedRecord.count) else { throw NSError(domain: "test", code: 3) }
        var ack: UInt8 = 0
        guard Darwin.read(fds[1], &ack, 1) == 1, ack == 75 else { throw NSError(domain: "test", code: 4) }
        let actualPath = URL(fileURLWithPath: ProcessInfo.processInfo.environment["REVIEW_TEST_OUTPUT"]!).appendingPathComponent("actual.bin")
        let expectedPath = URL(fileURLWithPath: ProcessInfo.processInfo.environment["REVIEW_TEST_OUTPUT"]!).appendingPathComponent("expected.bin")
        try FileManager.default.createDirectory(at: expectedPath.deletingLastPathComponent(), withIntermediateDirectories: true)
        try expectedRecord.write(to: expectedPath)
        let outputFd = open(actualPath.path, O_CREAT | O_TRUNC | O_RDWR, 0o600)
        guard outputFd >= 0 else { throw NSError(domain: "test", code: 6) }
        defer { close(outputFd) }
        try spool.copyToDescriptor(outputFd)
        guard lseek(outputFd, 0, SEEK_SET) == 0 else { throw NSError(domain: "test", code: 7) }
        let comparison = Process()
        comparison.executableURL = URL(fileURLWithPath: "/usr/bin/cmp")
        comparison.arguments = ["-s", actualPath.path, expectedPath.path]
        try comparison.run()
        comparison.waitUntilExit()
        guard comparison.terminationStatus == 0 else { throw NSError(domain: "test", code: 9) }
        guard sent.wait(timeout: .now() + 10) == .success else { throw NSError(domain: "test", code: 5) }
    } catch {
        _ = sent.wait(timeout: .now() + 10)
        if succeeds { throw error }
    }
    if !succeeds && accepted { throw NSError(domain: "test", code: 10) }
}

let content = Data("review payload".utf8)
let expected = Data("CBRV0002".utf8) + u32(1) + u32(32 * 1024 * 1024) + u32(32 * 1024 * 1024) + u32(UInt32(content.count)) + content
try exercise(frame(), succeeds: true, expectedRecord: expected)
try exercise(frame(Data("BADMAGIC".utf8)), succeeds: false)
try exercise(Data("CBRV0002".utf8), succeeds: false)
try exercise(frame(trailing: Data([0x41])), succeeds: false)
let large = Data(repeating: 0x5a, count: 16 * 1024 * 1024 + 1)
let largeExpected = Data("CBRV0002".utf8) + u32(1) + u32(32 * 1024 * 1024) + u32(32 * 1024 * 1024) + u32(UInt32(large.count)) + large
try exercise(frame(Data("CBRV0002".utf8), large), succeeds: true, expectedRecord: largeExpected)
print("PASS: CBRV0002 magic, metadata and payload framing; malformed/truncated/trailing input refused; >16 MiB accepted")
''')
    binary = directory / "review-protocol-test"
    output = directory / "captured-review.bin"
    environment = os.environ.copy()
    environment["REVIEW_TEST_OUTPUT"] = str(output)
    subprocess.run(["xcrun", "swiftc", "-D", "CODEBADGER_XPC_WORKER", str(main),
                    str(source / "ReviewCheck.swift"), str(source / "ReviewSpool.swift"),
                    "-framework", "Virtualization", "-o", str(binary)], check=True)
    subprocess.run([str(binary)], check=True, timeout=60, env=environment)
