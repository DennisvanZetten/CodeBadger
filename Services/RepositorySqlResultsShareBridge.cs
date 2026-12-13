using System.Collections.Concurrent;

namespace CodeBadger.Services;

public sealed class RepositorySqlResultsShareBridge
{
    private readonly ConcurrentDictionary<Guid, string> _pending = new();

    public void Publish(Guid repositoryId, string prompt) => _pending[repositoryId] = prompt;

    public bool TryConsume(Guid repositoryId, out string prompt) => _pending.TryRemove(repositoryId, out prompt!);
}
