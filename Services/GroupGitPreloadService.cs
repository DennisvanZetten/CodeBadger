using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace CodeBadger.Services;

/// <summary>Briefly caches read-only Git data for a grouped repository until its tab is opened.</summary>
public sealed class GroupGitPreloadService(GitBranchService git, ILogger<GroupGitPreloadService> logger)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private const int MaximumEntries = 20;
    private readonly SemaphoreSlim _backgroundGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, PreloadedGroupGit> _entries = new();

    public bool TryTake(Guid repositoryId, string path, out PreloadedGroupGit? result)
    {
        result = null;
        if (!_entries.TryRemove(repositoryId, out var cached) ||
            !string.Equals(cached.Path, path, StringComparison.Ordinal) ||
            DateTimeOffset.UtcNow - cached.LoadedAt > Lifetime)
            return false;
        result = cached;
        return true;
    }

    public void Clear() => _entries.Clear();

    public async Task PreloadAsync(Guid repositoryId, string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;
        if (_entries.TryGetValue(repositoryId, out var cached) &&
            string.Equals(cached.Path, path, StringComparison.Ordinal) &&
            DateTimeOffset.UtcNow - cached.LoadedAt <= Lifetime)
            return;

        await _backgroundGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = await Task.Run(() => git.GetRepositorySnapshotAsync(path, cancellationToken: cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!snapshot.IsValid)
                return;
            var files = await Task.Run(() => git.GetFileChangesAsync(path), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var stashes = await Task.Run(() => git.GetStashesAsync(path), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_entries.Count >= MaximumEntries)
            {
                var oldest = _entries.OrderBy(entry => entry.Value.LoadedAt).FirstOrDefault();
                _entries.TryRemove(oldest.Key, out _);
            }
            _entries[repositoryId] = new(path, DateTimeOffset.UtcNow, snapshot, files, stashes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Could not preload Git data for {RepositoryPath}.", path);
        }
        finally
        {
            _backgroundGate.Release();
        }
    }
}

public sealed record PreloadedGroupGit(
    string Path,
    DateTimeOffset LoadedAt,
    GitRepositorySnapshot Snapshot,
    IReadOnlyList<GitFileChange> Files,
    IReadOnlyList<GitStashEntry> Stashes);
