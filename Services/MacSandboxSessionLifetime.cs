namespace CodeBadger.Services;

/// <summary>Host-only repository lifetime barrier. Cancellation is not proof
/// of termination: StopAsync waits for the owning operation's cleanup to finish.</summary>
public sealed class MacSandboxSessionLifetime
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, Entry> _active = new();
    private readonly HashSet<Guid> _revoking = new();
    private sealed class Entry
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public bool IsRunning(Guid repositoryId) { lock (_sync) return _active.ContainsKey(repositoryId); }

    internal async Task RunAsync(Guid repositoryId, Func<CancellationToken, Task> operation, CancellationToken token = default)
    {
        if (repositoryId == Guid.Empty) throw new ArgumentException("A repository ID is required.");
        var entry = new Entry();
        lock (_sync)
        {
            if (_revoking.Contains(repositoryId) || _active.ContainsKey(repositoryId))
            {
                entry.Cancellation.Dispose();
                throw new InvalidOperationException("Mac sandbox is active or being revoked.");
            }
            _active.Add(repositoryId, entry);
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, entry.Cancellation.Token);
        try
        {
            await operation(linked.Token);
            entry.Stopped.TrySetResult();
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // Operation must return only after process cleanup. The helper
            // service throws cleanup failure instead if termination failed.
            entry.Stopped.TrySetResult();
            throw;
        }
        catch (Exception error)
        {
            // Fail closed: an unconfirmed stop must not become a successful
            // durable revocation. Keep the entry for subsequent stop attempts.
            entry.Stopped.TrySetException(error);
            throw;
        }
        finally
        {
            lock (_sync)
            {
                if (entry.Stopped.Task.IsCompletedSuccessfully) _active.Remove(repositoryId);
                entry.Cancellation.Dispose();
            }
            // Observe completion errors even when nobody requests StopAsync.
            _ = entry.Stopped.Task.Exception;
        }
    }

    public async Task StopAsync(Guid repositoryId)
    {
        Task stopped;
        lock (_sync)
        {
            // Prevent a racing start from slipping in while permission store
            // commits revocation. This service intentionally has no guest API
            // for clearing this barrier; restart requires a new app lifetime.
            _revoking.Add(repositoryId);
            if (!_active.TryGetValue(repositoryId, out var entry)) return;
            stopped = entry.Stopped.Task;
            if (!stopped.IsCompleted) entry.Cancellation.Cancel();
        }
        await stopped.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
