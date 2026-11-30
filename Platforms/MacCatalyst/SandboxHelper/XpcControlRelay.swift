import Darwin
import Foundation
import Virtualization

// Anonymous host socketpair capability, separate from provider traffic.
final class XpcControlRelay: NSObject, VZVirtioSocketListenerDelegate {
    private let listener = VZVirtioSocketListener()
    private let host: Int32
    private let completion: (Bool) -> Void
    private var accepted = false
    private let lock = NSLock()
    private var failed = false
    init(device: VZVirtioSocketDevice, host: Int32, completion: @escaping (Bool) -> Void) {
        self.host = host
        self.completion = completion
        super.init()
        listener.delegate = self
        device.setSocketListener(listener, forPort: 4055)
    }
    func listener(_ listener: VZVirtioSocketListener, shouldAcceptNewConnection connection: VZVirtioSocketConnection,
                  from socketDevice: VZVirtioSocketDevice) -> Bool {
        guard !accepted else { return false }
        accepted = true
        let group = DispatchGroup()
        for outbound in [true, false] {
            group.enter()
            DispatchQueue.global().async {
                do {
                    let source = outbound ? self.host : connection.fileDescriptor
                    let target = outbound ? connection.fileDescriptor : self.host
                    var noSigPipe: Int32 = 1
                    guard setsockopt(target, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size)) == 0 else { throw Failure.invalid }
                    var complete = false
                    if outbound {
                        // Bootstrap frame is separate from prompt/interrupt/stop.
                        // Legacy bundles start directly with a command; only a
                        // marked general runner consumes configuration first.
                        if Bundle.main.object(forInfoDictionaryKey: "CodeBadgerGeneralRunner") as? Bool == true {
                            let header = try Self.read(source, 4)
                            let size = header.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
                            guard size > 0, size <= 16384 else { throw Failure.invalid }
                            let bytes = try Self.read(source, Int(size))
                            guard let settings = try JSONSerialization.jsonObject(with: bytes) as? [String: Any],
                                  settings.count == 1, let model = settings["model"] as? String,
                                  !model.isEmpty, model.count <= 256, !model.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) else { throw Failure.invalid }
                            try Self.write(target, header + bytes)
                        }
                    }
                    for _ in 0..<1000 {
                        let header = try Self.read(source, 4)
                        let size = header.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
                        guard size > 0, size <= 65536 else { throw Failure.invalid }
                        let bytes = try Self.read(source, Int(size))
                        guard let object = try JSONSerialization.jsonObject(with: bytes) as? [String: Any] else { throw Failure.invalid }
                        try Self.write(target, header + bytes)
                        if outbound ? object["operation"] as? String == "stop" : object["event"] as? String == "sdk-closed" {
                            complete = true
                            break
                        }
                    }
                    guard complete else { throw Failure.invalid }
                } catch {
                    self.lock.lock(); self.failed = true; self.lock.unlock()
                    shutdown(connection.fileDescriptor, SHUT_RDWR)
                    shutdown(self.host, SHUT_RDWR)
                }
                group.leave()
            }
        }
        group.notify(queue: .main) {
            connection.close()
            self.lock.lock(); let success = !self.failed; self.lock.unlock()
            self.completion(success)
        }
        return true
    }
    private static func read(_ fd: Int32, _ count: Int) throws -> Data {
        var bytes = Data(count: count)
        try bytes.withUnsafeMutableBytes { buffer in
            var offset = 0
            while offset < count {
                var ready = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
                var polled: Int32
                repeat { polled = poll(&ready, 1, 60000) } while polled < 0 && errno == EINTR
                guard polled > 0 else { throw Failure.invalid }
                let n = Darwin.read(fd, buffer.baseAddress!.advanced(by: offset), count - offset)
                if n < 0 && errno == EINTR { continue }
                guard n > 0 else { throw Failure.invalid }
                offset += n
            }
        }
        return bytes
    }
    private static func write(_ fd: Int32, _ bytes: Data) throws {
        try bytes.withUnsafeBytes { buffer in
            var offset = 0
            while offset < bytes.count {
                var ready = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
                guard poll(&ready, 1, 10000) > 0 else { throw Failure.invalid }
                let n = Darwin.write(fd, buffer.baseAddress!.advanced(by: offset), bytes.count - offset)
                if n < 0 && errno == EINTR { continue }
                guard n > 0 else { throw Failure.invalid }
                offset += n
            }
        }
    }
    private enum Failure: Error { case invalid }
}
