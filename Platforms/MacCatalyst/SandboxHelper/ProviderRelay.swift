import Darwin
import Foundation
import Virtualization

// One-request diagnostic. Host credentials/URLs never cross this relay.
// stdout carries JSON events; stdin carries a bounded binary response frame.
final class ProviderRelay: NSObject, VZVirtioSocketListenerDelegate {
    private let listener = VZVirtioSocketListener()
    private var accepted = false
    private var requests = 0
    private let completion: (Result<Void, Error>) -> Void
    private let proxyMode: Bool
    private let multiple: Bool
    private let mux: HostInputMux?

    init(device: VZVirtioSocketDevice, proxyMode: Bool = false, multiple: Bool = false, mux: HostInputMux? = nil, completion: @escaping (Result<Void, Error>) -> Void) {
        self.completion = completion
        self.proxyMode = proxyMode
        self.multiple = multiple
        self.mux = mux
        super.init()
        listener.delegate = self
        device.setSocketListener(listener, forPort: proxyMode ? 4053 : 4052)
    }

    func listener(_ listener: VZVirtioSocketListener, shouldAcceptNewConnection connection: VZVirtioSocketConnection,
                  from socketDevice: VZVirtioSocketDevice) -> Bool {
        guard !accepted, requests < 100 else { return false }
        accepted = true
        requests += 1
        DispatchQueue.global().async {
            let result = Result { try Self.exchange(connection.fileDescriptor, proxyMode: self.proxyMode, multiple: self.multiple, mux: self.mux) }
            DispatchQueue.main.async {
                if self.multiple { self.accepted = false }
                connection.close()
                self.completion(result)
            }
        }
        return true
    }

    private static func exchange(_ fd: Int32, proxyMode: Bool, multiple: Bool, mux: HostInputMux?) throws {
        var timeout = timeval(tv_sec: 10, tv_usec: 0)
        var noSigPipe: Int32 = 1
        guard setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0,
              setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size)) == 0 else { throw failure() }
        let request = try readFrame(fd, maximum: 4 * 1024 * 1024)
        guard String(data: request, encoding: .utf8) != nil else { throw failure() }
        // Data is explicitly marked untrusted; Catalyst validates operation,
        // model and authority fields before invoking its bound broker callback.
        let reply: Data
        if let mux { reply = try mux.provider(request) }
        else {
            emit("provider-request", ["bodyBase64": request.base64EncodedString()])
            reply = try readFrame(STDIN_FILENO, maximum: 1024 * 1024)
        }
        guard String(data: reply, encoding: .utf8) != nil else { throw failure() }
        try writeFrame(fd, reply)
        if !proxyMode {
            guard try readFrame(fd, maximum: 64) == Data("provider-verified".utf8) else { throw failure() }
            var byte: UInt8 = 0
            guard Darwin.read(fd, &byte, 1) == 0 else { throw failure() }
        }
        var byte: UInt8 = 0
        if multiple {
            // VZ closes the reply side when its connection object is closed.
            // Do not wait for guest close: the guest proxy waits for reply EOF.
            // One bounded frame is handled; any trailing guest bytes are never
            // parsed as another request on this connection.
            return
        }
        // Parent must close its response channel after the single response.
        var ready = pollfd(fd: STDIN_FILENO, events: Int16(POLLIN), revents: 0)
        guard poll(&ready, 1, 10000) > 0, Darwin.read(STDIN_FILENO, &byte, 1) == 0 else { throw failure() }
    }

    private static func readFrame(_ fd: Int32, maximum: Int) throws -> Data {
        let header = try readExactly(fd, count: 4)
        let count = header.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
        guard count > 0, count <= maximum else { throw failure() }
        return try readExactly(fd, count: Int(count))
    }

    private static func readExactly(_ fd: Int32, count: Int) throws -> Data {
        var result = Data(count: count)
        try result.withUnsafeMutableBytes { buffer in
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
        return result
    }

    private static func writeFrame(_ fd: Int32, _ data: Data) throws {
        let count = UInt32(data.count)
        let frame = Data([UInt8(count & 255), UInt8((count >> 8) & 255), UInt8((count >> 16) & 255), UInt8(count >> 24)]) + data
        try frame.withUnsafeBytes { buffer in
            var offset = 0
            while offset < buffer.count {
                let written = Darwin.write(fd, buffer.baseAddress!.advanced(by: offset), buffer.count - offset)
                if written < 0 && errno == EINTR { continue }
                guard written > 0 else { throw failure() }
                offset += written
            }
        }
    }
    private static func failure(line: Int = #line) -> NSError { NSError(domain: "CodeBadger.ProviderRelay", code: line) }
}
