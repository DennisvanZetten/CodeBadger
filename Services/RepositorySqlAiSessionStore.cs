using System.Collections.Concurrent;

namespace CodeBadger.Services;

// The editor persists conversation snapshots separately; approved row values stay in memory only.
public sealed class RepositorySqlAiSessionStore
{
    private readonly ConcurrentDictionary<(Guid Repository, Guid Tab, Guid Profile, string Database), RepositorySqlAiSession> _sessions = new();
    internal event Action<Guid>? ConversationChanged;

    internal RepositorySqlAiSession Get(Guid repository, Guid tab, Guid profile, string database)
        => _sessions.GetOrAdd((repository, tab, profile, database), _ => new RepositorySqlAiSession());

    internal List<RepositorySqlAiConversationSnapshot> Snapshot(Guid repository, Guid tab)
        => _sessions.Where(entry => entry.Key.Repository == repository && entry.Key.Tab == tab)
            .Select(entry => new RepositorySqlAiConversationSnapshot
            {
                ProfileId = entry.Key.Profile,
                Database = entry.Key.Database,
                Sources = entry.Value.SelectedSources.ToList(),
                Messages = entry.Value.Conversation.Select(message => new RepositorySqlAiMessageSnapshot
                {
                    IsUser = message.IsUser, Text = message.Text, Query = message.Query
                }).ToList()
            }).Where(snapshot => snapshot.Messages.Count > 0 || snapshot.Sources.Count > 0).ToList();

    internal void Restore(Guid repository, Guid tab, IEnumerable<RepositorySqlAiConversationSnapshot> snapshots)
    {
        foreach (var snapshot in snapshots)
        {
            if (snapshot.ProfileId == Guid.Empty || snapshot.Messages is null) continue;
            var key = (repository, tab, snapshot.ProfileId, snapshot.Database ?? string.Empty);
            var restored = new RepositorySqlAiSession();
            restored.SelectedSources.UnionWith(snapshot.Sources ?? []);
            restored.Conversation.AddRange(snapshot.Messages.Select(message =>
                new SqlAiConversationMessage(message.IsUser, message.Text ?? string.Empty, message.Query ?? string.Empty)));
            _sessions.TryAdd(key, restored);
        }
    }

    public void RemoveTab(Guid repository, Guid tab)
    {
        foreach (var key in _sessions.Keys.Where(key => key.Repository == repository && key.Tab == tab))
            if (_sessions.TryRemove(key, out var session))
            {
                session.AccessVersion++;
                session.StopComparison();
            }
    }

    internal void NotifyConversationChanged(Guid repository) => ConversationChanged?.Invoke(repository);
}

public sealed class RepositorySqlAiSession
{
    public string Instruction { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
    public bool Generating => _activityDepth > 0;
    private int _activityDepth;
    internal SqlAiActivity Activity { get; private set; }
    internal bool ShowComparisonDetailsApproval { get; set; }
    internal ActivityLease BeginActivity(SqlAiActivity activity, bool root = false)
    {
        if (root && _activityDepth != 0) throw new InvalidOperationException("An AI request is already in progress.");
        _activityDepth++;
        SetActivity(activity);
        return new ActivityLease(this);
    }
    internal void SetActivity(SqlAiActivity activity)
    {
        Activity = activity;
        NotifyChanged();
    }
    internal sealed class ActivityLease(RepositorySqlAiSession session) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (--session._activityDepth == 0) session.Activity = SqlAiActivity.None;
            else session.Activity = SqlAiActivity.RequestingAi;
            session.NotifyChanged();
        }
    }
    public bool DataConsent { get; set; }
    internal SqlAiPendingDataRequest? PendingDataRequest { get; set; }
    public string AttachedFileName { get; set; } = string.Empty;
    public string AttachedFileContent { get; set; } = string.Empty;
    public string AiProvider { get; set; } = string.Empty;
    internal string ModelOverride { get; set; } = string.Empty;
    internal string ModelProvider { get; set; } = string.Empty;
    public List<string> PendingQuestions { get; set; } = [];
    public string ApprovedDataContext { get; set; } = string.Empty;
    internal List<SqlAiConversationMessage> Conversation { get; } = [];
    internal HashSet<SqlAiSourceKey> SelectedSources { get; } = [];
    // Explicit source-level permission is transient and never restored from disk.
    internal Dictionary<SqlAiSourceKey, string> AutomaticDataSources { get; } = [];
    internal Dictionary<(SqlAiSourceKey Source, string ObjectName), HashSet<string>> ApprovedDataScope { get; } = [];
    internal Dictionary<SqlAiSourceKey, string> ApprovedSourceIdentities { get; } = [];
    public int AutomaticReadsThisTurn { get; set; }
    public bool RequestDataDeclined { get; set; }
    internal SqlAiComparisonDetails? LastComparison { get; set; }
    internal int OversizeReplansThisTurn { get; set; }
    internal long AccessVersion { get; set; }
    internal CancellationTokenSource? ComparisonCancellation { get; set; }
    internal SqlAiLocalComparison.Progress? ComparisonProgress { get; set; }
    internal void StopComparison()
    {
        try { ComparisonCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }
    public event Action? Changed;
    public void NotifyChanged() => Changed?.Invoke();
}

internal enum SqlAiActivity { None, LoadingSchema, RequestingAi, ValidatingRequest, ReadingData, Comparing, Replanning }

internal sealed record SqlAiConversationMessage(bool IsUser, string Text, string Query = "");
public sealed record SqlAiSourceKey(Guid ProfileId, string Database)
{
    public string Id => ProfileId.ToString("N") + ":" + Database;
}
internal sealed record SqlAiValidatedObjectRequest(SqlAiSourceKey Source, string SourceIdentity, string ObjectName, List<string> Columns, string Reason);
internal sealed record SqlAiPendingDataRequest(List<SqlAiValidatedObjectRequest> Selections, string Provider, AiSqlComparisonPlan? Comparison = null);
internal sealed record SqlAiComparisonDetails(AiSqlComparisonPlan Plan, SqlAiLocalComparison.Result Result, long AccessVersion,
    string Provider, string LeftIdentity, string RightIdentity, IReadOnlyList<string>? LeftColumns = null, IReadOnlyList<string>? RightColumns = null);

public sealed class RepositorySqlAiConversationSnapshot
{
    public Guid ProfileId { get; set; }
    public string Database { get; set; } = string.Empty;
    public List<SqlAiSourceKey> Sources { get; set; } = [];
    public List<RepositorySqlAiMessageSnapshot> Messages { get; set; } = [];
}

public sealed class RepositorySqlAiMessageSnapshot
{
    public bool IsUser { get; set; }
    public string Text { get; set; } = string.Empty;
    public string Query { get; set; } = string.Empty;
}
