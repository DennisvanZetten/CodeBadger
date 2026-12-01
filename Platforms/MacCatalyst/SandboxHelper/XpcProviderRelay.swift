import Darwin
import Foundation
import Virtualization

// Host-issued socketpair descriptor, never a TCP/Unix pathname listener.
// One outstanding request, correlated IDs, bounded frames and request quota.
final class XpcProviderRelay: NSObject, VZVirtioSocketListenerDelegate {
    private let listener = VZVirtioSocketListener()
    private let host: Int32
    private let completion: (Bool) -> Void
    private var busy = false
    private var next: UInt32 = 0
    init(device: VZVirtioSocketDevice, host: Int32, completion: @escaping (Bool) -> Void) {
        self.host = host
        self.completion = completion
        super.init()
        listener.delegate = self
        device.setSocketListener(listener, forPort: 4053)
    }
    func listener(_ listener: VZVirtioSocketListener, shouldAcceptNewConnection connection: VZVirtioSocketConnection,
                  from socketDevice: VZVirtioSocketDevice) -> Bool {
        guard !busy, next < 100 else { return false }
        busy = true
        next += 1
        let id = next
        DispatchQueue.global().async {
            let succeeded: Bool
            do {
                try Self.configure(connection.fileDescriptor)
                try Self.configure(self.host)
                let count = Self.number(try Self.read(connection.fileDescriptor, 4))
                guard count > 0, count <= 4 * 1024 * 1024 else { throw Failure.invalid }
                let request = try Self.read(connection.fileDescriptor, Int(count))
                guard String(data: request, encoding: .utf8) != nil else { throw Failure.invalid }
                try Self.write(self.host, Self.bytes(id) + Self.bytes(count) + request)
                let header = try Self.read(self.host, 8)
                let responseCount = Self.number(header.subdata(in: 4..<8))
                guard Self.number(header.prefix(4)) == id, responseCount > 0, responseCount <= 1024 * 1024 else { throw Failure.invalid }
                let response = try Self.read(self.host, Int(responseCount))
                guard String(data: response, encoding: .utf8) != nil else { throw Failure.invalid }
                try Self.write(connection.fileDescriptor, Self.bytes(responseCount) + response)
                succeeded = true
            } catch { succeeded = false }
            DispatchQueue.main.async {
                connection.close()
                self.busy = false
                self.completion(succeeded)
            }
        }
        return true
    }
    private static func configure(_ fd: Int32) throws {
        var timeout = timeval(tv_sec: 60, tv_usec: 0)
        var noSigPipe: Int32 = 1
        guard setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size)) == 0 else { throw Failure.invalid }
    }
    private static func read(_ fd: Int32, _ count: Int) throws -> Data {
        var data = Data(count: count)
        try data.withUnsafeMutableBytes { bytes in
            var offset = 0
            while offset < count {
                let n = Darwin.read(fd, bytes.baseAddress!.advanced(by: offset), count - offset)
                if n < 0 && errno == EINTR { continue }
                guard n > 0 else { throw Failure.invalid }
                offset += n
            }
        }
        return data
    }
    private static func write(_ fd: Int32, _ data: Data) throws {
        try data.withUnsafeBytes { bytes in
            var offset = 0
            while offset < bytes.count {
                let n = Darwin.write(fd, bytes.baseAddress!.advanced(by: offset), bytes.count - offset)
                if n < 0 && errno == EINTR { continue }
                guard n > 0 else { throw Failure.invalid }
                offset += n
            }
        }
    }
    private static func number(_ data: Data) -> UInt32 {
        data.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
    }
    private static func bytes(_ value: UInt32) -> Data {
        Data([UInt8(value & 255), UInt8((value >> 8) & 255), UInt8((value >> 16) & 255), UInt8(value >> 24)])
    }
    private enum Failure: Error { case invalid }
}
