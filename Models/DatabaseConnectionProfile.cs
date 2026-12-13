namespace CodeBadger.Models;

public enum DatabaseEngine
{
    SqlServer,
    AzureSql,
    MongoDb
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
}

public sealed class DatabaseQueryTab
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "Query 1";
    public string Text { get; set; } = string.Empty;
}

public sealed class DatabaseQueryResult
{
    public IReadOnlyList<string> Columns { get; init; } = [];
    public IReadOnlyList<IReadOnlyList<string?>> Rows { get; init; } = [];
    public string Message { get; init; } = string.Empty;
    public bool IsError { get; init; }
}
