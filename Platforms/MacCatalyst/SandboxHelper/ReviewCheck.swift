import Darwin
import Foundation
import Virtualization

// Bounded manifest-order diagnostic; untrusted guest data is never applied here.
final class ReviewCheck: NSObject, VZVirtioSocketListenerDelegate {
    private let listener = VZVirtioSocketListener()
    private var accepted = false
    private let completion: (Result<ReviewSpool, Error>) -> Void
    init(device: VZVirtioSocketDevice, completion: @escaping (Result<ReviewSpool, Error>) -> Void) {
        self.completion = completion
        super.init()
        listener.delegate = self
        device.setSocketListener(listener, forPort: 4054)
    }
    func listener(_ listener: VZVirtioSocketListener, shouldAcceptNewConnection connection: VZVirtioSocketConnection,
                  from socketDevice: VZVirtioSocketDevice) -> Bool {
        guard !accepted else { return false }
        accepted = true
        DispatchQueue.global().async {
            let result = Result { try Self.capture(connection.fileDescriptor) }
            DispatchQueue.main.async { connection.close(); self.completion(result) }
        }
        return true
    }
    static func capture(_ fd: Int32) throws -> ReviewSpool {
        var timeout = timeval(tv_sec: 10, tv_usec: 0)
        var noSigPipe: Int32 = 1
        guard setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size)) == 0 else { throw failure() }
        let magic = try read(fd, 8)
        guard magic == Data("CBRV0002".utf8) else { throw failure() }
        let manifestHeader = try read(fd, 4)
        let files = number(manifestHeader)
        guard files > 0, files <= 10000 else { throw failure() }
        let fileLimit = number(try read(fd, 4))
        let totalLimit = number(try read(fd, 4))
        guard fileLimit > 0, fileLimit <= 512 * 1024 * 1024,
              totalLimit > 0, totalLimit <= 2048 * 1024 * 1024 else { throw failure() }
        let maximumReviewBytes = Int64(totalLimit) + Int64(files) * 4 + 20
        let result = try ReviewSpool(maximumBytes: maximumReviewBytes, maximumFileBytes: Int64(fileLimit))
        var sentBytes: UInt64 = 0
        var sentFile = 0
        var hasCurrentFile = false
        func send(_ data: Data, fileContent: Bool = false) throws {
            let size = UInt64(data.count)
            guard sentBytes + size <= UInt64(totalLimit) + UInt64(files) * 4 + 20 else { throw failure() }
            if fileContent && hasCurrentFile {
                guard sentFile + data.count <= Int(fileLimit) else { throw failure() }
                sentFile += data.count
            }
            try result.append(data, countsTowardCurrentFile: false)
            sentBytes += size
        }
        try send(magic)
        try send(manifestHeader)
        try send(withLittleEndian(fileLimit))
        try send(withLittleEndian(totalLimit))
        var total: UInt64 = 0
        for _ in 0..<files {
            sentFile = 0
            hasCurrentFile = false
            let header = try read(fd, 4)
            let count = number(header)
            try send(header)
            if count == UInt32.max { continue }
            guard count <= fileLimit else { throw failure() }
            total += UInt64(count)
            guard total <= UInt64(totalLimit) else { throw failure() }
            hasCurrentFile = true
            result.beginFile()
            var remaining = Int(count)
            while remaining > 0 {
                let chunk = try read(fd, min(remaining, 65536))
                try send(chunk, fileContent: true)
                remaining -= chunk.count
            }
        }
        guard try read(fd, 8) == Data("CBRVDONE".utf8) else { throw failure() }
        var trailing: UInt8 = 0
        while true {
            let count = Darwin.read(fd, &trailing, 1)
            if count < 0 && errno == EINTR { continue }
            guard count == 0 else { throw failure() }
            break
        }
        var acknowledgement: UInt8 = 75
        var offset = 0
        while offset < 1 {
            let written = Darwin.write(fd, &acknowledgement, 1)
            if written < 0 && errno == EINTR { continue }
            guard written > 0 else { throw failure() }
            offset += written
        }
        return result
    }
    private static func number(_ bytes: Data) -> UInt32 {
        bytes.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
    }
    private static func withLittleEndian(_ value: UInt32) -> Data {
        Data((0..<4).map { UInt8(truncatingIfNeeded: value >> (8 * $0)) })
    }
    private static func read(_ fd: Int32, _ count: Int) throws -> Data {
        var data = Data(count: count)
        try data.withUnsafeMutableBytes { buffer in
            var offset = 0
            while offset < count {
                let n = Darwin.read(fd, buffer.baseAddress!.advanced(by: offset), count - offset)
                if n < 0 && errno == EINTR { continue }
                guard n > 0 else { throw failure() }
                offset += n
            }
        }
        return data
    }
    private static func failure(line: Int = #line) -> NSError { NSError(domain: "CodeBadger.ReviewCheck", code: line) }
}
