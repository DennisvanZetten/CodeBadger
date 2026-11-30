using CodeBadger.Services;

if (args.Length > 0 && args[0] == "--permission-record-child")
{
    PermissionRecordTests.Child(args);
    return;
}

if (args.Length > 0 && args[0] == "--review-store-child")
{
    ReviewStoreTests.Child(args);
    return;
}

static void Refuse(Action test)
{
    try { test(); }
    catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException or InvalidOperationException) { return; }
    throw new Exception("An unsafe helper diagnostic was accepted.");
}

const string entitlements = "<plist><dict><key>com.apple.security.app-sandbox</key><true/><key>com.apple.security.virtualization</key><true/></dict></plist>";
MacSandboxHelperService.ValidateEntitlements(entitlements);
Refuse(() => MacSandboxHelperService.ValidateEntitlements(entitlements.Replace("<true/>", "<false/>")));
Refuse(() => MacSandboxHelperService.ValidateEntitlements(entitlements.Replace("com.apple.security.virtualization", "com.apple.security.network.client")));
Refuse(() => MacSandboxHelperService.ValidateEntitlements(entitlements.Replace("</dict>", "<key>com.apple.security.inherit</key><true/></dict>")));
Refuse(() => MacSandboxHelperService.ValidateEntitlements(entitlements.Replace("com.apple.security.virtualization", "com.apple.security.app-sandbox")));
const string events = """
{"event":"isolation-verified","hostFilesDenied":true,"networkDenied":true}
{"event":"configuration-valid","networkDevices":0,"sharedDirectories":0,"socketDevices":1}
{"event":"vm-started"}
{"event":"guest-booted"}
{"event":"vm-stopped"}
""";
MacSandboxHelperService.ValidateBootEvents(events);
MacSandboxHelperService.ValidateBootEvents(events.Replace("guest-booted", "vsock-verified"), checkVsock: true);
MacSandboxHelperService.ValidateBootEvents(events.Replace("guest-booted", "workspace-verified"), checkWorkspace: true);
MacSandboxHelperService.ValidateBootEvents(events.Replace("guest-booted", "runtime-verified"), checkRuntime: true);
MacSandboxHelperService.ValidateBootEvents(events.Replace("guest-booted", "sdk-verified"), checkSdk: true);
MacSandboxHelperService.ValidateBootEvents(events.Replace("guest-booted", "sdk-provider-verified"), checkSdkProvider: true);
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events, checkSdkProvider: true));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events, checkSdk: true));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events, checkRuntime: true));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events, checkWorkspace: true));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events, checkVsock: true));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events.Replace("guest-booted", "vsock-verified")));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events.Replace("\"networkDenied\":true", "\"networkDenied\":false")));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events.Replace("\"networkDevices\":0", "\"networkDevices\":1")));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events.Replace("\"sharedDirectories\":0", "\"sharedDirectories\":1")));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events.Replace("\"socketDevices\":1", "\"socketDevices\":0")));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events.Replace("\"networkDevices\":0", "\"networkDevices\":0,\"networkDevices\":1")));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events.Replace("{\"event\":\"vm-stopped\"}", "")));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events.Replace("guest-booted", "vm-started")));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events.Replace("\"event\":\"guest-booted\"", "\"event\":\"guest-booted\",\"path\":\"/a/repository\"")));
Refuse(() => MacSandboxHelperService.ValidateBootEvents(events + "\n{}"));
Console.WriteLine("PASS: helper privileges and complete boot/shutdown sequence validated; unsafe/duplicate/incomplete diagnostics refused.");

WorkspaceTests.Run();
await ProviderTests.RunAsync();
await LifetimeTests.RunAsync();
await ControlTests.RunAsync();
ReviewChunkTests.Run();
ReviewStoreTests.Run();
PermissionRecordTests.Run();
await ControlSessionTests.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
