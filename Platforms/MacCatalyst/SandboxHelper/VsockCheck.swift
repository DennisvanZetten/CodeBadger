import Darwin
import Foundation
import Virtualization

final class VsockCheck: NSObject, VZVirtioSocketListenerDelegate {
    private let listener = VZVirtioSocketListener()
    private var connection: VZVirtioSocketConnection?
    private var accepted = false
    private let completion: (Result<Void, Error>) -> Void
    private let expected: Data

    init(device: VZVirtioSocketDevice, expected: String = "codebadger-vsock-check-v1", completion: @escaping (Result<Void, Error>) -> Void) {
        self.completion = completion
        self.expected = Data(expected.utf8)
        super.init()
        listener.delegate = self
        device.setSocketListener(listener, forPort: 4050)
    }

    func listener(_ listener: VZVirtioSocketListener, shouldAcceptNewConnection connection: VZVirtioSocketConnection,
                  from socketDevice: VZVirtioSocketDevice) -> Bool {
        guard !accepted else { return false }
        accepted = true
        self.connection = connection
        // Blocking reads must never block the Virtualization queue. Only this
        // worker touches the descriptor; the VZ connection owns its lifetime.
        DispatchQueue.global().async {
            let result = Result { try Self.exchange(connection.fileDescriptor, expected: self.expected) }
            DispatchQueue.main.async {
                connection.close()
                self.connection = nil
                self.completion(result)
            }
        }
        return true
    }

    private static func exchange(_ fd: Int32, expected: Data) throws {
        var timeout = timeval(tv_sec: 5, tv_usec: 0)
        guard setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0 else {
            throw failure()
        }
        var noSigPipe: Int32 = 1
        guard setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size)) == 0 else { throw failure() }
        guard try readFrame(fd, maximum: 64) == expected else { throw failure() }
        var frame = Data([UInt8(expected.count), 0, 0, 0])
        frame.append(expected)
        try frame.withUnsafeBytes { buffer in
            var offset = 0
            while offset < buffer.count {
                let count = Darwin.write(fd, buffer.baseAddress!.advanced(by: offset), buffer.count - offset)
                if count < 0 && errno == EINTR { continue }
                guard count > 0 else { throw failure() }
                offset += count
            }
        }
        guard try readFrame(fd, maximum: 64) == Data("verified".utf8) else { throw failure() }
        // Reject unsolicited trailing data; success requires clean guest EOF.
        var byte: UInt8 = 0
        var count: Int
        repeat { count = Darwin.read(fd, &byte, 1) } while count < 0 && errno == EINTR
        guard count == 0 else { throw failure() }
    }

    private static func readFrame(_ fd: Int32, maximum: Int) throws -> Data {
        let header = try readExactly(fd, count: 4)
        let length = header.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
        guard length > 0, length <= maximum else { throw failure() }
        return try readExactly(fd, count: Int(length))
    }

    private static func readExactly(_ fd: Int32, count: Int) throws -> Data {
        var data = Data(count: count)
        try data.withUnsafeMutableBytes { buffer in
            var offset = 0
            while offset < count {
                let received = Darwin.read(fd, buffer.baseAddress!.advanced(by: offset), count - offset)
                if received < 0 && errno == EINTR { continue }
                guard received > 0 else { throw failure() }
                offset += received
            }
        }
        return data
    }

    private static func failure() -> NSError { NSError(domain: "CodeBadger.VsockCheck", code: 1) }
}
