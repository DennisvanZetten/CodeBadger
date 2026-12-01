using CodeBadger.Services;

internal static class ProviderTests
{
    private static async Task Refuse(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is InvalidDataException or UnauthorizedAccessException or OperationCanceledException) { return; }
        throw new Exception("Unsafe Mac provider request accepted.");
    }

    public static async Task RunAsync()
    {
        int calls = 0;
        var protocol = new MacSandboxProviderProtocol("fixture-model", (body, token) =>
        {
            calls++;
            return Task.FromResult("{\"choices\":[{\"message\":{\"content\":\"fixture\"}}]}");
        });
        const string request = "{\"operation\":\"complete\",\"body\":{\"model\":\"fixture-model\",\"messages\":[],\"stream\":false}}";
        string response = await protocol.HandleAsync(request);
        if (calls != 1 || !response.Contains("fixture")) throw new Exception("Provider binding failed.");
        foreach (string bad in new[]
        {
            request.Replace("fixture-model", "another-model"),
            request.Replace("false", "true"),
            request.Replace("\"operation\":\"complete\"", "\"operation\":\"fetch\""),
            request.Replace("\"operation\":\"complete\"", "\"operation\":\"complete\",\"url\":\"https://example.com\""),
            request.Replace("\"model\":\"fixture-model\"", "\"model\":\"fixture-model\",\"model\":\"fixture-model\""),
            request.Replace("\"messages\":[]", "\"messages\":[],\"headers\":{}"),
            request.Replace("\"messages\":[]", "\"messages\":[],\"api_key\":\"guest-key\""),
            request.Replace("\"messages\":[]", "\"messages\":[],\"approval\":true"),
        }) await Refuse(() => protocol.HandleAsync(bad));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Refuse(() => protocol.HandleAsync(request, canceled.Token));
        if (calls != 1) throw new Exception("Rejected requests reached provider.");
        var quota = new MacSandboxProviderProtocol("fixture-model", (_, _) => Task.FromResult("{}"));
        for (int index = 0; index < 100; index++) await quota.HandleAsync(request);
        await Refuse(() => quota.HandleAsync(request));
        var oversized = new MacSandboxProviderProtocol("fixture-model", (_, _) => Task.FromResult(new string('x', 1024 * 1024 + 1)));
        await Refuse(() => oversized.HandleAsync(request));
        const string prefix = "{\"event\":\"isolation-verified\",\"hostFilesDenied\":true,\"networkDenied\":true}\n{\"event\":\"configuration-valid\",\"networkDevices\":0,\"sharedDirectories\":0,\"socketDevices\":1}\n{\"event\":\"vm-started\"}\n";
        string requestEvent = "{\"event\":\"provider-request\",\"bodyBase64\":\"" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(request)) + "\"}\n";
        const string suffix = "{\"event\":\"provider-verified\"}\n{\"event\":\"vm-stopped\"}\n";
        using (var input = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(prefix + requestEvent + suffix))))
        using (var bytes = new MemoryStream())
        using (var output = new StreamWriter(bytes, leaveOpen: true))
        {
            await MacSandboxHelperService.ReadProviderEventsAsync(input, output, protocol, CancellationToken.None);
            byte[] frame = bytes.ToArray();
            if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(frame) != frame.Length - 4)
                throw new Exception("Provider response frame failed.");
        }
        foreach (string malformed in new[] { requestEvent + suffix, prefix + requestEvent + requestEvent + suffix,
            prefix.Replace("\"networkDevices\":0", "\"networkDevices\":1") + requestEvent + suffix,
            prefix + requestEvent, prefix + requestEvent + suffix + "{}\n" })
        {
            await Refuse(async () =>
            {
                using var input = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(malformed)));
                using var output = new StreamWriter(new MemoryStream());
                await MacSandboxHelperService.ReadProviderEventsAsync(input, output, protocol, CancellationToken.None);
            });
        }
        string reviewSuffix = "{\"event\":\"vm-stopped\"}\n{\"event\":\"workspace-review\",\"bodyBase64\":\"AAAAAA==\"}\n";
        using (var input = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(prefix + requestEvent + requestEvent + reviewSuffix))))
        using (var bytes = new MemoryStream())
        using (var output = new StreamWriter(bytes, leaveOpen: true))
        {
            await MacSandboxHelperService.ReadProviderEventsAsync(input, output, protocol, CancellationToken.None, checkSdkSession: true, snapshotSent: Task.CompletedTask);
            byte[] frames = bytes.ToArray();
            int first = checked((int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(frames)) + 4;
            if (first >= frames.Length || System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(frames.AsSpan(first)) != frames.Length - first - 4)
                throw new Exception("Multiple provider reply framing failed.");
        }
        Console.WriteLine("PASS: Mac provider host model/authority binding, cancellation, quotas and response bounds.");
    }
}

// Compile-time stand-ins only: tests use the internal injected completion
// callback above, never an HTTP provider or real credentials.
namespace CodeBadger.Services
{
    public sealed class SandboxApprovalService { }
    public sealed class SandboxNetworkBroker
    {
        public Task<string> CompleteWithApprovalAsync(Guid repository, string path, Uri endpoint,
            string key, string body, SandboxApprovalService approvals, CancellationToken token)
            => throw new NotSupportedException("No network in standalone protocol tests.");
    }
}
