import CryptoKit
import Foundation
import Virtualization

// XPC-worker-owned fixed boot runtime. No repository/credentials, networking,
// directory shares or host disks. Only bundled, checksum-checked resources.
private final class WorkerVm: NSObject, VZVirtualMachineDelegate {
    private var vm: VZVirtualMachine?
    private let input = Pipe()
    private let output = Pipe()
    private var ready: ((Int32) -> Void)?
    private var stopping = false
    private var stopRequested = false
    private var vsock: VsockCheck?
    private var workspace: WorkspaceTransfer?

    func start(snapshot: Int32 = -1, _ completion: @escaping (Int32) -> Void) {
        guard vm == nil, ready == nil, !stopping else { completion(1); return }
        ready = completion
        do {
            guard VZVirtualMachine.isSupported, let root = Bundle.main.resourceURL else { throw Failure.invalid }
            let guest = root.appendingPathComponent("guest")
            let manifestBytes = try Data(contentsOf: guest.appendingPathComponent("manifest.json"))
            guard manifestBytes.count <= 16384,
                  let manifest = try JSONSerialization.jsonObject(with: manifestBytes) as? [String: Any],
                  manifest["architecture"] as? String == "aarch64",
                  manifest["schema"] as? Int == 1,
                  manifest["vsockCheck"] as? Bool == true else { throw Failure.invalid }
            if snapshot >= 0 && manifest["workspaceCheck"] as? Bool != true { throw Failure.invalid }
            let kernel = guest.appendingPathComponent("Image")
            let ramdisk = guest.appendingPathComponent("initramfs")
            for (url, key, cap) in [(kernel, "kernelSha256", 128 * 1024 * 1024), (ramdisk, "initramfsSha256", 512 * 1024 * 1024)] {
                let attributes = try url.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey])
                guard attributes.isRegularFile == true, attributes.isSymbolicLink != true,
                      let size = attributes.fileSize, size > 0, size <= cap,
                      let expected = manifest[key] as? String else { throw Failure.invalid }
                let bytes = try Data(contentsOf: url, options: .mappedIfSafe)
                guard SHA256.hash(data: bytes).map({ String(format: "%02x", $0) }).joined() == expected else { throw Failure.invalid }
            }
            let configuration = VZVirtualMachineConfiguration()
            configuration.platform = VZGenericPlatformConfiguration()
            configuration.cpuCount = 2
            configuration.memorySize = 1024 * 1024 * 1024
            let loader = VZLinuxBootLoader(kernelURL: kernel)
            loader.initialRamdiskURL = ramdisk
            loader.commandLine = snapshot >= 0 ? "console=hvc0 rdinit=/codebadger/workspace-init" : "console=hvc0 rdinit=/codebadger/init"
            configuration.bootLoader = loader
            configuration.networkDevices = []
            configuration.directorySharingDevices = []
            configuration.storageDevices = []
            configuration.socketDevices = [VZVirtioSocketDeviceConfiguration()]
            let serial = VZVirtioConsoleDeviceSerialPortConfiguration()
            serial.attachment = VZFileHandleSerialPortAttachment(fileHandleForReading: input.fileHandleForReading,
                                                               fileHandleForWriting: output.fileHandleForWriting)
            configuration.serialPorts = [serial]
            try configuration.validate()
            let machine = VZVirtualMachine(configuration: configuration)
            machine.delegate = self
            vm = machine
            guard let device = machine.socketDevices.first as? VZVirtioSocketDevice else { throw Failure.invalid }
            let imported: (Result<Void, Error>) -> Void = { result in
                switch result {
                case .success: self.finishReady(0)
                case .failure: self.finishReady(6); self.stopAndExit()
                }
            }
            if snapshot >= 0 {
                workspace = WorkspaceTransfer(device: device, inputFd: snapshot, completion: imported)
            } else { vsock = VsockCheck(device: device, completion: imported) }
            output.fileHandleForReading.readabilityHandler = { handle in
                let bytes = handle.availableData
                if bytes.isEmpty { handle.readabilityHandler = nil }
            }
            machine.start { result in
                switch result {
                case .success:
                    if self.stopRequested { self.stopAndExit(); return }
                    // Ready requires the bounded guest vsock handshake.
                case .failure: self.finishReady(2); exit(2)
                }
            }
            DispatchQueue.main.asyncAfter(deadline: .now() + 30) {
                if self.ready != nil { self.finishReady(3); self.stopAndExit() }
            }
        } catch { finishReady(4); exit(2) }
    }

    private func finishReady(_ result: Int32) {
        let callback = ready
        ready = nil
        callback?(result)
    }

    func stopAndExit() {
        if stopping {
            if vm?.state == .stopped { exit(0) }
            return;
        }
        stopRequested = true
        guard let machine = vm else { exit(2) }
        // Starting cannot yet stop: completion observes stopRequested.
        if machine.state == .starting { return }
        stopping = true
        finishReady(5)
        output.fileHandleForReading.readabilityHandler = nil
        machine.stop { error in exit(error == nil ? 0 : 2) }
        DispatchQueue.main.asyncAfter(deadline: .now() + 10) { exit(2) }
    }

    func prepareStop(_ completion: @escaping (Int32) -> Void) {
        guard !stopping, let machine = vm, machine.state == .running else { completion(1); return }
        stopping = true
        output.fileHandleForReading.readabilityHandler = nil
        machine.stop { error in completion(error == nil ? 0 : 2) }
        DispatchQueue.main.asyncAfter(deadline: .now() + 10) { exit(2) }
    }

    func virtualMachine(_ virtualMachine: VZVirtualMachine, didStopWithError error: Error) { exit(2) }
    func guestDidStop(_ virtualMachine: VZVirtualMachine) { exit(2) }
    private enum Failure: Error { case invalid }
}

private let workerVm = WorkerVm()

@_cdecl("codebadger_worker_vm_start")
func workerVmStart(_ callback: @escaping @convention(c) (Int32, UnsafeMutableRawPointer?) -> Void,
                   _ context: UnsafeMutableRawPointer?) {
    DispatchQueue.main.async { workerVm.start { callback($0, context) } }
}

@_cdecl("codebadger_worker_workspace_start")
func workerWorkspaceStart(_ snapshot: Int32, _ callback: @escaping @convention(c) (Int32, UnsafeMutableRawPointer?) -> Void,
                          _ context: UnsafeMutableRawPointer?) {
    DispatchQueue.main.async { workerVm.start(snapshot: snapshot) { callback($0, context) } }
}

@_cdecl("codebadger_worker_vm_stop")
func workerVmStop() { DispatchQueue.main.async { workerVm.stopAndExit() } }

@_cdecl("codebadger_worker_vm_prepare_stop")
func workerVmPrepareStop(_ callback: @escaping @convention(c) (Int32, UnsafeMutableRawPointer?) -> Void,
                        _ context: UnsafeMutableRawPointer?) {
    DispatchQueue.main.async { workerVm.prepareStop { callback($0, context) } }
}
