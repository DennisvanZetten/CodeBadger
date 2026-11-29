import Darwin
import Foundation
import Virtualization

// Single diagnostic channel, bounded frames in both directions. VM lifecycle
// remains owned by BootCheck; controls never select host paths or credentials.
final class ControlRelay: NSObject, VZVirtioSocketListenerDelegate {
    private final class FailureState: @unchecked Sendable {
        private let lock = NSLock()
        private var value: Error?
        func set(_ error: Error) { lock.lock(); value = error; lock.unlock() }
        func get() -> Error? { lock.lock(); defer { lock.unlock() }; return value }
    }
    private let listener = VZVirtioSocketListener()
    private var accepted = false
    private let completion: (Result<Void, Error>) -> Void
    private let mux: HostInputMux?
    init(device: VZVirtioSocketDevice, mux: HostInputMux? = nil, completion: @escaping (Result<Void, Error>) -> Void) {
        self.completion = completion
        self.mux = mux
        super.init()
        listener.delegate = self
        device.setSocketListener(listener, forPort: 4055)
    }
    func listener(_ listener: VZVirtioSocketListener, shouldAcceptNewConnection connection: VZVirtioSocketConnection,
                  from socketDevice: VZVirtioSocketDevice) -> Bool {
        guard !accepted else { return false }
        accepted = true
        let fd = connection.fileDescriptor
        var noSigPipe: Int32 = 1
        guard setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size)) == 0 else { return false }
        let group = DispatchGroup()
        let failure = FailureState()
        for outbound in [true, false] {
            group.enter()
            DispatchQueue.global().async {
                do {
                    if outbound {
                        for _ in 0..<1000 {
                            let payload: Data
                            let header: Data
                            if let mux = self.mux {
                                payload = try mux.control()
                                let n = UInt32(payload.count)
                                header = Data([UInt8(n & 255), UInt8((n >> 8) & 255), UInt8((n >> 16) & 255), UInt8(n >> 24)])
                            } else {
                            header = try Self.read(STDIN_FILENO, 4)
                            let count = Self.length(header)
                            guard count > 0, count <= 65536 else { throw Self.error() }
                            payload = try Self.read(STDIN_FILENO, Int(count))
                            }
                            try Self.write(fd, header + payload)
                            let object = try JSONSerialization.jsonObject(with: payload) as? [String: Any]
                            if object?["operation"] as? String == "stop" { break }
                        }
                    } else {
                        var closed = false
                        for _ in 0..<1000 {
                            let header = try Self.read(fd, 4)
                            let count = Self.length(header)
                            guard count > 0, count <= 65536 else { throw Self.error() }
                            let payload = try Self.read(fd, Int(count))
                            guard String(data: payload, encoding: .utf8) != nil else { throw Self.error() }
                            emit("control-event", ["bodyBase64": payload.base64EncodedString()])
                            let object = try JSONSerialization.jsonObject(with: payload) as? [String: Any]
                            if object?["event"] as? String == "sdk-closed" { closed = true; break }
                        }
                        guard closed else { throw Self.error() }
                    }
                } catch {
                    failure.set(error)
                    shutdown(fd, SHUT_RDWR)
                }
                group.leave()
            }
        }
        group.notify(queue: .main) {
            connection.close()
            let error = failure.get()
            if error == nil { do { try self.mux?.finish() } catch { self.completion(.failure(error)); return } }
            self.completion(error.map { .failure($0) } ?? .success(()))
        }
        return true
    }
    private static func length(_ bytes: Data) -> UInt32 {
        bytes.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
    }
    private static func read(_ fd: Int32, _ count: Int) throws -> Data {
        var data = Data(count: count)
        try data.withUnsafeMutableBytes { buffer in
            var offset = 0
            while offset < count {
                var ready = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
                var result: Int32
                repeat { result = poll(&ready, 1, 60000) } while result < 0 && errno == EINTR
                guard result > 0 else { throw error() }
                let n = Darwin.read(fd, buffer.baseAddress!.advanced(by: offset), count - offset)
                if n < 0 && errno == EINTR { continue }
                guard n > 0 else { throw error() }
                offset += n
            }
        }
        return data
    }
    private static func write(_ fd: Int32, _ data: Data) throws {
        try data.withUnsafeBytes { buffer in
            var offset = 0
            while offset < buffer.count {
                var ready = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
                guard poll(&ready, 1, 10000) > 0 else { throw error() }
                let n = Darwin.write(fd, buffer.baseAddress!.advanced(by: offset), buffer.count - offset)
                if n < 0 && errno == EINTR { continue }
                guard n > 0 else { throw error() }
                offset += n
            }
        }
    }
    private static func error() -> NSError { NSError(domain: "CodeBadger.ControlRelay", code: 1) }
}
