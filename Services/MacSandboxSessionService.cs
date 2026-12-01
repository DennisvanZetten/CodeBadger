using CodeBadger.Models;

namespace CodeBadger.Services;

/// <summary>Explicit local Mac copy/review sessions. No CLI/direct fallback.</summary>
public sealed class MacSandboxSessionService(SandboxOpenCodeProviderService providers, SandboxNetworkBroker broker,
    SandboxApprovalService approvals, MacSandboxSessionLifetime lifetime)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
#if MAC_SANDBOX_XPC_PROBE
    private MacSandboxXpcSession? _session;
#endif
    private Guid? _repository;
    private string? _path;
    private bool _fenced;
    public event Action? StateChanged;
    public bool IsAvailable
    {
        get
        {
#if MAC_SANDBOX_LOCAL_SESSIONS && MAC_SANDBOX_XPC_PROBE
            if (!OperatingSystem.IsMacCatalyst()) return false;
            string path = Path.Combine(Foundation.NSBundle.MainBundle.BundlePath, "Contents", "XPCServices", "CodeBadgerXpcProbe.xpc",
                "Contents", "XPCServices", "CodeBadgerXpcWorker.xpc");
            return !_fenced && MacSandboxTestSessionService.HasGeneralRunner(path);
#else
            return false;
#endif
        }
    }
    internal async Task CheckLocalBindingAsync(string source)
    {
#if MAC_SANDBOX_XPC_PROBE
        if (!IsAvailable) throw new InvalidOperationException("Local session build not enabled.");
        Guid id = Guid.NewGuid();
        var protocol = new MacSandboxProviderProtocol("binding-test-model", (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult("{\"id\":\"binding-fixture\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"binding-test-model\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"local binding test reply\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":0,\"completion_tokens\":0,\"total_tokens\":0}}");
        });
        await _gate.WaitAsync();
        try
        {
            if (_repository is not null) throw new InvalidOperationException("Session already active.");
            _session = await MacSandboxXpcSession.StartAsync(id, source, ["selection.txt"], new(1, 1), "binding-test-model", protocol, lifetime);
            _repository = id; _path = Path.GetFullPath(source);
        }
        finally { _gate.Release(); }
        try
        {
            if (await PromptAsync(id, source, "Host binding fixture prompt") != "local binding test reply") throw new InvalidDataException("Local binding reply mismatch.");
            if ((await StopAndReviewAsync(id, source)).Count != 0 || IsRunning(id, source)) throw new InvalidDataException("Local binding stop failed.");
        }
        finally { if (IsRunning(id, source)) await AbortAsync(id, source); }
#else
        await Task.CompletedTask;
        throw new PlatformNotSupportedException();
#endif
    }
    public bool IsRunning(Guid id, string path) => _repository == id && _path == Path.GetFullPath(path);
    public async Task StartAsync(RepositoryEntry repository, SandboxWorkspace.Limits limits, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (!IsAvailable || _repository is not null || _fenced)
                throw new InvalidOperationException("Local Mac sandbox unavailable, active or cleanup unconfirmed. OpenCode was not started outside the sandbox.");
#if MAC_SANDBOX_XPC_PROBE
            // Resolve credentials only after explicit UI consent to local session
            // startup. Neither credentials nor endpoint enter the guest config.
            if (string.IsNullOrWhiteSpace(repository.OpenCodeSandboxFiles))
                throw new InvalidOperationException("Select explicit files in Sandbox settings before starting.");
            var provider = await providers.ResolveAsync(repository.Path, repository.OpenCodeSandboxModel);
            var protocol = new MacSandboxProviderProtocol(repository.Id, repository.Path, provider.Endpoint,
                provider.Model, provider.ApiKey, broker, approvals);
            string[] files = repository.OpenCodeSandboxFiles.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            try
            {
                _session = await MacSandboxXpcSession.StartAsync(repository.Id, repository.Path, files, limits, provider.Model, protocol, lifetime, token);
                _repository = repository.Id; _path = Path.GetFullPath(repository.Path);
                _ = _session.Completion.ContinueWith(_ => StateChanged?.Invoke(), TaskScheduler.Default);
            }
            catch { if (lifetime.IsRunning(repository.Id)) _fenced = true; throw; }
#else
            throw new PlatformNotSupportedException();
#endif
        }
        finally { _gate.Release(); StateChanged?.Invoke(); }
    }
    public Task<string> PromptAsync(Guid id, string path, string prompt, CancellationToken token = default)
    {
#if MAC_SANDBOX_XPC_PROBE
        if (!IsRunning(id, path) || _session is null) throw new InvalidOperationException("No matching Mac sandbox session.");
        return _session.PromptAsync(prompt, token);
#else
        throw new PlatformNotSupportedException();
#endif
    }
    public Task InterruptAsync(Guid id, string path)
    {
#if MAC_SANDBOX_XPC_PROBE
        if (!IsRunning(id, path) || _session is null) throw new InvalidOperationException("No matching Mac sandbox session.");
        return _session.InterruptAsync();
#else
        throw new PlatformNotSupportedException();
#endif
    }
    public async Task<IReadOnlyList<SandboxWorkspace.FileChange>> StopAndReviewAsync(Guid id, string path)
    {
        await _gate.WaitAsync();
        try
        {
#if MAC_SANDBOX_XPC_PROBE
            if (!IsRunning(id, path) || _session is null) throw new InvalidOperationException("No matching Mac sandbox session.");
            try
            {
                var changes = await _session.StopAndReviewAsync();
                IReadOnlyList<SandboxWorkspace.FileChange> returnedChanges = changes;
                if (changes.Count > 0)
                {
                    var store = new MacSandboxReviewStore(MacSandboxWorkspace.PrepareReviewDirectory(Path.GetFullPath(FileSystem.AppDataDirectory)));
                    Guid reviewId = store.Save(id, path, changes);
                    returnedChanges = store.Load(reviewId, id, path);
                }
                await _session.DisposeAsync(); _session = null; _repository = null; _path = null;
                if (!ReferenceEquals(returnedChanges, changes))
                    foreach (var change in changes) change.Dispose();
                return returnedChanges;
            }
            catch { await AbortCoreAsync(); throw; }
#else
            throw new PlatformNotSupportedException();
#endif
        }
        finally { _gate.Release(); StateChanged?.Invoke(); }
    }
    public async Task AbortAsync(Guid id, string path)
    {
        await _gate.WaitAsync();
        try
        {
            if (!IsRunning(id, path)) return;
#if MAC_SANDBOX_XPC_PROBE
            await AbortCoreAsync();
#endif
        }
        finally { _gate.Release(); StateChanged?.Invoke(); }
    }
#if MAC_SANDBOX_XPC_PROBE
    private async Task AbortCoreAsync()
    {
        if (_session is null) return;
        _session.Abort();
        try { await _session.DisposeAsync(); _session = null; _repository = null; _path = null; }
        catch { _fenced = true; throw; }
    }
#endif
}
