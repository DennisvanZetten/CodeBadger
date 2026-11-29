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
