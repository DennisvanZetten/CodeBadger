import Darwin
import Foundation

// The only stdin reader after snapshot import. A bounded channel-tagged frame
// routes control (1) or a correlated provider response (2); no shared readers.
final class HostInputMux: @unchecked Sendable {
    private let condition = NSCondition()
    private var controls: [Data] = []
    private var response: Data?
    private var pending: UInt32?
    private var next: UInt32 = 0
    private var failure: Error?
    private var finished = false
    private var stopReceived = false

    func start() {
        DispatchQueue.global().async {
            do {
                for _ in 0..<1100 {
                    let header = try Self.read(9)
                    let lane = header[0]
                    let id = Self.number(header.subdata(in: 1..<5))
                    let length = Self.number(header.subdata(in: 5..<9))
                    guard (lane == 1 && id == 0 && length > 0 && length <= 65536) ||
                          (lane == 2 && id > 0 && length > 0 && length <= 1048576) else { throw Self.error() }
                    let data = try Self.read(Int(length))
                    var stopNow = false
                    self.condition.lock()
                    if lane == 1 {
                        if self.controls.count >= 8 || self.finished { self.condition.unlock(); throw Self.error() }
                        self.controls.append(data)
                        if let command = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                           command["operation"] as? String == "stop" { self.stopReceived = true; stopNow = true }
                    } else {
                        if self.pending != id || self.response != nil { self.condition.unlock(); throw Self.error() }
                        self.response = data
                    }
                    self.condition.broadcast()
                    self.condition.unlock()
                    if stopNow { return }
                }
                throw Self.error()
            } catch {
                self.condition.lock()
                self.failure = error
                self.condition.broadcast()
                self.condition.unlock()
            }
        }
    }

    func control() throws -> Data {
        condition.lock(); defer { condition.unlock() }
        let deadline = Date().addingTimeInterval(60)
        while controls.isEmpty && failure == nil {
            if !condition.wait(until: deadline) { throw Self.error() }
        }
        if let failure { throw failure }
        return controls.removeFirst()
    }

    func provider(_ request: Data) throws -> Data {
        condition.lock()
        guard pending == nil, next < 100, !finished else { condition.unlock(); throw Self.error() }
        next += 1
        let id = next
        pending = id
        condition.unlock()
        emit("provider-request", ["requestId": id, "bodyBase64": request.base64EncodedString()])
        condition.lock(); defer { pending = nil; response = nil; condition.unlock() }
        let deadline = Date().addingTimeInterval(60)
        while response == nil && failure == nil {
            if !condition.wait(until: deadline) { throw Self.error() }
        }
        if let failure { throw failure }
        return response!
    }

    func finish() throws {
        condition.lock(); defer { condition.unlock() }
        guard controls.isEmpty, pending == nil, stopReceived, failure == nil else { throw Self.error() }
        finished = true
    }

    private static func number(_ data: Data) -> UInt32 {
        data.enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * $1.offset) }
    }
    private static func read(_ count: Int) throws -> Data {
        var data = Data(count: count)
        try data.withUnsafeMutableBytes { bytes in
            var offset = 0
            while offset < count {
                var ready = pollfd(fd: STDIN_FILENO, events: Int16(POLLIN), revents: 0)
                var polled: Int32
                repeat { polled = poll(&ready, 1, 60000) } while polled < 0 && errno == EINTR
                guard polled > 0 else { throw error() }
                let n = Darwin.read(STDIN_FILENO, bytes.baseAddress!.advanced(by: offset), count - offset)
                if n < 0 && errno == EINTR { continue }
                guard n > 0 else { throw error() }
                offset += n
            }
        }
        return data
    }
    private static func error() -> NSError { NSError(domain: "CodeBadger.HostInputMux", code: 1) }
}
