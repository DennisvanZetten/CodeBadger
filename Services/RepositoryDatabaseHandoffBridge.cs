using System.Collections.Concurrent;

namespace CodeBadger.Services;

public sealed class RepositoryDatabaseHandoffBridge
{
    private readonly ConcurrentDictionary<Guid, string> _pendingHandoffs = new();

    public event Func<Guid, string, Task>? HandoffRequested;

    public async Task PublishAsync(Guid repositoryId, string context)
    {
        var handlers = HandoffRequested;
        if (handlers is null)
        {
            _pendingHandoffs[repositoryId] = context;
            return;
        }

        foreach (Func<Guid, string, Task> handler in handlers.GetInvocationList())
            await handler(repositoryId, context);
    }

    public bool TryTakePending(Guid repositoryId, out string context) =>
        _pendingHandoffs.TryRemove(repositoryId, out context!);
}
