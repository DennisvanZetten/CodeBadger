#if MAC_SANDBOX_XPC_PROBE
using System.Runtime.InteropServices;
using Foundation;

namespace CodeBadger;

internal static class MacSandboxXpcDiagnostic
{
    [DllImport("__Internal")]
    private static extern int codebadger_xpc_probe(string bundle, int mode, int snapshotFd, int reviewFd, int providerFd, out int servicePid);

    internal static void Run()
    {
        string bundle = Path.Combine(NSBundle.MainBundle.BundlePath, "Contents", "XPCServices", "CodeBadgerXpcProbe.xpc");
        bool exitProbe = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-exit-check");
        bool supervisor = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-check");
        bool worker = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-check");
        bool workerDisconnect = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-disconnect-check");
        bool lifecycle = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-lifecycle-check");
        bool crash = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-crash-check");
        bool vm = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-vm-check");
        bool vmEof = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-vm-eof-check");
        bool cancelProvider = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-provider-cancel-check");
        bool providing = cancelProvider || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-provider-check");
        bool review = providing || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-review-check");
        bool workspace = review || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-workspace-check");
        FileStream? transfer = null;
        FileStream? reviewStream = null;
        Services.SandboxWorkspace.PreparedWorkspace? prepared = null;
        string? original = null;
        if (workspace)
        {
            string parent = Path.GetFullPath(FileSystem.CacheDirectory);
            string root = Path.Combine(parent, "xpc-workspace-" + Guid.NewGuid().ToString("N"));
            string source = Path.Combine(root, "source"), copies = Path.Combine(root, "copies");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(copies);
            File.SetUnixFileMode(copies, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            original = Path.Combine(source, "selected.txt");
            File.WriteAllText(original, "selected original\n");
            File.WriteAllText(Path.Combine(source, "unselected.txt"), "not transferred");
            var snapshot = Services.MacSandboxWorkspace.Create(source, copies, ["selected.txt"], new(1, 1));
            prepared = snapshot;
            transfer = Services.MacSandboxWorkspace.CreateReviewStagingStream(parent);
            Services.MacSandboxWorkspace.WriteTransferAsync(snapshot, transfer).GetAwaiter().GetResult();
            transfer.Flush(flushToDisk: true);
            transfer.Position = 0;
            if (review) reviewStream = Services.MacSandboxWorkspace.CreateReviewStagingStream(parent);
        }
        using var ownedTransfer = transfer;
        using var ownedReview = reviewStream;
        int interrupted = 0;
        var lifetime = new Services.MacSandboxSessionLifetime();
        Guid diagnosticRepository = Guid.NewGuid();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var protocol = cancelProvider ? new Services.MacSandboxProviderProtocol("fixture-model", async (_, token) =>
        {
            Interlocked.Increment(ref interrupted);
            pending.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new OperationCanceledException(token);
        }) : Services.MacSandboxHelperService.CreateEditingFixtureProvider();
        using var providerChannel = providing ? new MacSandboxProviderChannel(protocol) : null;
        foreach (int mode in providing ? new[] { 17 } : review ? new[] { 16 } : workspace ? new[] { 15 } : vmEof ? new[] { 14 } : vm ? new[] { 13 } : crash ? new[] { 12 } : lifecycle ? new[] { 11 } : workerDisconnect ? new[] { 10 } : worker ? new[] { 9 } : supervisor ? new[] { 8 } : exitProbe ? new[] { 7 } : new[] { 0, 1, 4, 2, 5, 6, 3 })
        {
            int result = -1, pid = 0;
            void Invoke() => result = codebadger_xpc_probe(bundle, mode, transfer is null ? -1 : checked((int)transfer.SafeFileHandle.DangerousGetHandle()),
                reviewStream is null ? -1 : checked((int)reviewStream.SafeFileHandle.DangerousGetHandle()), providerChannel?.WorkerDescriptor ?? -1, out pid);
            if (cancelProvider)
            {
                var running = lifetime.RunAsync(diagnosticRepository, token => Task.Run(() =>
                {
                    using var registration = token.Register(() => providerChannel!.Stop());
                    Invoke();
                    if (result != 55) throw new InvalidDataException("Canceled worker cleanup unconfirmed: " + result);
                    throw new OperationCanceledException(token);
                }));
                pending.Task.WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult();
                lifetime.StopAsync(diagnosticRepository).GetAwaiter().GetResult();
                try { running.GetAwaiter().GetResult(); throw new InvalidDataException("Canceled session succeeded."); }
                catch (OperationCanceledException) { }
                if (interrupted != 1 || lifetime.IsRunning(diagnosticRepository) || reviewStream!.Length != 0 ||
                    File.ReadAllText(original!) != "selected original\n") throw new InvalidDataException("Cancellation delivered review or changed source.");
            }
            else Invoke();
            if (providerChannel is not null)
            {
                providerChannel.Stop();
                providerChannel.Completion.GetAwaiter().GetResult();
                if (providerChannel.Requests < (cancelProvider ? 1 : 2)) throw new InvalidDataException("XPC provider flow did not execute host requests.");
            }
            Console.WriteLine($"MAC_SANDBOX_XPC_PROBE mode={mode} result={result} pid={pid}");
            if (cancelProvider) continue;
            if (mode == 12) throw new InvalidDataException("Supervisor lost; termination unconfirmed, starts remain blocked. XPC result=" + result);
            if (mode is 13 or 14 && result != 0) throw new InvalidDataException("XPC worker VM boot/stop/exit failed: " + result);
            if (mode == 15 && (result != 0 || File.ReadAllText(original!) != "selected original\n"))
                throw new InvalidDataException("XPC selected-only copy transfer/termination failed: " + result);
            if (mode is 16 or 17)
            {
                if (result != 0 || reviewStream!.Length > Services.MacSandboxReviewChunks.MaximumBytes)
                    throw new InvalidDataException("XPC SDK edit/review/termination failed: " + result);
                reviewStream.Position = 0;
                var changes = Services.MacSandboxWorkspace.ReadReviewAsync(prepared!, reviewStream).GetAwaiter().GetResult();
                if (changes.Count != 1 || changes[0].RelativePath != "selected.txt" ||
                    System.Text.Encoding.UTF8.GetString(changes[0].GetContent()) != "selected reviewed edit\n" ||
                    File.ReadAllText(original!) != "selected original\n")
                    throw new InvalidDataException("XPC SDK review changed original or failed content/manifest checks.");
                string privateRoot = Services.MacSandboxWorkspace.PrepareReviewDirectory(Path.GetDirectoryName(Path.GetDirectoryName(original!))!);
                Guid repository = Guid.NewGuid();
                var store = new Services.MacSandboxReviewStore(privateRoot);
                Guid id = store.Save(repository, Path.GetDirectoryName(original!)!, changes);
                if (store.Load(id, repository, Path.GetDirectoryName(original!)!).Count != 1)
                    throw new InvalidDataException("XPC completed review persistence failed.");
            }
            if (mode == 0 && result == 11)
                throw new InvalidDataException("XPC bootstrap blocked: service has no stable authenticated parent identity; no weaker fallback allowed.");
            if (mode == 7 && result != 0) throw new InvalidDataException("XPC process exit observation blocked: " + result);
            if (mode == 8 && result != 0) throw new InvalidDataException("Native supervisor blocked: " + result);
            if (mode == 9 && result != 0) throw new InvalidDataException("Native XPC worker supervision blocked: " + result);
            if (mode == 10 && result != 47) throw new InvalidDataException("Worker disconnect was incorrectly accepted as termination: " + result);
            if (mode == 11 && result != 0) throw new InvalidDataException("Worker lifecycle faults/cleanup failed: " + result);
            if ((mode is 0 or 3 && result != 0) || (mode is 1 or 4 && result != 10) || (mode is 2 or 5 or 6 && result is not (11 or 12)))
                throw new InvalidDataException("Synthetic XPC identity/protocol probe failed.");
        }
        Console.WriteLine(cancelProvider ? "MAC_SANDBOX_WORKER_PROVIDER_CANCEL_PASS" : providing ? "MAC_SANDBOX_WORKER_PROVIDER_PASS" : review ? "MAC_SANDBOX_WORKER_REVIEW_PASS" : workspace ? "MAC_SANDBOX_WORKER_WORKSPACE_PASS" : vmEof ? "MAC_SANDBOX_WORKER_VM_EOF_EXIT_PASS" : vm ? "MAC_SANDBOX_WORKER_VM_STOP_EXIT_PASS" : lifecycle ? "MAC_SANDBOX_WORKER_LIFECYCLE_PASS" : workerDisconnect ? "MAC_SANDBOX_WORKER_DISCONNECT_NOT_EXIT" : worker ? "MAC_SANDBOX_WORKER_KERNEL_EXIT_OBSERVED" : supervisor ? "MAC_SANDBOX_SUPERVISOR_EXIT_OBSERVED" : "MAC_SANDBOX_XPC_CHECK_PASS_NOT_VM_OR_TERMINATION_PROOF");
    }
}
#endif
