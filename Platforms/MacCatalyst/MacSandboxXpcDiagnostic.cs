#if MAC_SANDBOX_XPC_PROBE
using System.Runtime.InteropServices;
using Foundation;
using Microsoft.Extensions.DependencyInjection;

namespace CodeBadger;

internal static class MacSandboxXpcDiagnostic
{
    [DllImport("__Internal")]
    private static extern int codebadger_xpc_probe(string bundle, int mode, int snapshotFd, int reviewFd, int providerFd, int controlFd, out int servicePid);

    internal static void Run()
    {
        if (NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-local-binding-check"))
        {
            string source = Path.Combine(Path.GetFullPath(FileSystem.CacheDirectory), "local-binding-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "selection.txt"), "local binding original");
            var service = IPlatformApplication.Current!.Services.GetRequiredService<Services.MacSandboxSessionService>();
            service.CheckLocalBindingAsync(source).GetAwaiter().GetResult();
            if (File.ReadAllText(Path.Combine(source, "selection.txt")) != "local binding original") throw new InvalidDataException("Local binding changed source.");
            Console.WriteLine("MAC_SANDBOX_LOCAL_BINDING_PASS");
            return;
        }
        if (NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-socket-check"))
        {
            string supervisorBundle = Path.Combine(NSBundle.MainBundle.BundlePath, "Contents", "XPCServices", "CodeBadgerXpcProbe.xpc");
            int result = codebadger_xpc_probe(supervisorBundle, 21, -1, -1, -1, -1, out int pid);
            Console.WriteLine($"MAC_SUPERVISOR_SOCKET result={result} pid={pid}");
            if (result != 0) throw new InvalidDataException("Supervisor socket kernel identity/exit test failed: " + result);
            Console.WriteLine("MAC_SUPERVISOR_SOCKET_EXIT_PASS");
            return;
        }
        if (NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-ui-service-check"))
        {
            RunUiServiceAsync().GetAwaiter().GetResult();
            return;
        }
        if (NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-endpoint-check"))
        {
            string supervisorBundle = Path.Combine(NSBundle.MainBundle.BundlePath, "Contents", "XPCServices", "CodeBadgerXpcProbe.xpc");
            int result = codebadger_xpc_probe(supervisorBundle, 20, -1, -1, -1, -1, out int pid);
            Console.WriteLine($"MAC_SUPERVISOR_ENDPOINT result={result} pid={pid}");
            if (result != 0) throw new InvalidDataException("Supervisor endpoint identity probe failed: " + result);
            Console.WriteLine("MAC_SUPERVISOR_ENDPOINT_PASS_NOT_EXIT");
            return;
        }
        if (NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-watch-check"))
        {
            string supervisorBundle = Path.Combine(NSBundle.MainBundle.BundlePath, "Contents", "XPCServices", "CodeBadgerXpcProbe.xpc");
            int result = codebadger_xpc_probe(supervisorBundle, 19, -1, -1, -1, -1, out int pid);
            Console.WriteLine($"MAC_SUPERVISOR_WATCH result={result} pid={pid}");
            if (result != 0) throw new InvalidDataException("Supervisor kernel watch capability transfer failed: " + result);
            Console.WriteLine("MAC_SUPERVISOR_WATCH_PASS");
            return;
        }
        if (NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-session-check") ||
            NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-session-cancel-check") ||
            NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-session-revoke-check"))
        {
            RunSessionAsync().GetAwaiter().GetResult();
            return;
        }
        string bundle = Path.Combine(NSBundle.MainBundle.BundlePath, "Contents", "XPCServices", "CodeBadgerXpcProbe.xpc");
        bool exitProbe = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-exit-check");
        bool supervisor = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-check");
        bool worker = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-check");
        bool workerDisconnect = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-disconnect-check");
        bool lifecycle = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-lifecycle-check");
        bool crash = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-crash-check");
        bool vm = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-vm-check");
        bool vmEof = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-vm-eof-check");
        bool editedRevocation = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-edited-revocation-check");
        bool revocation = editedRevocation || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-revocation-check");
        bool cancelProvider = revocation || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-provider-cancel-check");
        bool invalidControl = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-control-invalid-check");
        bool generalControl = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-general-control-check");
        bool generalRunner = generalControl && NSBundle.FromPath(Path.Combine(bundle, "Contents", "XPCServices", "CodeBadgerXpcWorker.xpc"))?
            .ObjectForInfoDictionary("CodeBadgerGeneralRunner") is NSNumber { BoolValue: true };
        string guestModel = generalRunner ? "host-selected-model" : "fixture-model";
        bool controlling = generalControl || invalidControl || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-control-check");
        bool providing = controlling || cancelProvider || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-provider-check");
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
            transfer = Services.MacSandboxWorkspace.CreateReadOnlyTransferAsync(parent, snapshot).GetAwaiter().GetResult();
            if (review) reviewStream = Services.MacSandboxWorkspace.CreateReviewStagingStream(parent);
        }
        using var ownedTransfer = transfer;
        using var ownedReview = reviewStream;
        int interrupted = 0;
        var lifetime = new Services.MacSandboxSessionLifetime();
        Guid diagnosticRepository = Guid.NewGuid();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.SandboxPermissionService? permissions = null;
        Services.SandboxNetworkBroker? broker = null;
        Guid permissionId = Guid.Empty;
        string permissionRoot = original is null ? string.Empty : Path.GetDirectoryName(original)!;
        string permissionFile = Path.Combine(permissionRoot, "diagnostic-permissions.json");
        if (revocation)
        {
            var services = IPlatformApplication.Current!.Services;
            permissions = new(services.GetRequiredService<Services.WindowsTerminalSessionService>(),
                services.GetRequiredService<Services.WindowsSandboxSessionService>(), lifetime, permissionFile);
            permissions.GrantAsync(diagnosticRepository, permissionRoot, new Uri("https://example.com")).GetAwaiter().GetResult();
            permissionId = permissions.GetAsync(diagnosticRepository, permissionRoot).GetAwaiter().GetResult().Single().Id;
            broker = new(permissions, Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.SandboxNetworkBroker>.Instance);
        }
        using var ownedBroker = broker;
        bool toolCompleted = false;
        int providerCalls = 0;
        var editingFixture = Services.MacSandboxHelperService.CreateEditingFixtureProvider();
        var protocol = cancelProvider ? new Services.MacSandboxProviderProtocol("fixture-model", async (body, token) =>
        {
            providerCalls++;
            if (editedRevocation)
            {
                using var request = System.Text.Json.JsonDocument.Parse(body);
                toolCompleted = request.RootElement.GetProperty("messages").EnumerateArray().Any(message =>
                    message.TryGetProperty("role", out var role) && role.GetString() == "tool" &&
                    message.TryGetProperty("content", out var content) && content.ValueKind == System.Text.Json.JsonValueKind.String &&
                    content.GetString() == "Edited selected.txt (1 replacement)");
                if (!toolCompleted)
                {
                    string response = await editingFixture.HandleAsync("{\"operation\":\"complete\",\"body\":" + body + "}", token);
                    using var parsed = System.Text.Json.JsonDocument.Parse(response);
                    return parsed.RootElement.GetProperty("response").GetRawText();
                }
            }
            Interlocked.Increment(ref interrupted);
            if (revocation)
            {
                try
                {
                    // Keep the actual broker pending in approval, with no HTTP
                    // connection/credentials. Revoking the private approved
                    // origin must cancel this repository's pending request.
                    return await broker!.GetAsync(diagnosticRepository, permissionRoot, new Uri("https://example.org"),
                        async (_, approvalToken) =>
                        {
                            pending.TrySetResult();
                            await Task.Delay(Timeout.InfiniteTimeSpan, approvalToken);
                            return false;
                        }, token);
                }
                catch (Services.SandboxBrokerException)
                {
                    // Broker cancels before lifetime stop: do not race callback
                    // failure with the process-termination barrier.
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    throw new OperationCanceledException(token);
                }
            }
            pending.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new OperationCanceledException(token);
        }) : Services.MacSandboxHelperService.CreateEditingFixtureProvider();
        if (generalRunner)
        {
            var fixture = Services.MacSandboxHelperService.CreateEditingFixtureProvider();
            protocol = new Services.MacSandboxProviderProtocol(guestModel, async (body, token) =>
            {
                // Key-free fixture adapter only; production protocol continues
                // to bind remote model/endpoint entirely on the host.
                var request = System.Text.Json.Nodes.JsonNode.Parse(body)!;
                request["model"] = "fixture-model";
                string response = await fixture.HandleAsync("{\"operation\":\"complete\",\"body\":" + request.ToJsonString() + "}", token);
                using var parsed = System.Text.Json.JsonDocument.Parse(response);
                return parsed.RootElement.GetProperty("response").GetRawText();
            });
        }
        using var providerChannel = providing ? new MacSandboxProviderChannel(protocol) : null;
        using var controlChannel = generalControl ? new MacSandboxControlChannel([
            "Review the selected copy and make the requested fixture edit.",
            "Summarize the updated selection without changing other files.",
            "Return a final confirmation for this host-selected prompt: αβ."],
            generalRunner ? guestModel : null)
            : controlling ? new MacSandboxControlChannel(invalidControl) : null;
        foreach (int mode in controlling ? new[] { 18 } : providing ? new[] { 17 } : review ? new[] { 16 } : workspace ? new[] { 15 } : vmEof ? new[] { 14 } : vm ? new[] { 13 } : crash ? new[] { 12 } : lifecycle ? new[] { 11 } : workerDisconnect ? new[] { 10 } : worker ? new[] { 9 } : supervisor ? new[] { 8 } : exitProbe ? new[] { 7 } : new[] { 0, 1, 4, 2, 5, 6, 3 })
        {
            int result = -1, pid = 0;
            void Invoke() => result = codebadger_xpc_probe(bundle, mode, transfer is null ? -1 : checked((int)transfer.SafeFileHandle.DangerousGetHandle()),
                reviewStream is null ? -1 : checked((int)reviewStream.SafeFileHandle.DangerousGetHandle()), providerChannel?.WorkerDescriptor ?? -1, controlChannel?.WorkerDescriptor ?? -1, out pid);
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
                if (revocation) permissions!.RevokeAsync(diagnosticRepository, permissionRoot, permissionId).GetAwaiter().GetResult();
                else lifetime.StopAsync(diagnosticRepository).GetAwaiter().GetResult();
                try { running.GetAwaiter().GetResult(); throw new InvalidDataException("Canceled session succeeded."); }
                catch (OperationCanceledException) { }
                if (interrupted != 1 || lifetime.IsRunning(diagnosticRepository) || reviewStream!.Length != 0 ||
                    File.ReadAllText(original!) != "selected original\n") throw new InvalidDataException("Cancellation delivered review or changed source.");
                if (revocation)
                {
                    var services = IPlatformApplication.Current!.Services;
                    var reloaded = new Services.SandboxPermissionService(services.GetRequiredService<Services.WindowsTerminalSessionService>(),
                        services.GetRequiredService<Services.WindowsSandboxSessionService>(), lifetime, permissionFile);
                    if (reloaded.GetAsync(diagnosticRepository, permissionRoot).GetAwaiter().GetResult().Single().RevokedAt is null ||
                        reloaded.IsAllowedAsync(diagnosticRepository, permissionRoot, new Uri("https://example.com")).GetAwaiter().GetResult())
                        throw new InvalidDataException("XPC revocation not persisted after confirmed workerexit.");
                    if (editedRevocation && (!toolCompleted || providerCalls < 2))
                        throw new InvalidDataException("Revocation did not follow successful guest edit.");
                    try
                    {
                        lifetime.RunAsync(diagnosticRepository, _ => throw new InvalidOperationException("Revoked start reached operation.")).GetAwaiter().GetResult();
                        throw new InvalidDataException("Revoked session restart accepted.");
                    }
                    catch (InvalidOperationException error) when (error.Message == "Mac sandbox is active or being revoked.") { }
                }
            }
            else Invoke();
            if (controlChannel is not null) controlChannel.Completion.GetAwaiter().GetResult();
            if (providerChannel is not null)
            {
                providerChannel.Stop();
                providerChannel.Completion.GetAwaiter().GetResult();
                if (!invalidControl && providerChannel.Requests < (cancelProvider ? 1 : 2)) throw new InvalidDataException("XPC provider flow did not execute host requests.");
            }
            Console.WriteLine($"MAC_SANDBOX_XPC_PROBE mode={mode} result={result} pid={pid}");
            if (invalidControl)
            {
                if (!controlChannel!.InvalidCommandRefused || result != 52 || reviewStream!.Length != 0 ||
                    File.ReadAllText(original!) != "selected original\n")
                    throw new InvalidDataException("Invalid control command was not refused without review.");
                continue;
            }
            if (cancelProvider) continue;
            if (mode == 12) throw new InvalidDataException("Supervisor lost; termination unconfirmed, starts remain blocked. XPC result=" + result);
            if (mode is 13 or 14 && result != 0) throw new InvalidDataException("XPC worker VM boot/stop/exit failed: " + result);
            if (mode == 15 && (result != 0 || File.ReadAllText(original!) != "selected original\n"))
                throw new InvalidDataException("XPC selected-only copy transfer/termination failed: " + result);
            if (mode is 16 or 17 or 18)
            {
                if (result != 0 || reviewStream!.Length > prepared!.Limits.TotalBytes + (long)prepared.Files.Count * 4 + 20)
                    throw new InvalidDataException("XPC SDK edit/review/termination failed: " + result);
                reviewStream.Position = 0;
                var changes = Services.MacSandboxWorkspace.ReadReviewAsync(prepared!, reviewStream, reviewStagingParent:
                    Path.GetDirectoryName(prepared!.Directory)!).GetAwaiter().GetResult();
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
        Console.WriteLine(generalControl ? "MAC_SANDBOX_XPC_GENERAL_CONTROL_PASS" : invalidControl ? "MAC_SANDBOX_XPC_CONTROL_INVALID_PASS" : controlling ? "MAC_SANDBOX_XPC_CONTROL_PASS" : editedRevocation ? "MAC_SANDBOX_XPC_EDITED_REVOCATION_PASS" : revocation ? "MAC_SANDBOX_XPC_REVOCATION_PASS" : cancelProvider ? "MAC_SANDBOX_WORKER_PROVIDER_CANCEL_PASS" : providing ? "MAC_SANDBOX_WORKER_PROVIDER_PASS" : review ? "MAC_SANDBOX_WORKER_REVIEW_PASS" : workspace ? "MAC_SANDBOX_WORKER_WORKSPACE_PASS" : vmEof ? "MAC_SANDBOX_WORKER_VM_EOF_EXIT_PASS" : vm ? "MAC_SANDBOX_WORKER_VM_STOP_EXIT_PASS" : lifecycle ? "MAC_SANDBOX_WORKER_LIFECYCLE_PASS" : workerDisconnect ? "MAC_SANDBOX_WORKER_DISCONNECT_NOT_EXIT" : worker ? "MAC_SANDBOX_WORKER_KERNEL_EXIT_OBSERVED" : supervisor ? "MAC_SANDBOX_SUPERVISOR_EXIT_OBSERVED" : "MAC_SANDBOX_XPC_CHECK_PASS_NOT_VM_OR_TERMINATION_PROOF");
    }

    private static async Task RunUiServiceAsync()
    {
        string root = Path.Combine(Path.GetFullPath(FileSystem.CacheDirectory), "ui-service-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(root, "selection.txt"), "original UI test fixture\n");
        File.WriteAllText(Path.Combine(root, "unselected.txt"), "not transferred");
        var service = IPlatformApplication.Current!.Services.GetRequiredService<Services.MacSandboxTestSessionService>();
        Guid id = Guid.NewGuid();
        try
        {
            await service.StartAsync(id, root, ["selection.txt"], new(1, 1));
            if (!service.IsRunning(id)) throw new InvalidDataException("UI session not registered.");
            string reply = await service.PromptAsync(id, "UI test prompt αβ");
            if (!reply.StartsWith("Synthetic reply:", StringComparison.Ordinal)) throw new InvalidDataException("UI synthetic reply missing.");
            await service.InterruptAsync(id);
            var review = await service.StopAndReviewAsync(id);
            if (review.Count != 0 || service.IsRunning(id) || service.IsFenced ||
                File.ReadAllText(Path.Combine(root, "selection.txt")) != "original UI test fixture\n")
                throw new InvalidDataException("UI no-edit stop/review failed.");
            Console.WriteLine("MAC_SANDBOX_UI_SERVICE_PASS");
        }
        finally { if (service.IsRunning(id)) await service.AbortAsync(id); }
    }

    private static async Task RunSessionAsync()
    {
        bool revoke = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-session-revoke-check");
        bool cancel = revoke || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-session-cancel-check");
        string cache = Path.GetFullPath(FileSystem.CacheDirectory);
        string source = Path.Combine(cache, "xpc-owned-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        File.SetUnixFileMode(source, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(source, "selected.txt"), "selected original\n");
        File.WriteAllText(Path.Combine(source, "unselected.txt"), "never transferred");
        var lifetime = new Services.MacSandboxSessionLifetime();
        var fixture = Services.MacSandboxHelperService.CreateEditingFixtureProvider();
        string model = "owned-session-model";
        var provider = new Services.MacSandboxProviderProtocol(model, async (body, token) =>
        {
            var request = System.Text.Json.Nodes.JsonNode.Parse(body)!;
            request["model"] = "fixture-model";
            string reply = await fixture.HandleAsync("{\"operation\":\"complete\",\"body\":" + request.ToJsonString() + "}", token);
            using var parsed = System.Text.Json.JsonDocument.Parse(reply);
            return parsed.RootElement.GetProperty("response").GetRawText();
        });
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid repository = Guid.NewGuid();
        Services.SandboxPermissionService? permissions = null;
        Guid permissionId = Guid.Empty;
        if (revoke)
        {
            var services = IPlatformApplication.Current!.Services;
            permissions = new(services.GetRequiredService<Services.WindowsTerminalSessionService>(),
                services.GetRequiredService<Services.WindowsSandboxSessionService>(), lifetime, Path.Combine(source, "permissions.json"));
            await permissions.GrantAsync(repository, source, new Uri("https://example.com"));
            permissionId = (await permissions.GetAsync(repository, source)).Single().Id;
        }
        using var broker = permissions is null ? null : new Services.SandboxNetworkBroker(permissions,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.SandboxNetworkBroker>.Instance);
        bool edited = false, approvalCanceled = false;
        int providerRequests = 0;
        if (cancel) provider = new Services.MacSandboxProviderProtocol(model, async (body, token) =>
        {
            providerRequests++;
            if (revoke)
            {
                using var document = System.Text.Json.JsonDocument.Parse(body);
                edited = document.RootElement.GetProperty("messages").EnumerateArray().Any(message =>
                    message.TryGetProperty("role", out var role) && role.GetString() == "tool" &&
                    message.TryGetProperty("content", out var content) && content.ValueKind == System.Text.Json.JsonValueKind.String &&
                    content.GetString() == "Edited selected.txt (1 replacement)");
                if (!edited)
                {
                    var request = System.Text.Json.Nodes.JsonNode.Parse(body)!;
                    request["model"] = "fixture-model";
                    string reply = await fixture.HandleAsync("{\"operation\":\"complete\",\"body\":" + request.ToJsonString() + "}", token);
                    using var parsed = System.Text.Json.JsonDocument.Parse(reply);
                    return parsed.RootElement.GetProperty("response").GetRawText();
                }
                try
                {
                    return await broker!.GetAsync(repository, source, new Uri("https://example.org"), async (_, approvalToken) =>
                    {
                        pending.TrySetResult();
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, approvalToken); }
                        catch (OperationCanceledException) { approvalCanceled = true; throw; }
                        return false;
                    }, token);
                }
                catch (Services.SandboxBrokerException)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    throw new OperationCanceledException(token);
                }
            }
            pending.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new OperationCanceledException(token);
        });
        await using var session = await MacSandboxXpcSession.StartAsync(repository, source, ["selected.txt"], new(1, 1), model, provider, lifetime);
        if (!lifetime.IsRunning(repository)) throw new InvalidDataException("Owned session missing lifetime registration.");
        if (cancel)
        {
            Task<string> turn = session.PromptAsync("Hold a host request until canceled.");
            try
            {
                await pending.Task.WaitAsync(TimeSpan.FromSeconds(30));
                if (revoke) await permissions!.RevokeAsync(repository, source, permissionId);
                else await lifetime.StopAsync(repository);
            }
            catch { session.Abort(); throw; }
            try { await turn; throw new InvalidDataException("Canceled turn succeeded."); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            try { await session.Completion; throw new InvalidDataException("Canceled session succeeded."); }
            catch (OperationCanceledException) { }
            if (!session.TerminationConfirmed || lifetime.IsRunning(repository) ||
                File.ReadAllText(Path.Combine(source, "selected.txt")) != "selected original\n")
                throw new InvalidDataException("Owned cancellation termination/source validation failed.");
            try { await session.StopAndReviewAsync(); throw new InvalidDataException("Aborted session returned review."); }
            catch (InvalidOperationException) { }
            if (revoke)
            {
                var services = IPlatformApplication.Current!.Services;
                var reloaded = new Services.SandboxPermissionService(services.GetRequiredService<Services.WindowsTerminalSessionService>(),
                    services.GetRequiredService<Services.WindowsSandboxSessionService>(), lifetime, Path.Combine(source, "permissions.json"));
                if (!edited || !approvalCanceled || providerRequests < 2 ||
                    (await reloaded.GetAsync(repository, source)).Single().RevokedAt is null ||
                    await reloaded.IsAllowedAsync(repository, source, new Uri("https://example.com")))
                    throw new InvalidDataException("Owned-session post-edit broker revocation was not persisted after cancellation/exit.");
                try
                {
                    await lifetime.RunAsync(repository, _ => throw new InvalidDataException("Revoked restart reached operation."));
                    throw new InvalidDataException("Revoked restart accepted.");
                }
                catch (InvalidOperationException error) when (error.Message == "Mac sandbox is active or being revoked.") { }
            }
            Console.WriteLine(revoke ? "MAC_SANDBOX_XPC_SESSION_REVOKE_PASS" : "MAC_SANDBOX_XPC_SESSION_CANCEL_PASS");
            return;
        }
        foreach (string prompt in new[] { "Edit the selected copy.", "Summarize this copied file: αβ." })
            if (await session.PromptAsync(prompt) != "guest synthetic reply") throw new InvalidDataException("Owned session reply mismatch.");
        await session.InterruptAsync();
        var changes = await session.StopAndReviewAsync();
        if (!session.TerminationConfirmed || lifetime.IsRunning(repository) || changes.Count != 1 ||
            System.Text.Encoding.UTF8.GetString(changes[0].GetContent()) != "selected reviewed edit\n" ||
            File.ReadAllText(Path.Combine(source, "selected.txt")) != "selected original\n")
            throw new InvalidDataException("Owned session review/termination/source validation failed.");
        var store = new Services.MacSandboxReviewStore(Services.MacSandboxWorkspace.PrepareReviewDirectory(cache));
        Guid reviewId = store.Save(repository, source, changes);
        foreach (var change in changes) change.Dispose();
        var recovered = store.Load(reviewId, repository, source);
        try
        {
            if (recovered.Count != 1 || System.Text.Encoding.UTF8.GetString(recovered[0].GetContent()) != "selected reviewed edit\n")
                throw new InvalidDataException("Owned session review reload failed.");
        }
        finally { foreach (var change in recovered) change.Dispose(); }
        Console.WriteLine("MAC_SANDBOX_XPC_SESSION_PASS");
    }
}
#endif
