#if MAC_SANDBOX_XPC_PROBE
using System.Runtime.InteropServices;
using Foundation;

namespace CodeBadger;

internal static class MacSandboxXpcDiagnostic
{
    [DllImport("__Internal")]
    private static extern int codebadger_xpc_probe(string bundle, int mode, out int servicePid);

    internal static void Run()
    {
        string bundle = Path.Combine(NSBundle.MainBundle.BundlePath, "Contents", "XPCServices", "CodeBadgerXpcProbe.xpc");
        bool exitProbe = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-exit-check");
        bool supervisor = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-check");
        bool worker = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-check");
        bool workerDisconnect = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-disconnect-check");
        bool lifecycle = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-lifecycle-check");
        foreach (int mode in lifecycle ? new[] { 11 } : workerDisconnect ? new[] { 10 } : worker ? new[] { 9 } : supervisor ? new[] { 8 } : exitProbe ? new[] { 7 } : new[] { 0, 1, 4, 2, 5, 6, 3 })
        {
            int result = codebadger_xpc_probe(bundle, mode, out int pid);
            Console.WriteLine($"MAC_SANDBOX_XPC_PROBE mode={mode} result={result} pid={pid}");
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
        Console.WriteLine(lifecycle ? "MAC_SANDBOX_WORKER_LIFECYCLE_PASS" : workerDisconnect ? "MAC_SANDBOX_WORKER_DISCONNECT_NOT_EXIT" : worker ? "MAC_SANDBOX_WORKER_KERNEL_EXIT_OBSERVED" : supervisor ? "MAC_SANDBOX_SUPERVISOR_EXIT_OBSERVED" : "MAC_SANDBOX_XPC_CHECK_PASS_NOT_VM_OR_TERMINATION_PROOF");
    }
}
#endif
