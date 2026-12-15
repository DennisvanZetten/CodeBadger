namespace CodeBadger.Services;

public sealed class RepositorySqlResultsShareBridge
{
    public event Func<Guid, RepositorySqlShareRequest, Task>? ResultsShared;

    public async Task PublishAsync(Guid repositoryId, RepositorySqlShareRequest request)
    {
        request = request with { RepositoryId = repositoryId };
        var handlers = ResultsShared;
        if (handlers is null) return;
        foreach (Func<Guid, RepositorySqlShareRequest, Task> handler in handlers.GetInvocationList())
            await handler(repositoryId, request);
    }
}

public sealed record RepositorySqlShareRequest(Guid RepositoryId, string Query, CodeBadger.Models.DatabaseQueryResult Results, string Database, string Engine);

public sealed record RepositorySqlShareSession(Guid Id, string Title, bool IsBusy);

public sealed record RepositorySqlShareSelection(bool IncludeQuery, bool IncludeResults, string ResultsFormat, Guid? SessionId);
