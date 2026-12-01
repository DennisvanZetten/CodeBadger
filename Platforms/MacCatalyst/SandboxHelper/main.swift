import CryptoKit
import Darwin
import Foundation
import Virtualization

// This executable is native macOS, not Catalyst. It owns a no-network VM;
// the Catalyst process will own approvals and HTTPS. No shared folders,
// repository paths, network devices or provider credentials are accepted here.
// Only boot and vsock diagnostics are implemented. Session execution stays disabled.

let eventLock = NSLock()
// Only an explicitly marked local probe bundle may boot with no arguments.
// Production/ordinary diagnostic bundles continue to refuse no-argument starts.
let launchServicesFixture = Bundle.main.object(forInfoDictionaryKey: "CodeBadgerLaunchServicesFixture") as? String
let launchServicesBoot = (CommandLine.arguments.count == 2 && CommandLine.arguments[1] == "--launchservices-boot-check") ||
    (CommandLine.arguments.count == 1 && launchServicesFixture != nil)
var launchServicesEvents = Data()
func emit(_ event: String, _ fields: [String: Any] = [:]) {
    eventLock.lock()
    defer { eventLock.unlock() }
    var payload = fields
    payload["event"] = event
    if let data = try? JSONSerialization.data(withJSONObject: payload, options: [.sortedKeys]) {
        if launchServicesBoot { NSLog("CODEBADGER_LS_BOOT %@", String(decoding: data, as: UTF8.self)) }
        if launchServicesBoot, let fixture = launchServicesFixture, fixture.count == 32,
           fixture.allSatisfy({ $0.isHexDigit }),
           let cache = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask).first {
            // Fixed boot events only, in the helper's own container. External
            // harness evidence, NOT authenticated parent/guest session IPC.
            launchServicesEvents.append(data + Data([10]))
            if launchServicesEvents.count <= 16384 {
                try? launchServicesEvents.write(to: cache.appendingPathComponent("codebadger-ls-" + fixture + ".jsonl"), options: [.atomic])
            }
        }
        FileHandle.standardOutput.write(data + Data([10]))
    }
}

struct GuestManifest: Decodable {
    let schema: Int
    let architecture: String
    let kernelSha256: String
    let initramfsSha256: String
    let vsockCheck: Bool?
    let workspaceCheck: Bool?
    let providerCheck: Bool?
    let runtimeCheck: Bool?
    let sdkCheck: Bool?
    let sdkProviderCheck: Bool?
    let sdkWorkspaceCheck: Bool?
    let sdkSessionCheck: Bool?
    let sdkControlCheck: Bool?
    let sdkInteractiveCheck: Bool?
    let sdkMuxCheck: Bool?
}

enum HelperError: Error { case invalidArguments, invalidGuest, bootTimedOut }

@_silgen_name("codebadger_verify_isolation")
func verifyProcessIsolation() -> Int32

final class BootCheck: NSObject, VZVirtualMachineDelegate {
    private var vm: VZVirtualMachine!
    private let input = Pipe()
    private let output = Pipe()
    private var tail = Data()
    private var stopping = false
    private var vsock: VsockCheck?
    private var workspace: WorkspaceTransfer?
    private var provider: ProviderRelay?
    private var termination: DispatchSourceSignal?
    private var review: ReviewCheck?
    private var control: ControlRelay?
    private let checkingControl = CommandLine.arguments.last == "--sdk-control-check"
    private let checkingInteractive = ["--sdk-interactive-check", "--sdk-mux-check"].contains(CommandLine.arguments.last ?? "")
    private let checkingMux = CommandLine.arguments.last == "--sdk-mux-check"
    private var mux: HostInputMux?
    private var controlClosed = false
    private var reviewData: ReviewSpool?
    private var workspaceImported = false
    private let checkingSdkWorkspace = CommandLine.arguments.last == "--sdk-workspace-check"
    private let checkingSdkSession = CommandLine.arguments.last == "--sdk-session-check"
    private let checkingProvider = CommandLine.arguments.last == "--provider-check"
    private let checkingRuntime = CommandLine.arguments.last == "--runtime-check"
    private let checkingSdk = CommandLine.arguments.last == "--sdk-check"
    private let checkingSdkProvider = CommandLine.arguments.last == "--sdk-provider-check"
    private var providerRelayed = false
    private var sdkGenerated = false
    private let checkingWorkspace = CommandLine.arguments.last == "--workspace-check"
    private let checkingVsock = CommandLine.arguments.last == "--vsock-check"
    private let marker = "CB_BOOT_" + UUID().uuidString.replacingOccurrences(of: "-", with: "")

    func start() throws {
        guard verifyProcessIsolation() == 1 else { throw HelperError.invalidGuest }
        emit("isolation-verified", ["hostFilesDenied": true, "networkDenied": true])
        guard VZVirtualMachine.isSupported,
              let resources = Bundle.main.resourceURL else { throw HelperError.invalidGuest }
        let guest = resources.appendingPathComponent("guest", isDirectory: true)
        let manifest = try JSONDecoder().decode(GuestManifest.self,
            from: Data(contentsOf: guest.appendingPathComponent("manifest.json")))
        #if arch(arm64)
        let architecture = "aarch64"
        #else
        let architecture = "x86_64"
        #endif
        guard manifest.schema == 1, manifest.architecture == architecture else { throw HelperError.invalidGuest }
        guard !checkingVsock || manifest.vsockCheck == true else { throw HelperError.invalidGuest }
        guard !checkingWorkspace || manifest.workspaceCheck == true else { throw HelperError.invalidGuest }
        guard !checkingProvider || manifest.providerCheck == true else { throw HelperError.invalidGuest }
        guard !checkingRuntime || manifest.runtimeCheck == true else { throw HelperError.invalidGuest }
        guard !checkingSdk || manifest.sdkCheck == true else { throw HelperError.invalidGuest }
        guard !checkingSdkProvider || manifest.sdkProviderCheck == true else { throw HelperError.invalidGuest }
        guard !checkingSdkWorkspace || manifest.sdkWorkspaceCheck == true else { throw HelperError.invalidGuest }
        guard !checkingSdkSession || manifest.sdkSessionCheck == true else { throw HelperError.invalidGuest }
        guard !checkingControl || manifest.sdkControlCheck == true else { throw HelperError.invalidGuest }
        guard !checkingInteractive || manifest.sdkInteractiveCheck == true else { throw HelperError.invalidGuest }
        guard !checkingMux || manifest.sdkMuxCheck == true else { throw HelperError.invalidGuest }
        let kernel = guest.appendingPathComponent("Image")
        let initramfs = guest.appendingPathComponent("initramfs")
        // These are immutable resources covered by the helper bundle signature.
        // A later downloadable image needs a separately authenticated manifest.
        try verify(kernel, manifest.kernelSha256, maximumBytes: 128 * 1024 * 1024)
        try verify(initramfs, manifest.initramfsSha256, maximumBytes: checkingRuntime || checkingSdk || checkingSdkProvider || checkingSdkWorkspace || checkingSdkSession || checkingControl || checkingInteractive ? 512 * 1024 * 1024 : 128 * 1024 * 1024)
        let config = VZVirtualMachineConfiguration()
        config.cpuCount = 2
        config.memorySize = checkingRuntime || checkingSdk || checkingSdkProvider || checkingSdkWorkspace || checkingSdkSession || checkingControl || checkingInteractive ? 2 * 1024 * 1024 * 1024 : 1024 * 1024 * 1024
        config.platform = VZGenericPlatformConfiguration()
        let loader = VZLinuxBootLoader(kernelURL: kernel)
        loader.initialRamdiskURL = initramfs
        loader.commandLine = checkingVsock ? "console=hvc0 rdinit=/codebadger/init" : "console=hvc0 rdinit=/bin/sh"
        if checkingWorkspace { loader.commandLine = "console=hvc0 rdinit=/codebadger/workspace-init" }
        if checkingProvider { loader.commandLine = "console=hvc0 rdinit=/codebadger/provider-init" }
        if checkingRuntime { loader.commandLine = "console=hvc0 rdinit=/codebadger/runtime-init" }
        if checkingSdk { loader.commandLine = "console=hvc0 rdinit=/codebadger/sdk-init" }
        if checkingSdkProvider { loader.commandLine = "console=hvc0 rdinit=/codebadger/sdk-provider-init" }
        if checkingSdkWorkspace { loader.commandLine = "console=hvc0 rdinit=/codebadger/sdk-workspace-init" }
        if checkingSdkSession { loader.commandLine = "console=hvc0 rdinit=/codebadger/sdk-session-init" }
        if checkingControl { loader.commandLine = "console=hvc0 rdinit=/codebadger/sdk-control-init" }
        if checkingInteractive { loader.commandLine = "console=hvc0 rdinit=/codebadger/sdk-interactive-init" }
        if checkingMux { loader.commandLine = "console=hvc0 rdinit=/codebadger/sdk-mux-init" }
        config.bootLoader = loader
        config.networkDevices = []
        config.directorySharingDevices = []
        config.storageDevices = []
        config.socketDevices = [VZVirtioSocketDeviceConfiguration()]
        let serial = VZVirtioConsoleDeviceSerialPortConfiguration()
        serial.attachment = VZFileHandleSerialPortAttachment(
            fileHandleForReading: input.fileHandleForReading,
            fileHandleForWriting: output.fileHandleForWriting)
        config.serialPorts = [serial]
        try config.validate()
        emit("configuration-valid", ["networkDevices": 0, "sharedDirectories": 0, "socketDevices": 1])
        vm = VZVirtualMachine(configuration: config)
        vm.delegate = self
        signal(SIGTERM, SIG_IGN)
        let termination = DispatchSource.makeSignalSource(signal: SIGTERM, queue: .main)
        termination.setEventHandler { self.stop(exitCode: 2) }
        termination.resume()
        self.termination = termination
        if checkingMux { mux = HostInputMux() }
        if checkingControl || checkingInteractive {
            guard let device = vm.socketDevices.first as? VZVirtioSocketDevice else { throw HelperError.invalidGuest }
            control = ControlRelay(device: device, mux: mux) { result in
                switch result {
                case .success:
                    if self.checkingInteractive { self.controlClosed = true; self.finishWorkspaceReview() }
                    else { emit("control-verified"); self.stop() }
                case .failure(let error): self.fail(error)
                }
            }
        }
        if checkingProvider || checkingSdkProvider || checkingSdkSession || checkingMux {
            guard let device = vm.socketDevices.first as? VZVirtioSocketDevice else { throw HelperError.invalidGuest }
            provider = ProviderRelay(device: device, proxyMode: checkingSdkProvider || checkingSdkSession || checkingMux, multiple: checkingSdkSession || checkingMux, mux: mux) { result in
                switch result {
                case .success:
                    if self.checkingMux { self.providerRelayed = true; self.finishWorkspaceReview() }
                    else if self.checkingSdkSession {
                        self.providerRelayed = true
                        self.finishWorkspaceReview()
                    } else if self.checkingSdkProvider {
                        self.providerRelayed = true
                        self.finishSdkProvider()
                    } else { emit("provider-verified"); self.stop() }
                case .failure(let error): self.fail(error)
                }
            }
        }
        if checkingWorkspace || checkingSdkWorkspace || checkingSdkSession || checkingInteractive {
            guard let device = vm.socketDevices.first as? VZVirtioSocketDevice else { throw HelperError.invalidGuest }
            workspace = WorkspaceTransfer(device: device, retainInput: checkingSdkSession || checkingInteractive) { result in
                switch result {
                case .success:
                    if self.checkingMux { self.mux?.start() }
                    if self.checkingSdkWorkspace || self.checkingSdkSession || self.checkingInteractive { self.workspaceImported = true; self.finishWorkspaceReview() }
                    else { emit("workspace-verified"); self.stop() }
                case .failure(let error): self.fail(error)
                }
            }
        }
        if checkingSdkWorkspace || checkingSdkSession || checkingInteractive {
            guard let device = vm.socketDevices.first as? VZVirtioSocketDevice else { throw HelperError.invalidGuest }
            review = ReviewCheck(device: device) { result in
                switch result {
                case .success(let data): self.reviewData = data; self.finishWorkspaceReview()
                case .failure(let error): self.fail(error)
                }
            }
        }
        if checkingVsock || checkingRuntime {
            guard let device = vm.socketDevices.first as? VZVirtioSocketDevice else { throw HelperError.invalidGuest }
            vsock = VsockCheck(device: device, expected: checkingRuntime ? "codebadger-runtime-check-2.4.2" : "codebadger-vsock-check-v1") { result in
                switch result {
                case .success:
                    emit(self.checkingRuntime ? "runtime-verified" : "vsock-verified")
                    self.stop()
                case .failure(let error): self.fail(error)
                }
            }
        }
        // Drain before start; otherwise a full serial pipe can stall the guest.
        output.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let bytes = handle.availableData
            if bytes.isEmpty { handle.readabilityHandler = nil }
            DispatchQueue.main.async { self?.receive(bytes) }
        }
        vm.start { result in
            switch result {
            case .success: emit("vm-started")
            case .failure(let error): self.fail(error)
            }
        }
        for second in 1...25 {
            DispatchQueue.main.asyncAfter(deadline: .now() + Double(second)) {
                if !self.stopping && !self.checkingVsock && !self.checkingWorkspace && !self.checkingProvider && !self.checkingRuntime && !self.checkingSdk && !self.checkingSdkProvider && !self.checkingSdkWorkspace && !self.checkingSdkSession && !self.checkingControl && !self.checkingInteractive {
                    self.input.fileHandleForWriting.write(Data("echo \(self.marker)\n".utf8))
                }
            }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + (checkingSdk || checkingSdkProvider || checkingSdkWorkspace || checkingSdkSession || checkingControl || checkingInteractive ? 60 : 30)) {
            if !self.stopping { self.fail(HelperError.bootTimedOut) }
        }
    }

    private func verify(_ url: URL, _ expected: String, maximumBytes: Int) throws {
        let values = try url.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey])
        guard values.isRegularFile == true, values.isSymbolicLink != true,
              let size = values.fileSize, size > 0, size <= maximumBytes else { throw HelperError.invalidGuest }
        let data = try Data(contentsOf: url, options: .mappedIfSafe)
        let actual = SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
        guard actual == expected else { throw HelperError.invalidGuest }
    }

    private func receive(_ bytes: Data) {
        if stopping { return }
        tail.append(bytes)
        if tail.count > 32768 { tail.removeFirst(tail.count - 32768) }
        if (checkingSdkWorkspace || checkingSdkSession) && tail.range(of: Data("\nCB_SDK_GENERATION_OK\r\n".utf8)) != nil {
            sdkGenerated = true
            finishWorkspaceReview()
            return
        }
        if checkingSdkProvider && tail.range(of: Data("\nCB_SDK_GENERATION_OK\r\n".utf8)) != nil {
            sdkGenerated = true
            finishSdkProvider()
            return
        }
        if checkingSdk && tail.range(of: Data("\nCB_SDK_GENERATION_OK\r\n".utf8)) != nil {
            emit("sdk-verified")
            stop()
            return
        }
        // Require a separate output line; seeing the echoed command is not proof.
        if !checkingVsock && !checkingWorkspace && !checkingProvider && !checkingRuntime && !checkingSdk && !checkingSdkProvider && !checkingSdkWorkspace && !checkingSdkSession && !checkingControl && !checkingInteractive && (tail.range(of: Data("\n\(marker)\r\n".utf8)) != nil ||
           tail.range(of: Data("\n\(marker)\n".utf8)) != nil) {
            emit("guest-booted")
            stop()
        }
    }

    private func finishSdkProvider() {
        if !stopping && providerRelayed && sdkGenerated {
            emit("sdk-provider-verified")
            stop()
        }
    }

    private func finishWorkspaceReview() {
        if checkingInteractive {
            if !stopping && workspaceImported && controlClosed && reviewData != nil && (!checkingMux || providerRelayed) { stop() }
            return
        }
        if !stopping && workspaceImported && sdkGenerated && reviewData != nil && (!checkingSdkSession || providerRelayed) { stop() }
    }

    private func stop(exitCode: Int32 = 0) {
        if stopping { return }
        stopping = true
        vm.stop { error in
            if let error {
                let ns = error as NSError
                emit("failed", ["domain": ns.domain, "code": ns.code])
                exit(2)
            }
            else {
                emit("vm-stopped")
                // Only publish review after VM termination. The host still
                // validates manifest order, bounds and contents before review.
                if exitCode == 0, self.checkingSdkWorkspace || self.checkingSdkSession || self.checkingInteractive, let data = self.reviewData {
                    do { try data.publish(chunked: self.checkingInteractive) }
                    catch {
                        emit("failed", ["domain": "CodeBadger.ReviewPublish", "code": 1])
                        exit(2)
                    }
                    self.reviewData = nil
                }
                exit(exitCode)
            }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 10) {
            emit("failed", ["domain": "CodeBadger.StopTimeout", "code": 1])
            exit(2)
        }
    }

    private func fail(_ error: Error) {
        if stopping { return }
        let ns = error as NSError
        // Do not forward guest-controlled console bytes or paths through logs.
        emit("failed", ["domain": ns.domain, "code": ns.code])
        if vm != nil { stop(exitCode: 2) }
        else { exit(2) }
    }

    func virtualMachine(_ virtualMachine: VZVirtualMachine, didStopWithError error: Error) { fail(error) }
}

guard launchServicesBoot || (CommandLine.arguments.count == 2 && ["--boot-check", "--vsock-check", "--workspace-check", "--provider-check", "--runtime-check", "--sdk-check", "--sdk-provider-check", "--sdk-workspace-check", "--sdk-session-check", "--sdk-control-check", "--sdk-interactive-check", "--sdk-mux-check"].contains(CommandLine.arguments[1])) else {
    emit("failed", ["reason": "Only boot/vsock diagnostics are implemented; sandbox sessions are disabled."])
    exit(2)
}
let bootCheck = BootCheck()
do { try bootCheck.start() }
catch {
    let ns = error as NSError
    emit("failed", ["domain": ns.domain, "code": ns.code])
    exit(2)
}
dispatchMain()
