namespace CodeBadger.Models;

public enum DatabaseEngine
{
    SqlServer,
    AzureSql,
    MongoDb
}

public enum AzureSqlAuthentication
{
    SqlPassword = 0,
    // Keep 1 for profiles previously saved with the Default option. This is now
    // mapped to interactive sign-in so those profiles launch a user login flow.
    MicrosoftEntraInteractive = 1,
    MicrosoftEntraDefault = 2
}

public enum DatabaseConnectionScope
{
    Unassigned,
    Repository,
    Group
}

public sealed class DatabaseConnectionProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public DatabaseEngine Engine { get; set; }
    public string Endpoint { get; set; } = string.Empty;
    public string Database { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public bool UseIntegratedSecurity { get; set; }
    public AzureSqlAuthentication AzureAuthentication { get; set; } = AzureSqlAuthentication.SqlPassword;
    public DatabaseConnectionScope Scope { get; set; }
    public Guid? RepositoryId { get; set; }
    public Guid? GroupId { get; set; }
    public string Folder { get; set; } = string.Empty;

    public DatabaseConnectionProfile ForDatabase(string database) => new()
    {
        Id = Id,
        Name = Name,
        Engine = Engine,
        Endpoint = Endpoint,
        Database = database,
        UserName = UserName,
        UseIntegratedSecurity = UseIntegratedSecurity,
        AzureAuthentication = AzureAuthentication,
        Scope = Scope,
        RepositoryId = RepositoryId,
        GroupId = GroupId,
        Folder = Folder
    };
}

public sealed record SqlAiAvailableSource(DatabaseConnectionProfile Profile, string Database);

public static class SqlAiSourceIdentity
{
    public static string Get(SqlAiAvailableSource source) => System.Text.Json.JsonSerializer.Serialize(new
    {
        source.Profile.Id, source.Profile.Engine, source.Profile.Endpoint, source.Profile.UserName,
        source.Profile.UseIntegratedSecurity, source.Profile.AzureAuthentication, source.Database
    });
}

public sealed class DatabaseQueryTab
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "Query 1";
    public string Text { get; set; } = string.Empty;
    public Guid? ConnectionProfileId { get; set; }
    public string Database { get; set; } = string.Empty;
    public string ConnectionEndpoint { get; set; } = string.Empty;
    public string InitialAiMessage { get; set; } = string.Empty;
    public bool IsJsonView { get; set; }
    public string? JsonContent { get; set; }
    public bool MongoJsonView { get; set; }
    public double QueryAreaHeightPercent { get; set; } = 55;
}

public sealed class DatabaseQueryResult
{
    public IReadOnlyList<string> Columns { get; init; } = [];
    public IReadOnlyList<IReadOnlyList<string?>> Rows { get; init; } = [];
    public IReadOnlyList<string> MongoDocuments { get; init; } = [];
    public string MongoCollectionName { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public bool IsError { get; init; }
}

public sealed class DatabaseEditableRow
{
    public Dictionary<string, string?> Values { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, object?> Keys { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, object?> OriginalValues { get; init; } = new(StringComparer.Ordinal);
}

public sealed class DatabaseEditableResult
{
    public IReadOnlyList<string> Columns { get; init; } = [];
    public IReadOnlyList<DatabaseEditableRow> Rows { get; init; } = [];
    public IReadOnlyList<string> KeyColumns { get; init; } = [];
    public IReadOnlyList<string> EditableColumns { get; init; } = [];
}
