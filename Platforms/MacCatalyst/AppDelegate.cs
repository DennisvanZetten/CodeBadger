using Foundation;
using Microsoft.Extensions.DependencyInjection;

namespace CodeBadger;

[Register("AppDelegate")]
public class AppDelegate : MauiUIApplicationDelegate
{
	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

#if MAC_SANDBOX_RELEASE_LAUNCH_DIAGNOSTIC && !DEBUG
    public override bool FinishedLaunching(UIKit.UIApplication application, NSDictionary? launchOptions)
    {
        bool launched = base.FinishedLaunching(application, launchOptions);
        // Explicit test UI launch stays in the app; never falls through to the
        // auto-exiting CLI diagnostics or changes normal repository startup.
        if (NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-test-ui")) return launched;
        // Opt-in experimental Release build: fixed boot only, never repositories,
        // provider settings or keys. This does not enable normal sandbox starts.
        _ = Task.Run(async () =>
        {
            try
            {
#if MAC_SANDBOX_XPC_PROBE
                if (NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-ui-service-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-disconnect-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-lifecycle-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-crash-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-vm-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-vm-eof-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-workspace-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-review-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-provider-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-worker-provider-cancel-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-revocation-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-edited-revocation-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-control-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-control-invalid-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-general-control-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-session-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-session-cancel-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-session-revoke-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-watch-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-endpoint-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-supervisor-socket-check") ||
                    NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-xpc-exit-check"))
                {
                    MacSandboxXpcDiagnostic.Run();
                    Environment.Exit(0);
                    return;
                }
#endif
                if (NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-launchservices-check"))
                {
                    await CodeBadger.Services.MacSandboxHelperService.CheckLaunchServicesBootAsync();
                    Console.WriteLine("MAC_SANDBOX_LAUNCHSERVICES_RETURNED_NOT_SESSION_APPROVAL");
                }
                else
                {
                    await new Services.MacSandboxHelperService().CheckBootAsync();
                    Console.WriteLine("MAC_SANDBOX_RELEASE_LAUNCH_CHECK_PASS");
                }
                Environment.Exit(0);
            }
            catch (Exception error)
            {
                Console.WriteLine("MAC_SANDBOX_RELEASE_LAUNCH_CHECK_FAILED " + error);
                Environment.Exit(2);
            }
        });
        return launched;
    }
#endif

#if DEBUG
    public override bool FinishedLaunching(UIKit.UIApplication application, NSDictionary? launchOptions)
    {
        bool launched = base.FinishedLaunching(application, launchOptions);
        var arguments = NSProcessInfo.ProcessInfo.Arguments;
#if MAC_SANDBOX_XPC_PROBE
        if (arguments.Contains("--mac-sandbox-ui-service-check") || arguments.Contains("--mac-sandbox-local-binding-check"))
        {
            _ = Task.Run(() =>
            {
                try { MacSandboxXpcDiagnostic.Run(); Environment.Exit(0); }
                catch (Exception error) { Console.WriteLine("MAC_SANDBOX_UI_SERVICE_FAILED " + error); Environment.Exit(2); }
            });
            return launched;
        }
#endif
        int restart = Array.IndexOf(arguments, "--mac-sandbox-restart-check");
        if (restart >= 0)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    if (arguments.Length != restart + 3 || arguments[restart + 1] is not ("prepare" or "discard" or "empty") ||
                        !Guid.TryParseExact(arguments[restart + 2], "N", out Guid id) || id == Guid.Empty)
                        throw new ArgumentException("Fixed restart stage and fixture ID required.");
                    MacSandboxRecoveryDiagnostic.Run(arguments[restart + 1], id);
                    Environment.Exit(0);
                }
                catch (Exception error) { Console.WriteLine("MAC_SANDBOX_RESTART_CHECK_FAILED " + error.Message); Environment.Exit(2); }
            });
            return launched;
        }
        // Exercise the same service from the actual MAUI/Catalyst process in
        // development builds, without opening a repository or starting OpenCode.
        bool checkVsock = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-vsock-check");
        bool checkWorkspace = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-workspace-check");
        bool checkProvider = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-provider-check");
        bool checkCancellation = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-cancellation-check");
        bool checkRuntime = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-runtime-check");
        bool checkSdk = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-sdk-check");
        bool checkSdkProvider = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-sdk-provider-check");
        bool checkSdkWorkspace = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-sdk-workspace-check");
        bool checkMux = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-mux-check");
        bool checkSdkSession = checkMux || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-sdk-session-check");
        bool checkEditedRevocation = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-edited-revocation-check");
        bool checkMuxRevocation = checkEditedRevocation || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-mux-revocation-check");
        bool checkRevocation = checkMuxRevocation || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-revocation-check");
        bool checkHttps = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-https-check");
        bool checkControl = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-control-check");
        bool checkInteractive = checkMux || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-interactive-check");
        if (checkInteractive || checkControl || checkHttps || checkRevocation || checkSdkSession || checkSdkWorkspace || checkSdkProvider || checkSdk || checkRuntime || checkCancellation || checkProvider || checkWorkspace || checkVsock || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-boot-check"))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var helper = new Services.MacSandboxHelperService();
                    if (checkControl) await helper.CheckControlAsync();
                    else if (checkHttps)
                    {
                        var services = IPlatformApplication.Current!.Services;
                        var lifetime = services.GetRequiredService<CodeBadger.Services.MacSandboxSessionLifetime>();
                        string root = Path.Combine(Path.GetFullPath(FileSystem.CacheDirectory), "sandbox-https-check-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(root);
                        var permissions = new CodeBadger.Services.SandboxPermissionService(
                            services.GetRequiredService<CodeBadger.Services.WindowsTerminalSessionService>(),
                            services.GetRequiredService<CodeBadger.Services.WindowsSandboxSessionService>(), lifetime, Path.Combine(root, "permissions.json"));
                        using var broker = new CodeBadger.Services.SandboxNetworkBroker(permissions,
                            Microsoft.Extensions.Logging.Abstractions.NullLogger<CodeBadger.Services.SandboxNetworkBroker>.Instance);
                        Guid repository = Guid.NewGuid();
                        int approvals = 0, requests = 0;
                        var destination = new Uri("https://example.com/");
                        var protocol = new CodeBadger.Services.MacSandboxProviderProtocol("fixture-model", async (_, token) =>
                        {
                            requests++;
                            // Deliberately ignore guest destination and prompt.
                            // Fixed key-free GET; no user data or credentials.
                            string page = await broker.GetAsync(repository, root, destination, (origin, approvalToken) =>
                            {
                                approvalToken.ThrowIfCancellationRequested();
                                if (origin.AbsoluteUri != "https://example.com/") throw new InvalidDataException("Unexpected HTTPS diagnostic origin.");
                                approvals++;
                                return Task.FromResult(true);
                            }, token);
                            if (!page.Contains("Example Domain", StringComparison.Ordinal)) throw new InvalidDataException("Public HTTPS fixture was not received.");
                            // Do not send remote HTML to the guest; return only
                            // the known response its fixed diagnostic expects.
                            return "{\"choices\":[{\"message\":{\"content\":\"synthetic provider reply\"}}]}";
                        });
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                        await helper.CheckRepositoryProviderAsync(repository, protocol, lifetime, deadline.Token);
                        var granted = (await permissions.GetAsync(repository, root)).Single();
                        if (requests != 1 || approvals != 1 || granted.Origin != "https://example.com" || lifetime.IsRunning(repository))
                            throw new InvalidDataException("HTTPS diagnostic approval or termination failed.");
                        await permissions.RevokeAsync(repository, root, granted.Id);
                        if (await permissions.IsAllowedAsync(repository, root, destination)) throw new InvalidDataException("HTTPS approval remained active after revocation.");
                        var reloaded = new CodeBadger.Services.SandboxPermissionService(
                            services.GetRequiredService<CodeBadger.Services.WindowsTerminalSessionService>(),
                            services.GetRequiredService<CodeBadger.Services.WindowsSandboxSessionService>(), lifetime, Path.Combine(root, "permissions.json"));
                        if ((await reloaded.GetAsync(repository, root)).Single().RevokedAt is null)
                            throw new InvalidDataException("HTTPS revocation was not durable.");
                        bool denied = false;
                        Guid deniedRepository = Guid.NewGuid();
                        try
                        {
                            await broker.GetAsync(deniedRepository, root, new Uri("https://example.org/"), (_, token) =>
                            {
                                token.ThrowIfCancellationRequested();
                                return Task.FromResult(false);
                            });
                        }
                        catch (CodeBadger.Services.SandboxBrokerException) { denied = true; }
                        if (!denied || (await permissions.GetAsync(deniedRepository, root)).Count != 0)
                            throw new InvalidDataException("Denied origin was not refused without granting access.");
                        // Local/private endpoints must still fail before an
                        // approval callback or any connection attempt.
                        foreach (var blocked in new[] { "http://example.com/", "https://127.0.0.1/", "https://10.0.0.1/" })
                        {
                            bool refused = false;
                            try { await broker.GetAsync(repository, root, new Uri(blocked), (_, _) => throw new InvalidOperationException("Blocked destination reached approval.")); }
                            catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException) { refused = true; }
                            if (!refused) throw new InvalidDataException("Unsafe diagnostic destination was accepted.");
                        }
                    }
                    else if (checkRevocation)
                    {
                        var services = IPlatformApplication.Current!.Services;
                        var lifetime = services.GetRequiredService<CodeBadger.Services.MacSandboxSessionLifetime>();
                        string root = Path.Combine(Path.GetFullPath(FileSystem.CacheDirectory), "sandbox-revoke-check-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(root);
                        var permissions = new CodeBadger.Services.SandboxPermissionService(
                            services.GetRequiredService<CodeBadger.Services.WindowsTerminalSessionService>(),
                            services.GetRequiredService<CodeBadger.Services.WindowsSandboxSessionService>(), lifetime, Path.Combine(root, "permissions.json"));
                        Guid repository = Guid.NewGuid();
                        await permissions.GrantAsync(repository, root, new Uri("https://example.com"));
                        var granted = (await permissions.GetAsync(repository, root)).Single();
                        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        using var broker = new CodeBadger.Services.SandboxNetworkBroker(permissions,
                            Microsoft.Extensions.Logging.Abstractions.NullLogger<CodeBadger.Services.SandboxNetworkBroker>.Instance);
                        var fixtureProvider = CodeBadger.Services.MacSandboxHelperService.CreateEditingFixtureProvider();
                        int providerCalls = 0;
                        bool guestToolCompleted = false;
                        var protocol = new CodeBadger.Services.MacSandboxProviderProtocol("fixture-model", async (body, token) =>
                        {
                            providerCalls++;
                            if (checkEditedRevocation)
                            {
                                using var request = System.Text.Json.JsonDocument.Parse(body);
                                guestToolCompleted = request.RootElement.GetProperty("messages").EnumerateArray().Any(message =>
                                    message.TryGetProperty("role", out var role) && role.GetString() == "tool" &&
                                    message.TryGetProperty("content", out var content) && content.ValueKind == System.Text.Json.JsonValueKind.String &&
                                    content.GetString() == "Edited selected.txt (1 replacement)");
                                if (!guestToolCompleted)
                                {
                                    string reply = await fixtureProvider.HandleAsync("{\"operation\":\"complete\",\"body\":" + body + "}", token);
                                    using var parsed = System.Text.Json.JsonDocument.Parse(reply);
                                    return parsed.RootElement.GetProperty("response").GetRawText();
                                }
                            }
                            try
                            {
                                // Different, unapproved origin: stays in approval,
                                // never opens an HTTP connection or uses a key.
                                return await broker.GetAsync(repository, root, new Uri("https://example.org"), async (_, approvalToken) =>
                                {
                                    pending.TrySetResult();
                                    await Task.Delay(Timeout.InfiniteTimeSpan, approvalToken);
                                    return false;
                                }, token);
                            }
                            catch (CodeBadger.Services.SandboxBrokerException)
                            {
                                // Broker cancellation precedes the lifetime stop.
                                // Wait for that stop token instead of racing it
                                // with a callback error in this diagnostic.
                                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                                throw new OperationCanceledException(token);
                            }
                        });
                        Task running;
                        string? selected = null;
                        if (checkMuxRevocation)
                        {
                            string source = Path.Combine(root, "source"), snapshots = Path.Combine(root, "snapshots");
                            Directory.CreateDirectory(source);
                            Directory.CreateDirectory(snapshots);
                            File.SetUnixFileMode(snapshots, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                            selected = Path.Combine(source, "selected.txt");
                            File.WriteAllText(selected, "selected original\n");
                            File.WriteAllText(Path.Combine(source, "unselected.txt"), "not transferred");
                            var snapshot = CodeBadger.Services.MacSandboxWorkspace.Create(source, snapshots, ["selected.txt"], new(1, 1));
                            running = helper.CheckRepositoryMuxAsync(repository, snapshot, protocol, lifetime, CancellationToken.None);
                        }
                        else running = helper.CheckRepositoryProviderAsync(repository, protocol, lifetime, CancellationToken.None);
                        try
                        {
                            var first = await Task.WhenAny(pending.Task, running).WaitAsync(TimeSpan.FromSeconds(30));
                            if (ReferenceEquals(first, running)) await running;
                            await pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        }
                        catch
                        {
                            await lifetime.StopAsync(repository);
                            try { await running; } catch (OperationCanceledException) { }
                            throw;
                        }
                        await permissions.RevokeAsync(repository, root, granted.Id);
                        try { await running; throw new InvalidOperationException("Revoked helper succeeded."); }
                        catch (OperationCanceledException) { }
                        if (lifetime.IsRunning(repository) || (await permissions.GetAsync(repository, root)).Single().RevokedAt is null)
                            throw new InvalidOperationException("Revocation was not committed after helper termination.");
                        var reloaded = new CodeBadger.Services.SandboxPermissionService(
                            services.GetRequiredService<CodeBadger.Services.WindowsTerminalSessionService>(),
                            services.GetRequiredService<CodeBadger.Services.WindowsSandboxSessionService>(), lifetime, Path.Combine(root, "permissions.json"));
                        if ((await reloaded.GetAsync(repository, root)).Single().RevokedAt is null ||
                            (selected is not null && File.ReadAllText(selected) != "selected original\n"))
                            throw new InvalidDataException("Mux revocation changed source or failed persistence.");
                        if (checkEditedRevocation && (!guestToolCompleted || providerCalls < 3))
                            throw new InvalidDataException("Revocation did not exercise an executed SDK tool turn.");
                    }
                    else if (checkSdkWorkspace || checkSdkSession || checkInteractive)
                    {
                        string root = Path.Combine(Path.GetFullPath(FileSystem.CacheDirectory), "sandbox-review-check-" + Guid.NewGuid().ToString("N"));
                        string source = Path.Combine(root, "source"), snapshots = Path.Combine(root, "snapshots");
                        Directory.CreateDirectory(source);
                        Directory.CreateDirectory(snapshots);
                        File.SetUnixFileMode(snapshots, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        File.WriteAllText(Path.Combine(source, "selected.txt"), "selected original\n");
                        File.WriteAllText(Path.Combine(source, "unselected.txt"), "not transferred");
                        Directory.CreateDirectory(Path.Combine(source, "src"));
                        File.WriteAllBytes(Path.Combine(source, "src", "unchanged.bin"), Enumerable.Range(0, 256).Select(n => (byte)n).ToArray());
                        File.WriteAllBytes(Path.Combine(source, "src", "empty.txt"), []);
                        var snapshot = CodeBadger.Services.MacSandboxWorkspace.Create(source, snapshots, ["selected.txt", "src/unchanged.bin", "src/empty.txt"], new(1, 1));
                        var changes = await helper.CheckSdkWorkspaceAsync(snapshot, hostProvider: checkSdkSession, interactive: checkInteractive);
                        if (changes.Count != 1 || changes[0].RelativePath != "selected.txt" ||
                            System.Text.Encoding.UTF8.GetString(changes[0].GetContent()) != "selected reviewed edit\n" ||
                            File.ReadAllText(Path.Combine(source, "selected.txt")) != "selected original\n")
                            throw new InvalidDataException("Combined selected-file edit/review failed.");
                        string reviews = Path.Combine(root, "completed-reviews");
                        Directory.CreateDirectory(reviews);
                        File.SetUnixFileMode(reviews, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        Guid reviewRepository = Guid.NewGuid();
                        var store = new CodeBadger.Services.MacSandboxReviewStore(reviews);
                        Guid reviewId = store.Save(reviewRepository, source, changes);
                        var recovered = new CodeBadger.Services.MacSandboxReviewStore(reviews).Load(reviewId, reviewRepository, source);
                        if (store.Discover(reviewRepository, source).Reviews.Single().Id != reviewId)
                            throw new InvalidDataException("Completed VM review discovery failed.");
                        if (recovered.Count != 1 || System.Text.Encoding.UTF8.GetString(recovered[0].GetContent()) != "selected reviewed edit\n" ||
                            File.ReadAllText(Path.Combine(source, "selected.txt")) != "selected original\n")
                            throw new InvalidDataException("Completed VM review recovery changed original or lost contents.");
                    }
                    else if (checkSdkProvider) await helper.CheckSdkProviderAsync();
                    else if (checkSdk) await helper.CheckSdkAsync();
                    else if (checkRuntime) await helper.CheckRuntimeAsync();
                    else if (checkCancellation)
                    {
                        using var cancel = new CancellationTokenSource();
                        bool requested = false;
                        var protocol = new CodeBadger.Services.MacSandboxProviderProtocol("fixture-model", async (_, token) =>
                        {
                            requested = true;
                            cancel.CancelAfter(TimeSpan.FromMilliseconds(100));
                            await Task.Delay(Timeout.InfiniteTimeSpan, token);
                            throw new InvalidOperationException("Canceled callback returned unexpectedly.");
                        });
                        try
                        {
                            await helper.CheckProviderAsync(protocol, cancel.Token);
                            throw new InvalidOperationException("Canceled helper completed successfully.");
                        }
                        catch (OperationCanceledException) when (requested && cancel.IsCancellationRequested) { }
                    }
                    else if (checkProvider) await helper.CheckProviderAsync();
                    else if (checkWorkspace)
                    {
                        // Synthetic fixtures only, never a user repository.
                        string root = Path.Combine(Path.GetFullPath(FileSystem.CacheDirectory), "sandbox-transfer-check-" + Guid.NewGuid().ToString("N"));
                        string source = Path.Combine(root, "source"), snapshots = Path.Combine(root, "snapshots");
                        Directory.CreateDirectory(source);
                        Directory.CreateDirectory(snapshots);
                        File.SetUnixFileMode(snapshots, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        File.WriteAllText(Path.Combine(source, "selected.txt"), "CodeBadger selected fixture");
                        File.WriteAllText(Path.Combine(source, "unselected.txt"), "not transferred");
                        File.WriteAllBytes(Path.Combine(source, "binary.bin"), new byte[131073]);
                        var snapshot = CodeBadger.Services.MacSandboxWorkspace.Create(source, snapshots, ["selected.txt", "binary.bin"], new(1, 1));
                        await helper.CheckWorkspaceAsync(snapshot);
                    }
                    else if (checkVsock) await helper.CheckVsockAsync();
                    else await helper.CheckBootAsync();
                    Console.WriteLine(checkEditedRevocation ? "MAC_SANDBOX_EDITED_REVOCATION_CHECK_PASS" : checkMuxRevocation ? "MAC_SANDBOX_MUX_REVOCATION_CHECK_PASS" : checkMux ? "MAC_SANDBOX_MUX_CHECK_PASS" : checkInteractive ? "MAC_SANDBOX_INTERACTIVE_CHECK_PASS" : checkControl ? "MAC_SANDBOX_CONTROL_CHECK_PASS" : checkHttps ? "MAC_SANDBOX_HTTPS_CHECK_PASS" : checkRevocation ? "MAC_SANDBOX_REVOCATION_CHECK_PASS" : checkSdkSession ? "MAC_SANDBOX_SDK_SESSION_CHECK_PASS" : checkSdkWorkspace ? "MAC_SANDBOX_SDK_WORKSPACE_CHECK_PASS" : checkSdkProvider ? "MAC_SANDBOX_SDK_PROVIDER_CHECK_PASS" : checkSdk ? "MAC_SANDBOX_SDK_CHECK_PASS" : checkRuntime ? "MAC_SANDBOX_RUNTIME_CHECK_PASS" : checkCancellation ? "MAC_SANDBOX_CANCELLATION_CHECK_PASS" : checkProvider ? "MAC_SANDBOX_PROVIDER_CHECK_PASS" : checkWorkspace ? "MAC_SANDBOX_WORKSPACE_CHECK_PASS" : checkVsock ? "MAC_SANDBOX_VSOCK_CHECK_PASS" : "MAC_SANDBOX_BOOT_CHECK_PASS");
                    Environment.Exit(0);
                }
                catch (Exception error)
                {
                    Console.WriteLine("MAC_SANDBOX_BOOT_CHECK_FAILED " + error.GetType().Name + " " + error.Message);
                    Environment.Exit(2);
                }
            });
        }
        return launched;
    }
#endif
}
