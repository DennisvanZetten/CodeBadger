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
        if (NSProcessInfo.ProcessInfo.Arguments.Contains("--mac-sandbox-boot-check"))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await new Services.MacSandboxHelperService().CheckBootAsync();
                    Console.WriteLine("MAC_SANDBOX_BOOT_CHECK_PASS");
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
