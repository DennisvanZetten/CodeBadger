import Darwin
import Foundation
import Virtualization

// Fixed one-file diagnostic; bounded untrusted guest data is never applied here.
final class ReviewCheck: NSObject, VZVirtioSocketListenerDelegate {
    private let listener = VZVirtioSocketListener()
    private var accepted = false
    private let completion: (Result<Data, Error>) -> Void
    init(device: VZVirtioSocketDevice, completion: @escaping (Result<Data, Error>) -> Void) {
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
    private static func capture(_ fd: Int32) throws -> Data {
        var timeout = timeval(tv_sec: 10, tv_usec: 0)
        var noSigPipe: Int32 = 1
        guard setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size)) == 0 else { throw failure() }
        let header = try read(fd, 4)
        let count = header.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
        guard count <= 1048576 else { throw failure() }
        let content = try read(fd, Int(count))
        var byte: UInt8 = 0
        guard Darwin.read(fd, &byte, 1) == 0 else { throw failure() }
        byte = 75
        guard Darwin.write(fd, &byte, 1) == 1 else { throw failure() }
        return header + content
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
    private static func failure() -> NSError { NSError(domain: "CodeBadger.ReviewCheck", code: 1) }
}
