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
        if (checkVsock || NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-boot-check"))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var helper = new Services.MacSandboxHelperService();
                    if (checkVsock) await helper.CheckVsockAsync();
                    else await helper.CheckBootAsync();
                    Console.WriteLine(checkVsock ? "MAC_SANDBOX_VSOCK_CHECK_PASS" : "MAC_SANDBOX_BOOT_CHECK_PASS");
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
