import CryptoKit
import Darwin
import Foundation
import Virtualization

// Diagnostic transfer. Input is a bounded binary snapshot stream on stdin,
// never a host filename. Only one guest connection is accepted per VM.
final class WorkspaceTransfer: NSObject, VZVirtioSocketListenerDelegate {
    private let listener = VZVirtioSocketListener()
    private var accepted = false
    private let completion: (Result<Void, Error>) -> Void
    private let retainInput: Bool
    private let inputFd: Int32

    init(device: VZVirtioSocketDevice, retainInput: Bool = false, inputFd: Int32 = STDIN_FILENO, completion: @escaping (Result<Void, Error>) -> Void) {
        self.completion = completion
        self.retainInput = retainInput
        self.inputFd = inputFd
        super.init()
        listener.delegate = self
        device.setSocketListener(listener, forPort: 4051)
    }

    func listener(_ listener: VZVirtioSocketListener, shouldAcceptNewConnection connection: VZVirtioSocketConnection,
                  from socketDevice: VZVirtioSocketDevice) -> Bool {
        guard !accepted else { return false }
        accepted = true
        DispatchQueue.global().async {
            let result = Result { try Self.exchange(connection.fileDescriptor, retainInput: self.retainInput, inputFd: self.inputFd) }
            DispatchQueue.main.async {
                connection.close()
                self.completion(result)
            }
        }
        return true
    }

    private static func exchange(_ guest: Int32, retainInput: Bool, inputFd: Int32) throws {
        var timeout = timeval(tv_sec: 10, tv_usec: 0)
        var noSigPipe: Int32 = 1
        guard setsockopt(guest, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(guest, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(guest, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size)) == 0 else { throw failure() }
        let header = try read(inputFd, 20)
        guard header.prefix(8) == Data("CBWS0001".utf8) else { throw failure() }
        let count = number(header.subdata(in: 8..<12))
        let fileLimit = number(header.subdata(in: 12..<16))
        let totalLimit = number(header.subdata(in: 16..<20))
        guard count > 0, count <= 10000, fileLimit > 0, fileLimit <= 512 * 1024 * 1024,
              totalLimit > 0, totalLimit <= 2048 * 1024 * 1024 else { throw failure() }
        try write(guest, header)
        var total: UInt64 = 0
        var paths = Set<String>()
        for _ in 0..<count {
            let pathHeader = try read(inputFd, 4)
            let pathLength = number(pathHeader)
            guard pathLength > 0, pathLength <= 1024 else { throw failure() }
            let pathBytes = try read(inputFd, Int(pathLength))
            guard let path = String(data: pathBytes, encoding: .ascii), validPath(path),
                  paths.insert(path.lowercased()).inserted else { throw failure() }
            let sizeHeader = try read(inputFd, 4)
            let size = number(sizeHeader)
            total += UInt64(size)
            guard size <= fileLimit, total <= totalLimit else { throw failure() }
            try write(guest, pathHeader + pathBytes + sizeHeader)
            var sentHash = SHA256()
            var remaining = Int(size)
            while remaining > 0 {
                let chunk = try read(inputFd, min(remaining, 65536))
                sentHash.update(data: chunk)
                try write(guest, chunk)
                remaining -= chunk.count
            }
            guard number(try read(guest, 4)) == size else { throw failure() }
            var storedHash = SHA256()
            remaining = Int(size)
            while remaining > 0 {
                let chunk = try read(guest, min(remaining, 65536))
                storedHash.update(data: chunk)
                remaining -= chunk.count
            }
            guard sentHash.finalize() == storedHash.finalize() else { throw failure() }
        }
        let end = try read(inputFd, 8)
        guard end == Data("CBWSDONE".utf8) else { throw failure() }
        var byte: UInt8 = 0
        if !retainInput { guard Darwin.read(inputFd, &byte, 1) == 0 else { throw failure() } }
        try write(guest, end)
        guard try read(guest, 8) == end else { throw failure() }
        shutdown(guest, SHUT_WR)
        guard Darwin.read(guest, &byte, 1) == 0 else { throw failure() }
    }

    private static func validPath(_ path: String) -> Bool {
        let parts = path.split(separator: "/", omittingEmptySubsequences: false)
        return parts.count <= 21 && parts.allSatisfy { part in
            let lower = part.lowercased()
            let sensitive = [".git", ".hg", ".svn", ".ssh", ".aws", ".azure", ".opencode", ".claude", ".codex",
                             ".mcp.json", ".npmrc", ".pypirc", ".netrc", "opencode.json", "opencode.jsonc"]
            if sensitive.contains(lower) || lower.contains(".env") || lower.contains("secret") || lower.contains("credential") ||
                lower.hasPrefix("id_rsa") || lower.hasPrefix("id_ed25519") ||
                [".pem", ".key", ".pfx", ".p12", ".kdbx"].contains(where: { lower.hasSuffix($0) }) { return false }
            return !part.isEmpty && part != "." && part != ".." && !part.hasSuffix(".") && part.utf8.count <= 255 &&
            part.utf8.allSatisfy { (65...90).contains($0) || (97...122).contains($0) || (48...57).contains($0) || [46, 95, 45].contains($0) }
        }
    }

    private static func number(_ bytes: Data) -> UInt32 {
        bytes.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
    }
    private static func read(_ fd: Int32, _ count: Int) throws -> Data {
        var data = Data(count: count)
        try data.withUnsafeMutableBytes { buffer in
            var offset = 0
            while offset < count {
                var ready = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
                var polled: Int32
                repeat { polled = poll(&ready, 1, 10000) } while polled < 0 && errno == EINTR
                guard polled > 0 else { throw failure() }
                let received = Darwin.read(fd, buffer.baseAddress!.advanced(by: offset), count - offset)
                if received < 0 && errno == EINTR { continue }
                guard received > 0 else { throw failure() }
                offset += received
            }
        }
        return data
    }
    private static func write(_ fd: Int32, _ data: Data) throws {
        try data.withUnsafeBytes { buffer in
            var offset = 0
            while offset < buffer.count {
                let sent = Darwin.write(fd, buffer.baseAddress!.advanced(by: offset), buffer.count - offset)
                if sent < 0 && errno == EINTR { continue }
                guard sent > 0 else { throw failure() }
                offset += sent
            }
        }
    }
    private static func failure() -> NSError { NSError(domain: "CodeBadger.WorkspaceTransfer", code: 1) }
}
