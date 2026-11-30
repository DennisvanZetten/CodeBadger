namespace CodeBadger.Services;

/// <summary>Explicit synthetic UI test. Never loads keys, modifies approvals,
/// applies files or enables normal sandbox startup.</summary>
public sealed class MacSandboxTestSessionService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly MacSandboxSessionLifetime _lifetime = new();
#if MAC_SANDBOX_XPC_PROBE
    private MacSandboxXpcSession? _session;
#endif
    private Guid? _repository;
    private bool _fenced;
    public string BackendStatus
    {
        get
        {
#if MAC_SANDBOX_XPC_PROBE
            if (!OperatingSystem.IsMacCatalyst()) return "XPC backend compiled, but platform is not Mac Catalyst.";
            string path = Path.Combine(Foundation.NSBundle.MainBundle.BundlePath, "Contents", "XPCServices",
                "CodeBadgerXpcProbe.xpc", "Contents", "XPCServices", "CodeBadgerXpcWorker.xpc");
            return $"XPC backend compiled; worker exists: {Directory.Exists(path)}; general runner: {HasGeneralRunner(path)}; app: {Foundation.NSBundle.MainBundle.BundlePath}";
#else
            return "XPC backend not compiled. Build this Mac with MacSandboxTestUi=true and the configured XPC bundle.";
#endif
        }
    }
    public bool IsAvailable
    {
        get
        {
#if MAC_SANDBOX_XPC_PROBE
            if (!OperatingSystem.IsMacCatalyst()) return false;
            string path = Path.Combine(Foundation.NSBundle.MainBundle.BundlePath, "Contents", "XPCServices",
                "CodeBadgerXpcProbe.xpc", "Contents", "XPCServices", "CodeBadgerXpcWorker.xpc");
            return HasGeneralRunner(path);
#else
            return false;
#endif
        }
    }
#if MAC_SANDBOX_XPC_PROBE
    internal static bool HasGeneralRunner(string path)
    {
        // NSBundle caches by bundle identity. Several locally built probe
        // bundles share that identity, so inspect this exact bundle plist.
        using var dictionary = Foundation.NSDictionary.FromFile(Path.Combine(path, "Contents", "Info.plist"));
        using var key = new Foundation.NSString("CodeBadgerGeneralRunner");
        return dictionary?[key] is Foundation.NSNumber { BoolValue: true };
    }
#endif
    public bool IsRunning(Guid repository) => _repository == repository;
    public bool IsFenced => _fenced;
    public async Task StartAsync(Guid repository, string path, IReadOnlyList<string> files, SandboxWorkspace.Limits limits,
        CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (!IsAvailable || _fenced || _repository is not null)
                throw new InvalidOperationException("Test session unavailable, active or cleanup unconfirmed.");
#if MAC_SANDBOX_XPC_PROBE
            var provider = new MacSandboxProviderProtocol("ui-test-model", (_, cancellation) =>
            {
                cancellation.ThrowIfCancellationRequested();
                return Task.FromResult("{\"id\":\"ui-fixture\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"ui-test-model\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"Synthetic reply: the isolated SDK received your prompt. No real model was called and no edit was requested.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":0,\"completion_tokens\":0,\"total_tokens\":0}}");
            });
            try
            {
                _session = await MacSandboxXpcSession.StartAsync(repository, path, files, limits, "ui-test-model", provider, _lifetime, token);
                _repository = repository;
            }
            catch { if (_lifetime.IsRunning(repository)) _fenced = true; throw; }
#else
            throw new PlatformNotSupportedException("A signed general XPC test bundle is required.");
#endif
        }
        finally { _gate.Release(); }
    }
    public Task<string> PromptAsync(Guid repository, string text, CancellationToken token = default)
    {
#if MAC_SANDBOX_XPC_PROBE
        if (_repository != repository || _session is null) throw new InvalidOperationException("No matching test session.");
        return _session.PromptAsync(text, token);
#else
        throw new PlatformNotSupportedException();
#endif
    }
    public Task InterruptAsync(Guid repository, CancellationToken token = default)
    {
#if MAC_SANDBOX_XPC_PROBE
        if (_repository != repository || _session is null) throw new InvalidOperationException("No matching test session.");
        return _session.InterruptAsync(token);
#else
        throw new PlatformNotSupportedException();
#endif
    }
    public async Task<IReadOnlyList<SandboxWorkspace.FileChange>> StopAndReviewAsync(Guid repository, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
#if MAC_SANDBOX_XPC_PROBE
            if (_repository != repository || _session is null) throw new InvalidOperationException("No matching test session.");
            try
            {
                var changes = await _session.StopAndReviewAsync(token);
                await _session.DisposeAsync();
                _session = null; _repository = null;
                return changes;
            }
            catch { await AbortCoreAsync(); throw; }
#else
            throw new PlatformNotSupportedException();
#endif
        }
        finally { _gate.Release(); }
    }
    public async Task AbortAsync(Guid repository)
    {
        await _gate.WaitAsync();
        try
        {
            if (_repository != repository) return;
#if MAC_SANDBOX_XPC_PROBE
            await AbortCoreAsync();
#endif
        }
        finally { _gate.Release(); }
    }
#if MAC_SANDBOX_XPC_PROBE
    private async Task AbortCoreAsync()
    {
        if (_session is null) return;
        _session.Abort();
        try { await _session.DisposeAsync(); _session = null; _repository = null; }
        catch { _fenced = true; throw; }
    }
#endif
}
