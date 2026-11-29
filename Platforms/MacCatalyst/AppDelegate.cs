using Foundation;

namespace CodeBadger;

[Register("AppDelegate")]
public class AppDelegate : MauiUIApplicationDelegate
{
	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

#if DEBUG
    public override bool FinishedLaunching(UIKit.UIApplication application, NSDictionary? launchOptions)
    {
        bool launched = base.FinishedLaunching(application, launchOptions);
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
        bool checkSdkSession = NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-sdk-session-check");
        if (checkSdkSession || checkSdkWorkspace || checkSdkProvider || checkSdk || checkRuntime || checkCancellation || checkProvider || checkWorkspace || checkVsock || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-boot-check"))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var helper = new Services.MacSandboxHelperService();
                    if (checkSdkWorkspace || checkSdkSession)
                    {
                        string root = Path.Combine(Path.GetFullPath(FileSystem.CacheDirectory), "sandbox-review-check-" + Guid.NewGuid().ToString("N"));
                        string source = Path.Combine(root, "source"), snapshots = Path.Combine(root, "snapshots");
                        Directory.CreateDirectory(source);
                        Directory.CreateDirectory(snapshots);
                        File.SetUnixFileMode(snapshots, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        File.WriteAllText(Path.Combine(source, "selected.txt"), "selected original\n");
                        File.WriteAllText(Path.Combine(source, "unselected.txt"), "not transferred");
                        var snapshot = CodeBadger.Services.MacSandboxWorkspace.Create(source, snapshots, ["selected.txt"], new(1, 1));
                        var changes = await helper.CheckSdkWorkspaceAsync(snapshot, hostProvider: checkSdkSession);
                        if (changes.Count != 1 || changes[0].RelativePath != "selected.txt" ||
                            System.Text.Encoding.UTF8.GetString(changes[0].GetContent()) != "selected reviewed edit\n" ||
                            File.ReadAllText(Path.Combine(source, "selected.txt")) != "selected original\n")
                            throw new InvalidDataException("Combined selected-file edit/review failed.");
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
                    Console.WriteLine(checkSdkSession ? "MAC_SANDBOX_SDK_SESSION_CHECK_PASS" : checkSdkWorkspace ? "MAC_SANDBOX_SDK_WORKSPACE_CHECK_PASS" : checkSdkProvider ? "MAC_SANDBOX_SDK_PROVIDER_CHECK_PASS" : checkSdk ? "MAC_SANDBOX_SDK_CHECK_PASS" : checkRuntime ? "MAC_SANDBOX_RUNTIME_CHECK_PASS" : checkCancellation ? "MAC_SANDBOX_CANCELLATION_CHECK_PASS" : checkProvider ? "MAC_SANDBOX_PROVIDER_CHECK_PASS" : checkWorkspace ? "MAC_SANDBOX_WORKSPACE_CHECK_PASS" : checkVsock ? "MAC_SANDBOX_VSOCK_CHECK_PASS" : "MAC_SANDBOX_BOOT_CHECK_PASS");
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
