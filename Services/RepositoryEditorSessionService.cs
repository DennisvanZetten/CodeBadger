using System.Text.Json;
using System.Collections.Concurrent;

namespace CodeBadger.Services;

public sealed class RepositoryEditorSessionService
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();
    private readonly string _directory = Path.Combine(FileSystem.AppDataDirectory, "editor-sessions");

    public async Task<RepositoryEditorSession?> LoadAsync(Guid repositoryId)
    {
        var gate = Gates.GetOrAdd(repositoryId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            var path = GetPath(repositoryId);
            if (!File.Exists(path)) return null;
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<RepositoryEditorSession>(stream);
        }
        finally { gate.Release(); }
    }

    public async Task SaveAsync(Guid repositoryId, RepositoryEditorSession session)
    {
        var gate = Gates.GetOrAdd(repositoryId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(_directory);
            var path = GetPath(repositoryId);
            var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(stream, session);
                File.Move(temporaryPath, path, true);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
        }
        finally { gate.Release(); }
    }

    private string GetPath(Guid repositoryId) => Path.Combine(_directory, repositoryId.ToString("N") + ".json");
}

public sealed class RepositoryEditorSession
{
    public string RepositoryPath { get; set; } = string.Empty;
    public string? ActivePath { get; set; }
    public string? SplitPath { get; set; }
    public List<string> SplitTabPaths { get; set; } = [];
    public string? SplitOrientation { get; set; }
    public int SplitRatio { get; set; } = 50;
    public List<RepositoryEditorSessionTab> Tabs { get; set; } = [];
}

public sealed class RepositoryEditorSessionTab
{
    public string Path { get; set; } = string.Empty;
    public int SelectionStart { get; set; }
    public int SelectionEnd { get; set; }
    public string SelectionDirection { get; set; } = "none";
    public double ScrollTop { get; set; }
    public double ScrollLeft { get; set; }
}

public sealed class RepositorySqlEditorSessionService
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();
    private readonly string _directory = Path.Combine(FileSystem.AppDataDirectory, "sql-editor-sessions");

    public async Task<RepositorySqlEditorSession?> LoadAsync(Guid repositoryId, CancellationToken cancellationToken = default)
    {
        var gate = Gates.GetOrAdd(repositoryId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var path = GetPath(repositoryId);
            if (!File.Exists(path)) return null;
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<RepositorySqlEditorSession>(stream, cancellationToken: cancellationToken);
        }
        finally { gate.Release(); }
    }

    public async Task SaveAsync(Guid repositoryId, RepositorySqlEditorSession session, CancellationToken cancellationToken = default)
    {
        var gate = Gates.GetOrAdd(repositoryId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_directory);
            var path = GetPath(repositoryId);
            var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(stream, session, cancellationToken: cancellationToken);
                File.Move(temporaryPath, path, true);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
        }
        finally { gate.Release(); }
    }

    private string GetPath(Guid repositoryId) => Path.Combine(_directory, repositoryId.ToString("N") + ".json");
}

public sealed class RepositorySqlEditorSession
{
    public List<RepositorySqlEditorSessionTab> Tabs { get; set; } = [];
    public Guid? ActiveTabId { get; set; }
    public int QueryCounter { get; set; }
    public List<RepositorySqlEditorConnectionSession> Connections { get; set; } = [];
    public Guid? ActiveConnectionId { get; set; }
    // Legacy single-connection session fields retained to restore sessions saved by older builds.
    public Guid? ConnectedProfileId { get; set; }
    public string SelectedDatabase { get; set; } = string.Empty;
}

public sealed class RepositorySqlEditorConnectionSession
{
    public Guid ProfileId { get; set; }
    public string SelectedDatabase { get; set; } = string.Empty;
    public string ExpandedDatabase { get; set; } = string.Empty;
}

public sealed class RepositorySqlEditorSessionTab
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public Guid? ConnectionProfileId { get; set; }
    public string Database { get; set; } = string.Empty;
    public string ConnectionEndpoint { get; set; } = string.Empty;
    public string InitialAiMessage { get; set; } = string.Empty;
    public bool IsJsonView { get; set; }
    public string? JsonContent { get; set; }
    public bool MongoJsonView { get; set; }
    public double QueryAreaHeightPercent { get; set; } = 55;
    public List<RepositorySqlAiConversationSnapshot> AiConversations { get; set; } = [];
    public DatabaseQueryResultSnapshot? Result { get; set; }
    public double? DurationMilliseconds { get; set; }
}

public sealed class DatabaseQueryResultSnapshot
{
    public List<string> Columns { get; set; } = [];
    public List<List<string?>> Rows { get; set; } = [];
    public List<string> MongoDocuments { get; set; } = [];
    public string MongoCollectionName { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool IsError { get; set; }
}

public sealed class RepositorySqlEditorPreferencesService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path = Path.Combine(FileSystem.AppDataDirectory, "sql-editor-preferences.json");

    public async Task<RepositorySqlEditorPreferences> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(_path)) return new RepositorySqlEditorPreferences();
            await using var stream = File.OpenRead(_path);
            var preferences = await JsonSerializer.DeserializeAsync<RepositorySqlEditorPreferences>(stream, cancellationToken: cancellationToken)
                ?? new RepositorySqlEditorPreferences();
            preferences.MongoResultsPageSize = preferences.MongoResultsPageSize is 25 or 50 or 100
                ? preferences.MongoResultsPageSize : 25;
            preferences.MongoResultsView = preferences.MongoResultsView == "table" ? "table" : "json";
            return preferences;
        }
        catch (JsonException) { return new RepositorySqlEditorPreferences(); }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(RepositorySqlEditorPreferences preferences, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporaryPath = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(stream, preferences, cancellationToken: cancellationToken);
                File.Move(temporaryPath, _path, true);
            }
            finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
        }
        finally { _gate.Release(); }
    }
}

public sealed class RepositorySqlEditorPreferences
{
    public int MongoResultsPageSize { get; set; } = 25;
    public string MongoResultsView { get; set; } = "json";
    public int QueryFontScalePercent { get; set; } = 90;
    public int AiChatFontScalePercent { get; set; } = 100;
}

public sealed class RepositorySqlQueryHistoryService
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();
    private const int MaximumEntries = 500;
    private readonly string _directory = Path.Combine(FileSystem.AppDataDirectory, "sql-query-history");

    public async Task<IReadOnlyList<RepositorySqlQueryHistoryEntry>> LoadAsync(Guid repositoryId, CancellationToken cancellationToken = default)
    {
        var gate = Gates.GetOrAdd(repositoryId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var path = GetPath(repositoryId);
            if (!File.Exists(path)) return [];
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<List<RepositorySqlQueryHistoryEntry>>(stream, cancellationToken: cancellationToken) ?? [];
        }
        catch (JsonException) { return []; }
        finally { gate.Release(); }
    }

    public async Task<IReadOnlyList<RepositorySqlQueryHistoryEntrySummary>> LoadSummariesAsync(Guid repositoryId,
        CancellationToken cancellationToken = default)
    {
        var path = GetPath(repositoryId);
        if (!File.Exists(path)) return [];

        try
        {
            // History updates replace the file atomically, so the dialog can read the previous
            // complete version without waiting for a potentially large result-set save.
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory, cancellationToken);
            var bytes = memory.ToArray();
            var summaries = JsonSerializer.Deserialize<List<RepositorySqlQueryHistoryEntrySummary>>(bytes) ?? [];
            if (summaries.All(entry => entry.ProfileId != Guid.Empty)) return summaries;
            var details = JsonSerializer.Deserialize<List<RepositorySqlQueryHistoryEntry>>(bytes) ?? [];
            var profileIds = details.ToDictionary(entry => entry.Id, entry => entry.ProfileId);
            foreach (var entry in summaries)
                if (profileIds.TryGetValue(entry.Id, out var profileId)) entry.ProfileId = profileId;
            return summaries;
        }
        catch (JsonException) { return []; }
        catch (FileNotFoundException) { return []; }
    }

    public async Task AddAsync(Guid repositoryId, RepositorySqlQueryHistoryEntry entry, CancellationToken cancellationToken = default)
    {
        var gate = Gates.GetOrAdd(repositoryId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_directory);
            var entries = new List<RepositorySqlQueryHistoryEntry>();
            var path = GetPath(repositoryId);
            if (File.Exists(path))
            {
                try
                {
                    await using var stream = File.OpenRead(path);
                    entries = await JsonSerializer.DeserializeAsync<List<RepositorySqlQueryHistoryEntry>>(stream, cancellationToken: cancellationToken) ?? [];
                }
                catch (JsonException) { }
            }
            entries.Insert(0, entry);
            if (entries.Count > MaximumEntries) entries.RemoveRange(MaximumEntries, entries.Count - MaximumEntries);
            var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(stream, entries, cancellationToken: cancellationToken);
                File.Move(temporaryPath, path, true);
            }
            finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
        }
        finally { gate.Release(); }
    }

    public async Task RemoveAsync(Guid repositoryId, Guid entryId, CancellationToken cancellationToken = default)
    {
        await UpdateAsync(repositoryId, entries => entries.RemoveAll(item => item.Id == entryId) > 0, cancellationToken);
    }

    public async Task ClearAsync(Guid repositoryId, CancellationToken cancellationToken = default)
    {
        await UpdateAsync(repositoryId, entries =>
        {
            var hadEntries = entries.Count > 0;
            entries.Clear();
            return hadEntries;
        }, cancellationToken);
    }

    private async Task UpdateAsync(Guid repositoryId, Func<List<RepositorySqlQueryHistoryEntry>, bool> update,
        CancellationToken cancellationToken)
    {
        var gate = Gates.GetOrAdd(repositoryId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var path = GetPath(repositoryId);
            var entries = new List<RepositorySqlQueryHistoryEntry>();
            if (File.Exists(path))
            {
                try
                {
                    await using var input = File.OpenRead(path);
                    entries = await JsonSerializer.DeserializeAsync<List<RepositorySqlQueryHistoryEntry>>(input, cancellationToken: cancellationToken) ?? [];
                }
                catch (JsonException) { }
            }
            if (!update(entries)) return;
            Directory.CreateDirectory(_directory);
            var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(output, entries, cancellationToken: cancellationToken);
                File.Move(temporaryPath, path, true);
            }
            finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
        }
        finally { gate.Release(); }
    }

    private string GetPath(Guid repositoryId) => Path.Combine(_directory, repositoryId.ToString("N") + ".json");
}

public sealed class RepositorySqlQueryHistoryEntrySummary
{
    public Guid Id { get; set; }
    public Guid ProfileId { get; set; }
    public DateTimeOffset ExecutedAt { get; set; }
    public string ConnectionName { get; set; } = string.Empty;
    public string Database { get; set; } = string.Empty;
    public string Query { get; set; } = string.Empty;
    public TimeSpan Duration { get; set; }
    public bool Succeeded { get; set; }
    public bool WasCanceled { get; set; }
}

public sealed class RepositorySqlQueryHistoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProfileId { get; set; }
    public DateTimeOffset ExecutedAt { get; set; }
    public string ConnectionName { get; set; } = string.Empty;
    public string Database { get; set; } = string.Empty;
    public string Query { get; set; } = string.Empty;
    public List<string> Columns { get; set; } = [];
    public List<List<string?>> Rows { get; set; } = [];
    public List<string> MongoDocuments { get; set; } = [];
    public string ResultMessage { get; set; } = string.Empty;
    public bool ResultIsError { get; set; }
    public TimeSpan Duration { get; set; }
    public bool Succeeded { get; set; }
    public bool WasCanceled { get; set; }
    public string Message { get; set; } = string.Empty;
}
