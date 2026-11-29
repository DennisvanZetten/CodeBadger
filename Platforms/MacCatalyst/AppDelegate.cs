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
        if (checkWorkspace || checkVsock || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-boot-check"))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var helper = new Services.MacSandboxHelperService();
                    if (checkWorkspace)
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
                    Console.WriteLine(checkWorkspace ? "MAC_SANDBOX_WORKSPACE_CHECK_PASS" : checkVsock ? "MAC_SANDBOX_VSOCK_CHECK_PASS" : "MAC_SANDBOX_BOOT_CHECK_PASS");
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
