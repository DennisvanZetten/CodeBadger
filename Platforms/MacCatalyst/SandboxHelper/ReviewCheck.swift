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
    private static func capture(_ fd: Int32) throws -> ReviewSpool {
        var timeout = timeval(tv_sec: 10, tv_usec: 0)
        var noSigPipe: Int32 = 1
        guard setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size)) == 0 else { throw failure() }
        let manifestHeader = try read(fd, 4)
        let files = number(manifestHeader)
        guard files > 0, files <= 10000 else { throw failure() }
        let result = try ReviewSpool()
        var total: UInt64 = 0
        for _ in 0..<files {
            let header = try read(fd, 4)
            let count = number(header)
            try result.append(header)
            if count == UInt32.max { continue }
            total += UInt64(count)
            guard total + UInt64(files) * 4 <= 16 * 1024 * 1024 else { throw failure() }
            var remaining = Int(count)
            while remaining > 0 {
                let chunk = try read(fd, min(remaining, 65536))
                try result.append(chunk)
                remaining -= chunk.count
            }
        }
        var byte: UInt8 = 0
        guard try read(fd, 8) == Data("CBRVDONE".utf8) else { throw failure() }
        byte = 75
        guard Darwin.write(fd, &byte, 1) == 1 else { throw failure() }
        return result
    }
    private static func number(_ bytes: Data) -> UInt32 {
        bytes.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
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
