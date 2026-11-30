import CryptoKit
import Darwin
import Foundation

// Anonymous file in the helper's own sandbox container. No repository path,
// user-selected directory or named guest-content file is retained after open.
final class ReviewSpool {
    private let file: FileHandle
    private var hash = SHA256()
    private(set) var length: Int64 = 0
    private let maximumBytes: Int64
    private let maximumFileBytes: Int64
    private var currentFileBytes: Int64 = 0
    init(maximumBytes: Int64 = 2048 * 1024 * 1024 + 10000 * 4 + 20,
         maximumFileBytes: Int64 = 512 * 1024 * 1024) throws {
        guard maximumBytes > 0, maximumBytes <= 2048 * 1024 * 1024 + 10000 * 4 + 20 else { throw Self.error() }
        guard maximumFileBytes > 0, maximumFileBytes <= 512 * 1024 * 1024 else { throw Self.error() }
        self.maximumBytes = maximumBytes
        self.maximumFileBytes = maximumFileBytes
        var template = Array((NSTemporaryDirectory() + "codebadger-review-XXXXXX").utf8CString)
        let fd = mkstemp(&template)
        guard fd >= 0 else { throw Self.error() }
        let path = String(cString: template)
        // Unlink before any later setup can fail, so chmod/fcntl errors cannot
        // leave a named guest-content file behind in the helper container.
        guard unlink(path) == 0 else {
            Darwin.close(fd)
            throw Self.error()
        }
        var info = stat()
        guard fchmod(fd, 0o600) == 0, fcntl(fd, F_SETFD, FD_CLOEXEC) == 0,
              fstat(fd, &info) == 0, info.st_uid == geteuid(),
              (info.st_mode & 0o777) == 0o600, info.st_nlink == 0 else {
            Darwin.close(fd)
            throw Self.error()
        }
        file = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
    }
    func append(_ data: Data, countsTowardCurrentFile: Bool = true) throws {
        guard (!countsTowardCurrentFile || currentFileBytes + Int64(data.count) <= maximumFileBytes),
              length + Int64(data.count) <= maximumBytes else { throw Self.error() }
        try file.write(contentsOf: data)
        hash.update(data: data)
        length += Int64(data.count)
        if countsTowardCurrentFile { currentFileBytes += Int64(data.count) }
    }
    func beginFile() { currentFileBytes = 0 }
    func publish(chunked: Bool) throws {
        #if CODEBADGER_XPC_WORKER
        throw Self.error() // XPC review delivery uses only the host-owned fd.
        #else
        try file.synchronize()
        try file.seek(toOffset: 0)
        if chunked {
            var sequence = 0
            var sent = 0
            while Int64(sent) < length {
                let chunk = try file.read(upToCount: Int(min(65536, length - Int64(sent)))) ?? Data()
                guard !chunk.isEmpty else { throw Self.error() }
                emit("review-chunk", ["sequence": sequence, "bodyBase64": chunk.base64EncodedString()])
                sent += chunk.count
                sequence += 1
            }
            let digest = hash.finalize().map { String(format: "%02x", $0) }.joined()
            emit("review-complete", ["chunks": sequence, "length": Int(length), "sha256": digest])
        } else {
            // Legacy diagnostics remain deliberately small; never rebuild a
            // large base64 event just because anonymous staging is available.
            guard length <= 1048576 else { throw Self.error() }
            let data = try file.readToEnd() ?? Data()
            guard Int64(data.count) == length else { throw Self.error() }
            emit("workspace-review", ["bodyBase64": data.base64EncodedString()])
        }
        #endif
    }
    func copyToDescriptor(_ descriptor: Int32) throws {
        try file.synchronize()
        try file.seek(toOffset: 0)
        var sent = 0
        while Int64(sent) < length {
            let chunk = try file.read(upToCount: Int(min(65536, length - Int64(sent)))) ?? Data()
            guard !chunk.isEmpty else { throw Self.error() }
            try chunk.withUnsafeBytes { bytes in
                var offset = 0
                while offset < bytes.count {
                    let written = Darwin.write(descriptor, bytes.baseAddress!.advanced(by: offset), bytes.count - offset)
                    if written < 0 && errno == EINTR { continue }
                    guard written > 0 else { throw Self.error() }
                    offset += written
                }
            }
            sent += chunk.count
        }
        guard fsync(descriptor) == 0 else { throw Self.error() }
    }
    deinit { try? file.close() }
    private static func error() -> NSError { NSError(domain: "CodeBadger.ReviewSpool", code: 1) }
}
