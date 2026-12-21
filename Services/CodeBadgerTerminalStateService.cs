using System.Text.Json;
using CodeBadger.Models;
using Microsoft.Extensions.Logging;

namespace CodeBadger.Services;

public sealed class CodeBadgerTerminalStateService
{
    private static readonly JsonSerializerOptions JsonOptions = new();
    private readonly string _statePath = Path.Combine(FileSystem.AppDataDirectory, "codebadger-terminal-sessions.json");
    private readonly string _directory = Path.Combine(FileSystem.AppDataDirectory, "terminal-sessions");
    private readonly Dictionary<string, byte[]> _savedContent = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<CodeBadgerTerminalStateService> _logger;
    public event Action<Guid, Guid>? SessionSelectionRequested;

    public CodeBadgerTerminalStateService(ILogger<CodeBadgerTerminalStateService> logger) => _logger = logger;

    public void RequestSessionSelection(Guid repositoryId, Guid terminalSessionId) =>
        SessionSelectionRequested?.Invoke(repositoryId, terminalSessionId);

    public Task<CodeBadgerTerminalState> LoadAsync(Guid repositoryId, CancellationToken cancellationToken = default) =>
        Task.Run(() => LoadCoreAsync(repositoryId, cancellationToken), cancellationToken);

    private async Task<CodeBadgerTerminalState> LoadCoreAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureMigratedAsync(cancellationToken);
            var state = await ReadRepositoryAsync(repositoryId, includeClosedMessages: false, cancellationToken);
            state.Sessions ??= [];
            state.RecentlyClosedSessions ??= [];
            state.SelectedOpenCodeSessionId ??= string.Empty;
            foreach (var session in state.Sessions.Concat(state.RecentlyClosedSessions))
            {
                session.AgentSessionIds ??= new Dictionary<string, string>(StringComparer.Ordinal);
                session.AgentSessionGenerations ??= new Dictionary<string, int>(StringComparer.Ordinal);
                session.AgentContextTokens ??= new Dictionary<string, long>(StringComparer.Ordinal);
                session.AgentContextModels ??= new Dictionary<string, string>(StringComparer.Ordinal);
                session.RoleModelOverrides ??= new Dictionary<string, string>(StringComparer.Ordinal);
                session.AgentSessionModels ??= new Dictionary<string, string>(StringComparer.Ordinal);
                session.AgentSessionHandoffContext ??= new Dictionary<string, string>(StringComparer.Ordinal);
                session.UnreviewedStoppedRoles ??= [];
                session.RecentModels ??= [];
                session.Messages ??= [];
                session.CostMessageIds ??= [];
                foreach (var message in session.Messages)
                {
                    message.Images ??= [];
                    message.Attachments ??= [];
                    message.InputParts ??= [];
                }
                session.Mode = session.Mode == "Build" ? "Build" : "Plan";
                session.ActiveAgentRole ??= string.Empty;
            }
            if (state.SelectedSessionId != Guid.Empty && !state.Sessions.Any(session => session.Id == state.SelectedSessionId))
                state.SelectedSessionId = Guid.Empty;
            return state;
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "Could not read terminal session state from {Path} for repository {RepositoryId}; returning an empty state.",
                _statePath, repositoryId);
            return new CodeBadgerTerminalState { RepositoryId = repositoryId };
        }
        finally
        {
            _gate.Release();
            _logger.LogInformation("TerminalStorage phase=repository.load repository={RepositoryId} durationMs={DurationMs}",
                repositoryId, System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
        }
    }

    public Task<IReadOnlyList<CodeBadgerTerminalState>> LoadAllAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => LoadAllCoreAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<CodeBadgerTerminalState>> LoadAllCoreAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureMigratedAsync(cancellationToken);
            var states = new List<CodeBadgerTerminalState>();
            foreach (var path in Directory.EnumerateDirectories(_directory))
                if (Guid.TryParse(Path.GetFileName(path), out var id))
                    states.Add(await ReadRepositoryAsync(id, includeClosedMessages: true, cancellationToken));
            foreach (var state in states)
            {
                state.Sessions ??= [];
                state.RecentlyClosedSessions ??= [];
                foreach (var session in state.Sessions.Concat(state.RecentlyClosedSessions))
                    session.Messages ??= [];
            }
            return states;
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "Could not read terminal session state from {Path} while searching sessions.", _statePath);
            return [];
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(CodeBadgerTerminalState state, CancellationToken cancellationToken = default)
    {
        if (state.RepositoryId == Guid.Empty)
            throw new ArgumentException("A repository ID is required to save terminal state.", nameof(state));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureMigratedAsync(cancellationToken);
            await WriteRepositoryAsync(state, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private sealed class RepositoryIndex
    {
        public Guid SelectedSessionId { get; set; }
        public string SelectedOpenCodeSessionId { get; set; } = string.Empty;
        public List<Guid> Sessions { get; set; } = [];
        public List<Guid> RecentlyClosedSessions { get; set; } = [];
    }

    // Closed-session summaries are deliberately not serialized back over their
    // archived messages. Restore explicitly loads the complete session first.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<CodeBadgerTerminalSessionState, object> _summaries = new();

    public Task<CodeBadgerTerminalSessionState?> LoadSessionAsync(Guid repositoryId, Guid sessionId,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => LoadSessionCoreAsync(repositoryId, sessionId, cancellationToken), cancellationToken);

    private async Task<CodeBadgerTerminalSessionState?> LoadSessionCoreAsync(Guid repositoryId, Guid sessionId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureMigratedAsync(cancellationToken);
            return await ReadSessionAsync(repositoryId, sessionId, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private string RepositoryDirectory(Guid id) => Path.Combine(_directory, id.ToString("N"));
    private string SessionPath(Guid repositoryId, Guid sessionId) => Path.Combine(RepositoryDirectory(repositoryId), sessionId.ToString("N") + ".json");

    private async Task EnsureMigratedAsync(CancellationToken token)
    {
        Directory.CreateDirectory(_directory);
        var marker = Path.Combine(_directory, "migration-complete");
        if (File.Exists(marker)) return;
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        _logger.LogInformation("TerminalStorage phase=migration.begin");
        if (File.Exists(_statePath))
        {
            // Keep the original untouched as a recovery copy. Publish the marker
            // only after every repository and session has been written atomically.
            await using var stream = File.OpenRead(_statePath);
            var states = await JsonSerializer.DeserializeAsync<List<CodeBadgerTerminalState>>(stream, JsonOptions, token) ?? [];
            foreach (var state in states)
                await WriteRepositoryAsync(state, token);
        }
        await File.WriteAllTextAsync(marker, "1", token);
        _logger.LogInformation("TerminalStorage phase=migration.end durationMs={DurationMs}",
            System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
    }

    private async Task<CodeBadgerTerminalSessionState?> ReadSessionAsync(Guid repositoryId, Guid sessionId, CancellationToken token)
    {
        var path = SessionPath(repositoryId, sessionId);
        if (!File.Exists(path)) return null;
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<CodeBadgerTerminalSessionState>(stream, JsonOptions, token);
    }

    private async Task<CodeBadgerTerminalState> ReadRepositoryAsync(Guid id, bool includeClosedMessages, CancellationToken token)
    {
        var state = new CodeBadgerTerminalState { RepositoryId = id };
        var path = Path.Combine(RepositoryDirectory(id), "index.json");
        if (!File.Exists(path)) return state;
        await using var stream = File.OpenRead(path);
        var index = await JsonSerializer.DeserializeAsync<RepositoryIndex>(stream, JsonOptions, token) ?? new();
        state.SelectedSessionId = index.SelectedSessionId;
        state.SelectedOpenCodeSessionId = index.SelectedOpenCodeSessionId;
        foreach (var sessionId in index.Sessions)
            if (await ReadSessionAsync(id, sessionId, token) is { } session) state.Sessions.Add(session);
        foreach (var sessionId in index.RecentlyClosedSessions)
        {
            var summaryPath = Path.Combine(RepositoryDirectory(id), sessionId.ToString("N") + ".summary.json");
            CodeBadgerTerminalSessionState? session;
            if (includeClosedMessages || !File.Exists(summaryPath))
                session = await ReadSessionAsync(id, sessionId, token);
            else
            {
                await using var summaryStream = File.OpenRead(summaryPath);
                session = await JsonSerializer.DeserializeAsync<CodeBadgerTerminalSessionState>(summaryStream, JsonOptions, token);
                if (session is not null) _summaries.Add(session, new object());
            }
            if (session is not null) state.RecentlyClosedSessions.Add(session);
        }
        // Sessions no longer in the recent menu remain available to explicit search.
        if (includeClosedMessages)
            foreach (var archivedPath in Directory.EnumerateFiles(RepositoryDirectory(id), "*.json"))
                if (Guid.TryParse(Path.GetFileNameWithoutExtension(archivedPath), out var sessionId) &&
                    !index.Sessions.Contains(sessionId) && !index.RecentlyClosedSessions.Contains(sessionId) &&
                    await ReadSessionAsync(id, sessionId, token) is { } archived)
                    state.RecentlyClosedSessions.Add(archived);
        return state;
    }

    private async Task WriteRepositoryAsync(CodeBadgerTerminalState state, CancellationToken token)
    {
        Directory.CreateDirectory(RepositoryDirectory(state.RepositoryId));
        foreach (var session in state.Sessions.Concat(state.RecentlyClosedSessions))
        {
            if (_summaries.TryGetValue(session, out _)) continue;
            await WriteIfChangedAsync(SessionPath(state.RepositoryId, session.Id), session, token);
            var summary = new CodeBadgerTerminalSessionState { Id = session.Id, Title = session.Title, Mode = session.Mode };
            await WriteIfChangedAsync(Path.Combine(RepositoryDirectory(state.RepositoryId), session.Id.ToString("N") + ".summary.json"), summary, token);
        }
        var index = new RepositoryIndex
        {
            SelectedSessionId = state.SelectedSessionId,
            SelectedOpenCodeSessionId = state.SelectedOpenCodeSessionId,
            Sessions = state.Sessions.Select(session => session.Id).ToList(),
            RecentlyClosedSessions = state.RecentlyClosedSessions.Select(session => session.Id).ToList()
        };
        await WriteIfChangedAsync(Path.Combine(RepositoryDirectory(state.RepositoryId), "index.json"), index, token);
    }

    private async Task WriteIfChangedAsync<T>(string path, T value, CancellationToken token)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        var hash = System.Security.Cryptography.SHA256.HashData(content);
        if (!_savedContent.TryGetValue(path, out var previous) && File.Exists(path))
            previous = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(path, token));
        if (previous is not null && hash.AsSpan().SequenceEqual(previous))
        {
            _savedContent[path] = hash;
            return;
        }
        var temporaryPath = path + ".tmp";
        await File.WriteAllBytesAsync(temporaryPath, content, token);
        File.Move(temporaryPath, path, overwrite: true);
        _savedContent[path] = hash;
    }
}
