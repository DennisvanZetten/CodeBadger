using System.Collections.Concurrent;

namespace CodeBadger.Services;

public sealed class RepositorySqlResultsShareBridge
{
    public event Func<Guid, string, Task>? ResultsShared;

    public async Task PublishAsync(Guid repositoryId, string prompt)
    {
        var handlers = ResultsShared;
        if (handlers is null) return;
        foreach (Func<Guid, string, Task> handler in handlers.GetInvocationList())
            await handler(repositoryId, prompt);
    }
}
