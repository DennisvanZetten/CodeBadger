using System.Text.Json;
using CodeBadger.Models;
using Microsoft.Maui.Storage;
using MongoDB.Bson;
using MongoDB.Driver;
using Microsoft.Data.SqlClient;
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;

namespace CodeBadger.Services;

public sealed class DatabaseWorkspaceService
{
    private const string CredentialsKey = "codebadger.database.credentials.v1";
    private readonly Microsoft.Extensions.Logging.ILogger<DatabaseWorkspaceService> _logger;
    private readonly LauncherSettingsService _settingsService;
    private bool _rememberAzureSqlSignIn;

    public DatabaseWorkspaceService(Microsoft.Extensions.Logging.ILogger<DatabaseWorkspaceService> logger, LauncherSettingsService settingsService)
    {
        _logger = logger;
        _settingsService = settingsService;
    }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, string> _volatileCredentials = [];
    private readonly ConcurrentDictionary<(Guid Id, string Endpoint, string UserName), AzureSqlTokenSession> _azureSqlSessions = new();
    private bool _secureStorageUnavailable;
    private static string ProfilesPath => Path.Combine(FileSystem.AppDataDirectory, "database-connections.json");
    private static string LocalCredentialsPath => Path.Combine(FileSystem.AppDataDirectory, "database-credentials.json");

    public async Task<IReadOnlyList<DatabaseConnectionProfile>> LoadProfilesAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var json = File.Exists(ProfilesPath) ? await File.ReadAllTextAsync(ProfilesPath, cancellationToken) : null;
            return string.IsNullOrWhiteSpace(json)
                ? []
                : JsonSerializer.Deserialize<List<DatabaseConnectionProfile>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<DatabaseConnectionProfile>> LoadProfilesAsync(Guid repositoryId, Guid? groupId,
        CancellationToken cancellationToken = default)
    {
        var profiles = await LoadProfilesAsync(cancellationToken);
        return profiles.Where(profile => profile.Scope switch
        {
            DatabaseConnectionScope.Repository => profile.RepositoryId == repositoryId,
            DatabaseConnectionScope.Group => groupId is not null && profile.GroupId == groupId,
            _ => false
        }).ToArray();
    }

    public async Task<bool> SaveProfileAsync(DatabaseConnectionProfile profile, string password,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ForgetAzureSqlProfile(profile.Id);
            var profiles = await LoadProfilesCoreAsync(cancellationToken);
            var existingIndex = profiles.FindIndex(item => item.Id == profile.Id);
            if (existingIndex >= 0)
                profiles[existingIndex] = profile;
            else
                profiles.Add(profile);
            Directory.CreateDirectory(FileSystem.AppDataDirectory);
            await File.WriteAllTextAsync(ProfilesPath, JsonSerializer.Serialize(profiles, JsonOptions), cancellationToken);

            if (string.IsNullOrEmpty(password))
            {
                _volatileCredentials.Remove(profile.Id);
                if (!_secureStorageUnavailable)
                {
                    try
                    {
                        var credentials = await LoadCredentialsCoreAsync();
                        credentials.Remove(profile.Id);
                        await SecureStorage.Default.SetAsync(CredentialsKey, JsonSerializer.Serialize(credentials, JsonOptions));
                    }
                    catch
                    {
                        _secureStorageUnavailable = true;
                    }
                }
                return !_secureStorageUnavailable;
            }

            try
            {
                if (_secureStorageUnavailable)
                    throw new InvalidOperationException("Secure credential storage is unavailable.");
                var credentials = await LoadCredentialsCoreAsync();
                credentials[profile.Id] = password;
                await SecureStorage.Default.SetAsync(CredentialsKey, JsonSerializer.Serialize(credentials, JsonOptions));
                var fallbackCredentials = await LoadLocalCredentialsAsync(cancellationToken);
                fallbackCredentials.Remove(profile.Id);
                await WriteLocalCredentialsAsync(fallbackCredentials, cancellationToken);
                _volatileCredentials.Remove(profile.Id);
                return true;
            }
            catch
            {
                _secureStorageUnavailable = true;
                var credentials = await LoadLocalCredentialsAsync(cancellationToken);
                credentials[profile.Id] = password;
                await WriteLocalCredentialsAsync(credentials, cancellationToken);
                _volatileCredentials.Remove(profile.Id);
                return false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> GetPasswordAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        var settings = await _settingsService.LoadAsync();
        if (_rememberAzureSqlSignIn != settings.RememberAzureSqlSignIn)
        {
            _azureSqlSessions.Clear();
            _rememberAzureSqlSignIn = settings.RememberAzureSqlSignIn;
        }
        await _gate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                if (_secureStorageUnavailable)
                {
                    var fallbackCredentials = await LoadLocalCredentialsAsync(cancellationToken);
                    return fallbackCredentials.GetValueOrDefault(profileId) ?? _volatileCredentials.GetValueOrDefault(profileId) ?? string.Empty;
                }
                var credentials = await LoadCredentialsCoreAsync();
                if (credentials.TryGetValue(profileId, out var password))
                    return password;
                var localCredentials = await LoadLocalCredentialsAsync(cancellationToken);
                return localCredentials.GetValueOrDefault(profileId) ?? _volatileCredentials.GetValueOrDefault(profileId) ?? string.Empty;
            }
            catch
            {
                _secureStorageUnavailable = true;
                var credentials = await LoadLocalCredentialsAsync(cancellationToken);
                return credentials.GetValueOrDefault(profileId) ?? _volatileCredentials.GetValueOrDefault(profileId) ?? string.Empty;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        ForgetAzureSqlProfile(profileId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var profiles = await LoadProfilesCoreAsync(cancellationToken);
            profiles.RemoveAll(profile => profile.Id == profileId);
            await File.WriteAllTextAsync(ProfilesPath, JsonSerializer.Serialize(profiles, JsonOptions), cancellationToken);
            _volatileCredentials.Remove(profileId);
            var localCredentials = await LoadLocalCredentialsAsync(cancellationToken);
            localCredentials.Remove(profileId);
            await WriteLocalCredentialsAsync(localCredentials, cancellationToken);
            if (!_secureStorageUnavailable)
            {
                try
                {
                    var credentials = await LoadCredentialsCoreAsync();
                    credentials.Remove(profileId);
                    await SecureStorage.Default.SetAsync(CredentialsKey, JsonSerializer.Serialize(credentials, JsonOptions));
                    await WriteLocalCredentialsAsync(credentials, cancellationToken);
                }
                catch
                {
                    _secureStorageUnavailable = true;
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ForgetAzureSqlProfile(Guid profileId)
    {
        foreach (var key in _azureSqlSessions.Keys)
            if (key.Id == profileId) _azureSqlSessions.TryRemove(key, out _);
    }

    public static string BuildConnectionString(DatabaseConnectionProfile profile, string password)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = profile.Endpoint,
            InitialCatalog = profile.Database,
            ConnectTimeout = 15,
            Encrypt = true,
            TrustServerCertificate = false,
            ApplicationName = "CodeBadger SQL Editor"
        };
        if (profile.Engine == DatabaseEngine.AzureSql &&
            profile.AzureAuthentication is AzureSqlAuthentication.MicrosoftEntraInteractive or AzureSqlAuthentication.MicrosoftEntraDefault)
        {
            builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryInteractive;
            if (!string.IsNullOrWhiteSpace(profile.UserName))
                builder.UserID = profile.UserName;
            return builder.ConnectionString;
        }
        builder.IntegratedSecurity = profile.UseIntegratedSecurity;
        if (!profile.UseIntegratedSecurity)
        {
            builder.UserID = profile.UserName;
            builder.Password = password;
        }
        return builder.ConnectionString;
    }

    private SqlConnection CreateSqlConnection(DatabaseConnectionProfile profile, string password)
    {
        if (profile.Engine != DatabaseEngine.AzureSql ||
            profile.AzureAuthentication is not (AzureSqlAuthentication.MicrosoftEntraInteractive or AzureSqlAuthentication.MicrosoftEntraDefault))
            return new SqlConnection(BuildConnectionString(profile, password));

        // The callback must be stable for a profile so pooled connections cannot
        // be reused under a different identity. It receives the server's actual
        // authority and resource rather than guessing the Azure cloud or tenant.
        var key = (profile.Id, profile.Endpoint.Trim().ToUpperInvariant(), profile.UserName.Trim().ToUpperInvariant());
        var session = _azureSqlSessions.GetOrAdd(key, _ => new AzureSqlTokenSession(profile.UserName,
            _rememberAzureSqlSignIn
                ? new AzureSqlPersistentAuthenticationProvider(profile.Id, profile.Endpoint, profile.UserName, _logger)
                : SqlAuthenticationProvider.GetProvider(SqlAuthenticationMethod.ActiveDirectoryInteractive)
                    ?? throw new InvalidOperationException("Microsoft Entra interactive authentication is unavailable.")));
        var builder = new SqlConnectionStringBuilder(BuildConnectionString(profile, password));
        builder.Remove("Authentication");
        return new SqlConnection(builder.ConnectionString) { AccessTokenCallback = session.Callback };
    }

    public async Task<IReadOnlyList<string>> GetDatabasesAsync(DatabaseConnectionProfile profile, string password,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (profile.Engine == DatabaseEngine.MongoDb)
            {
                var client = CreateMongoClient(profile, password);
                using var cursor = await client.ListDatabaseNamesAsync(cancellationToken);
                return await cursor.ToListAsync(cancellationToken);
            }

            await using var connection = CreateSqlConnection(profile, password);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sys.databases WHERE database_id > 4 ORDER BY name";
            var databases = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                databases.Add(reader.GetString(0));
            return databases;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Could not retrieve databases for profile '{profile.Name}' ({profile.Engine}) at '{profile.Endpoint}', database '{profile.Database}'. See the inner exception for provider details.",
                exception);
        }
    }

    public async Task<IReadOnlyList<string>> GetObjectsAsync(DatabaseConnectionProfile profile, string password,
        string database, CancellationToken cancellationToken = default)
    {
        if (profile.Engine == DatabaseEngine.MongoDb)
        {
            var client = CreateMongoClient(profile, password);
            using var cursor = await client.GetDatabase(database).ListCollectionNamesAsync(
                options: null, cancellationToken: cancellationToken);
            return await cursor.ToListAsync(cancellationToken);
        }

        var scopedProfile = profile.ForDatabase(database);
        await using var connection = CreateSqlConnection(scopedProfile, password);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TABLE_SCHEMA + '.' + TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_SCHEMA, TABLE_NAME";
        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tables.Add(reader.GetString(0));
        return tables;
    }

    public async Task<string> GetAiSchemaContextAsync(DatabaseConnectionProfile profile, string password,
        string database, CancellationToken cancellationToken = default)
    {
        const int maximumObjects = 30;
        const int maximumCharacters = 16000;
        var objects = await GetObjectsAsync(profile, password, database, cancellationToken);
        var context = new System.Text.StringBuilder();
        context.AppendLine($"Schema objects (up to {maximumObjects}):");

        foreach (var objectName in objects.Take(maximumObjects))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var details = await GetObjectPropertiesAsync(profile, password, database, objectName, cancellationToken);
            foreach (var detail in details)
            {
                if (context.Length + detail.Length + Environment.NewLine.Length > maximumCharacters)
                {
                    context.AppendLine("[Schema context truncated]");
                    return context.ToString();
                }
                context.AppendLine(detail);
            }
            context.AppendLine();
        }

        if (objects.Count > maximumObjects)
            context.AppendLine($"[Showing {maximumObjects} of {objects.Count} objects]");
        return context.ToString();
    }

    internal async Task<string> ReadAiDataAsync(DatabaseConnectionProfile profile, string password, string database,
        IReadOnlyDictionary<string, IReadOnlyList<string>> selections, int maximumCharacters, CancellationToken cancellationToken = default)
    {
        var availableObjects = await GetObjectsAsync(profile, password, database, cancellationToken);
        var output = new AiSqlDataContextLimit(maximumCharacters);
        foreach (var (objectName, requestedColumns) in selections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!availableObjects.Contains(objectName, StringComparer.Ordinal))
                throw new InvalidOperationException($"The requested object '{objectName}' is not available in the connected database.");

            var availableColumns = await GetColumnsAsync(profile, password, database, objectName, cancellationToken);
            if (requestedColumns.Any(column => !availableColumns.Contains(column, StringComparer.Ordinal)))
                throw new InvalidOperationException($"The request includes an unavailable column in '{objectName}'.");

            output.AppendLine($"Object: {objectName}");
            output.AppendLine($"Requested columns: {string.Join(", ", requestedColumns)}");
            output.AppendLine("Rows:");
            if (profile.Engine == DatabaseEngine.MongoDb)
            {
                var projection = new BsonDocument { ["_id"] = 0 };
                foreach (var column in requestedColumns)
                    projection[column] = 1;
                using var cursor = await CreateMongoClient(profile, password).GetDatabase(database)
                    .GetCollection<BsonDocument>(objectName)
                    .Find(FilterDefinition<BsonDocument>.Empty)
                    .Project<BsonDocument>(projection)
                    .ToCursorAsync(cancellationToken);
                var count = 0;
                while (await cursor.MoveNextAsync(cancellationToken))
                {
                    foreach (var document in cursor.Current)
                    {
                        var bounded = new BsonDocument();
                        foreach (var column in requestedColumns)
                        {
                            if (!document.TryGetValue(column, out var value)) continue;
                            bounded[column] = value;
                        }
                        output.AppendLine(bounded.ToJson());
                        count++;
                    }
                }
                if (count == 0) output.AppendLine("(no rows)");
            }
            else
            {
                var parts = objectName.Split('.', 2);
                var quote = (string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
                var columns = requestedColumns.Select(quote).ToArray();
                await using var connection = CreateSqlConnection(profile.ForDatabase(database), password);
                await connection.OpenAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT {string.Join(", ", columns)} FROM {quote(parts[0])}.{quote(parts[1])}";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var count = 0;
                while (await reader.ReadAsync(cancellationToken))
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        if (await reader.IsDBNullAsync(i, cancellationToken))
                            row[reader.GetName(i)] = null;
                        else
                        {
                            var value = reader.GetValue(i);
                            row[reader.GetName(i)] = value is byte[] bytes
                                ? Convert.ToBase64String(bytes)
                                : Convert.ToString(value, CultureInfo.InvariantCulture);
                        }
                    }
                    output.AppendLine(JsonSerializer.Serialize(row));
                    count++;
                }
                if (count == 0) output.AppendLine("(no rows)");
            }
            output.AppendLine(string.Empty);
        }
        return output.ToString();
    }

    internal async IAsyncEnumerable<object?[]> ReadComparisonKeysAsync(DatabaseConnectionProfile profile, string password,
        string database, string objectName, IReadOnlyList<string> columns,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var objects = await GetObjectsAsync(profile, password, database, cancellationToken);
        if (!objects.Contains(objectName, StringComparer.Ordinal)) throw new InvalidOperationException("The comparison table is unavailable.");
        if (profile.Engine == DatabaseEngine.MongoDb)
        {
            if (columns.Count == 0 || columns.Any(column => !SqlAiMongoComparisonKeys.IsValidField(column)))
                throw new InvalidOperationException("Only top-level MongoDB fields can be compared.");
            var collection = CreateMongoClient(profile, password).GetDatabase(database).GetCollection<BsonDocument>(objectName);
            var projection = new BsonDocument();
            foreach (var column in columns) projection[column] = 1;
            if (!columns.Contains("_id", StringComparer.Ordinal)) projection["_id"] = 0;
            using var cursor = await collection.Find(FilterDefinition<BsonDocument>.Empty)
                .Project<BsonDocument>(projection).ToCursorAsync(cancellationToken);
            while (await cursor.MoveNextAsync(cancellationToken))
                foreach (var document in cursor.Current)
                    yield return SqlAiMongoComparisonKeys.Extract(document, columns);
            yield break;
        }
        var availableColumns = await GetColumnsAsync(profile, password, database, objectName, cancellationToken);
        if (columns.Count == 0 || columns.Any(column => !availableColumns.Contains(column, StringComparer.Ordinal)))
            throw new InvalidOperationException("The comparison key is unavailable.");
        var parts = objectName.Split('.', 2);
        if (parts.Length != 2) throw new InvalidOperationException("Invalid table name.");
        static string Quote(string value) => "[" + value.Replace("]", "]]", StringComparison.Ordinal) + "]";
        await using var connection = CreateSqlConnection(profile.ForDatabase(database), password);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {string.Join(", ", columns.Select(Quote))} FROM {Quote(parts[0])}.{Quote(parts[1])}";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new object?[columns.Count];
            for (var i = 0; i < row.Length; i++) row[i] = await reader.IsDBNullAsync(i, cancellationToken) ? null : reader.GetValue(i);
            yield return row;
        }
    }

    internal async Task<bool> MongoFieldExistsAsync(DatabaseConnectionProfile profile, string password, string database,
        string collectionName, string field, CancellationToken cancellationToken = default)
    {
        if (!SqlAiMongoComparisonKeys.IsValidField(field)) return false;
        var collection = CreateMongoClient(profile, password).GetDatabase(database).GetCollection<BsonDocument>(collectionName);
        return await collection.Find(Builders<BsonDocument>.Filter.Exists(field)).Limit(1).AnyAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetColumnsAsync(DatabaseConnectionProfile profile, string password,
        string database, string objectName, CancellationToken cancellationToken = default)
    {
        if (profile.Engine == DatabaseEngine.MongoDb)
        {
            var client = CreateMongoClient(profile, password);
            var collection = client.GetDatabase(database).GetCollection<BsonDocument>(objectName);
            using var cursor = await collection.Find(FilterDefinition<BsonDocument>.Empty)
                .Limit(1).ToCursorAsync(cancellationToken);
            if (!await cursor.MoveNextAsync(cancellationToken)) return [];
            return cursor.Current.SelectMany(document => document.Names).Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal).ToArray();
        }

        var parts = objectName.Split('.', 2);
        if (parts.Length != 2) return [];
        await using var connection = CreateSqlConnection(profile.ForDatabase(database), password);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY ORDINAL_POSITION";
        command.Parameters.AddWithValue("@schema", parts[0]);
        command.Parameters.AddWithValue("@table", parts[1]);
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) columns.Add(reader.GetString(0));
        return columns;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetAutocompleteSchemaAsync(
        DatabaseConnectionProfile profile, string password, string database, CancellationToken cancellationToken = default)
    {
        if (profile.Engine == DatabaseEngine.MongoDb)
        {
            var collections = await GetObjectsAsync(profile, password, database, cancellationToken);
            var schema = new ConcurrentDictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var collection in collections)
                schema[collection] = [];
            await Parallel.ForEachAsync(collections.Take(30), new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = 4
            }, async (collection, token) =>
            {
                var fields = await GetColumnsAsync(profile, password, database, collection, token);
                schema[collection] = fields;
            });
            return schema;
        }

        await using var connection = CreateSqlConnection(profile.ForDatabase(database), password);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT c.TABLE_SCHEMA, c.TABLE_NAME, c.COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS c JOIN INFORMATION_SCHEMA.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME WHERE t.TABLE_TYPE = 'BASE TABLE' ORDER BY c.TABLE_SCHEMA, c.TABLE_NAME, c.ORDINAL_POSITION";
        var columnsByTable = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var table = $"{reader.GetString(0)}.{reader.GetString(1)}";
            if (!columnsByTable.TryGetValue(table, out var columns))
                columnsByTable[table] = columns = [];
            columns.Add(reader.GetString(2));
        }
        return columnsByTable.ToDictionary(pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<string>> GetObjectPropertiesAsync(DatabaseConnectionProfile profile, string password,
        string database, string objectName, CancellationToken cancellationToken = default)
    {
        if (profile.Engine == DatabaseEngine.MongoDb)
        {
            var client = CreateMongoClient(profile, password);
            var collection = client.GetDatabase(database).GetCollection<BsonDocument>(objectName);
            var count = await collection.EstimatedDocumentCountAsync(cancellationToken: cancellationToken);
            using var cursor = await collection.Find(FilterDefinition<BsonDocument>.Empty).Limit(10).ToCursorAsync(cancellationToken);
            var samples = new List<string>();
            while (await cursor.MoveNextAsync(cancellationToken))
                samples.AddRange(cursor.Current.SelectMany(document => document.Names).Distinct(StringComparer.Ordinal));
            return [$"Collection: {objectName}", $"Estimated documents: {count}",
                $"Sample fields: {string.Join(", ", samples.Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal))}"];
        }

        var parts = objectName.Split('.', 2);
        if (parts.Length != 2) return [$"Table: {objectName}"];
        await using var connection = CreateSqlConnection(profile.ForDatabase(database), password);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT c.COLUMN_NAME, c.DATA_TYPE, c.IS_NULLABLE, c.CHARACTER_MAXIMUM_LENGTH, CASE WHEN pk.COLUMN_NAME IS NULL THEN 0 ELSE 1 END FROM INFORMATION_SCHEMA.COLUMNS c LEFT JOIN (SELECT ku.COLUMN_NAME FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE ku ON ku.CONSTRAINT_NAME = tc.CONSTRAINT_NAME AND ku.TABLE_SCHEMA = tc.TABLE_SCHEMA AND ku.TABLE_NAME = tc.TABLE_NAME WHERE tc.CONSTRAINT_TYPE = 'PRIMARY KEY' AND ku.TABLE_SCHEMA = @schema AND ku.TABLE_NAME = @table) pk ON pk.COLUMN_NAME = c.COLUMN_NAME WHERE c.TABLE_SCHEMA = @schema AND c.TABLE_NAME = @table ORDER BY c.ORDINAL_POSITION";
        command.Parameters.AddWithValue("@schema", parts[0]);
        command.Parameters.AddWithValue("@table", parts[1]);
        var details = new List<string> { $"Table: {objectName}" };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var length = reader.IsDBNull(3) ? string.Empty : reader.GetInt32(3) == -1 ? "(max)" : $"({reader.GetInt32(3)})";
            details.Add($"{reader.GetString(0)} — {reader.GetString(1)}{length}, {(reader.GetString(2) == "YES" ? "NULL" : "NOT NULL")}{(reader.GetInt32(4) == 1 ? ", PRIMARY KEY" : string.Empty)}");
        }
        return details;
    }

    public async Task<DatabaseEditableResult> GetEditableRowsAsync(DatabaseConnectionProfile profile, string password,
        string database, string objectName, int limit = 200, CancellationToken cancellationToken = default)
    {
        if (profile.Engine == DatabaseEngine.MongoDb)
        {
            var client = CreateMongoClient(profile, password);
            var documents = await client.GetDatabase(database).GetCollection<BsonDocument>(objectName)
                .Find(FilterDefinition<BsonDocument>.Empty).Limit(Math.Clamp(limit, 1, 200)).ToListAsync(cancellationToken);
            var mongoColumns = documents.SelectMany(document => document.Names).Distinct(StringComparer.Ordinal).ToArray();
            if (!mongoColumns.Contains("_id", StringComparer.Ordinal)) mongoColumns = ["_id", .. mongoColumns];
            var editableMongoTypes = new HashSet<BsonType>
            {
                BsonType.String, BsonType.Int32, BsonType.Int64, BsonType.Double, BsonType.Decimal128,
                BsonType.Boolean, BsonType.DateTime, BsonType.ObjectId, BsonType.Null
            };
            return new DatabaseEditableResult
            {
                Columns = mongoColumns,
                KeyColumns = ["_id"],
                EditableColumns = mongoColumns.Where(column => column != "_id" && documents.All(document =>
                    !document.TryGetValue(column, out var value) || editableMongoTypes.Contains(value.BsonType))).ToArray(),
                Rows = documents.Select(document => new DatabaseEditableRow
                {
                    Keys = document.TryGetValue("_id", out var id) ? new Dictionary<string, object?> { ["_id"] = id.DeepClone() } : [],
                    OriginalValues = document.ToDictionary(element => element.Name, element => (object?)element.Value.DeepClone(), StringComparer.Ordinal),
                    Values = mongoColumns.ToDictionary(column => column,
                        column => document.TryGetValue(column, out var value) ? FormatMongoEditableValue(value) : null, StringComparer.Ordinal)
                }).ToArray()
            };
        }

        var parts = objectName.Split('.', 2);
        if (parts.Length != 2) throw new InvalidOperationException("A SQL table must use schema.table format.");
        await using var connection = CreateSqlConnection(profile.ForDatabase(database), password);
        await connection.OpenAsync(cancellationToken);
        await using var keyCommand = connection.CreateCommand();
        keyCommand.CommandText = "SELECT ku.COLUMN_NAME FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE ku ON ku.CONSTRAINT_NAME = tc.CONSTRAINT_NAME AND ku.TABLE_SCHEMA = tc.TABLE_SCHEMA AND ku.TABLE_NAME = tc.TABLE_NAME WHERE tc.CONSTRAINT_TYPE = 'PRIMARY KEY' AND ku.TABLE_SCHEMA = @schema AND ku.TABLE_NAME = @table ORDER BY ku.ORDINAL_POSITION";
        keyCommand.Parameters.AddWithValue("@schema", parts[0]);
        keyCommand.Parameters.AddWithValue("@table", parts[1]);
        var keyColumns = new List<string>();
        await using (var keyReader = await keyCommand.ExecuteReaderAsync(cancellationToken))
            while (await keyReader.ReadAsync(cancellationToken)) keyColumns.Add(keyReader.GetString(0));
        if (keyColumns.Count == 0)
            throw new InvalidOperationException("This table has no primary key, so rows cannot be edited safely.");

        await using var editableCommand = connection.CreateCommand();
        editableCommand.CommandText = "SELECT c.name FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @schema AND t.name = @table AND c.is_identity = 0 AND c.is_computed = 0";
        editableCommand.Parameters.AddWithValue("@schema", parts[0]);
        editableCommand.Parameters.AddWithValue("@table", parts[1]);
        var editableColumns = new HashSet<string>(StringComparer.Ordinal);
        await using (var editableReader = await editableCommand.ExecuteReaderAsync(cancellationToken))
            while (await editableReader.ReadAsync(cancellationToken)) editableColumns.Add(editableReader.GetString(0));

        var quotedTable = $"[{parts[0].Replace("]", "]]", StringComparison.Ordinal)}].[{parts[1].Replace("]", "]]", StringComparison.Ordinal)}]";
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT TOP (@limit) * FROM {quotedTable}";
        command.Parameters.Add("@limit", SqlDbType.Int).Value = Math.Clamp(limit, 1, 200);
        var rows = new List<DatabaseEditableRow>();
        var columns = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            columns.AddRange(Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            while (await reader.ReadAsync(cancellationToken))
            {
                var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var column in columns)
                    values[column] = await reader.IsDBNullAsync(reader.GetOrdinal(column), cancellationToken) ? null : Convert.ToString(reader.GetValue(reader.GetOrdinal(column)), CultureInfo.InvariantCulture);
                var keys = keyColumns.ToDictionary(column => column, column => reader.GetValue(reader.GetOrdinal(column)), StringComparer.Ordinal);
                rows.Add(new DatabaseEditableRow { Values = values, Keys = keys });
            }
        }
        return new DatabaseEditableResult
        {
            Columns = columns,
            KeyColumns = keyColumns,
            EditableColumns = columns.Where(column => editableColumns.Contains(column) && !keyColumns.Contains(column, StringComparer.Ordinal)).ToArray(),
            Rows = rows
        };
    }

    public async Task<int> UpdateRowAsync(DatabaseConnectionProfile profile, string password, string database,
        string objectName, DatabaseEditableRow row, IReadOnlyDictionary<string, string?> changes,
        CancellationToken cancellationToken = default)
    {
        if (changes.Count == 0) return 0;
        if (profile.Engine == DatabaseEngine.MongoDb)
        {
            if (!row.Keys.TryGetValue("_id", out var rawId) || rawId is not BsonValue id)
                throw new InvalidOperationException("The document has no _id and cannot be updated safely.");
            var updates = new BsonDocument();
            foreach (var (name, value) in changes)
            {
                if (name == "_id") continue;
                var original = row.OriginalValues.GetValueOrDefault(name) as BsonValue;
                updates[name] = original is BsonString
                    ? value is null ? BsonNull.Value : BsonString.Create(value)
                    : ParseMongoEditableValue(value, original);
            }
            if (updates.ElementCount == 0) return 0;
            UpdateDefinition<BsonDocument> update = new BsonDocument("$set", updates);
            var result = await CreateMongoClient(profile, password).GetDatabase(database).GetCollection<BsonDocument>(objectName)
                .UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_id", id), update, cancellationToken: cancellationToken);
            return (int)result.ModifiedCount;
        }

        var parts = objectName.Split('.', 2);
        if (parts.Length != 2) throw new InvalidOperationException("A SQL table must use schema.table format.");
        await using var connection = CreateSqlConnection(profile.ForDatabase(database), password);
        await connection.OpenAsync(cancellationToken);
        var quote = (string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
        await using var typeCommand = connection.CreateCommand();
        typeCommand.CommandText = "SELECT c.name, TYPE_NAME(c.system_type_id) FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @schema AND t.name = @table AND c.is_identity = 0 AND c.is_computed = 0";
        typeCommand.Parameters.AddWithValue("@schema", parts[0]);
        typeCommand.Parameters.AddWithValue("@table", parts[1]);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var typeReader = await typeCommand.ExecuteReaderAsync(cancellationToken))
            while (await typeReader.ReadAsync(cancellationToken)) types[typeReader.GetString(0)] = typeReader.GetString(1);
        if (changes.Keys.Any(column => !types.ContainsKey(column)))
            throw new InvalidOperationException("One or more changed columns cannot be updated (for example, a key, identity, or computed column).");
        var assignments = changes.Keys.Select((column, index) => $"{quote(column)} = @value{index}").ToArray();
        var predicates = row.Keys.Keys.Select((column, index) => $"{quote(column)} = @key{index}").ToArray();
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {quote(parts[0])}.{quote(parts[1])} SET {string.Join(", ", assignments)} WHERE {string.Join(" AND ", predicates)}";
        var i = 0;
        foreach (var (column, value) in changes)
        {
            var converted = ConvertSqlEditableValue(value, types.GetValueOrDefault(column, string.Empty));
            command.Parameters.AddWithValue($"@value{i++}", converted);
        }
        i = 0;
        foreach (var (column, value) in row.Keys)
            command.Parameters.AddWithValue($"@key{i++}", value ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DatabaseQueryResult> ExecuteAsync(DatabaseConnectionProfile profile, string password,
        string query, CancellationToken cancellationToken = default)
    {
        if (profile.Engine == DatabaseEngine.MongoDb)
        {
            var createCollection = System.Text.RegularExpressions.Regex.Match(query.Trim(),
                "^db\\.([A-Za-z_][\\w.-]*)\\.createCollection\\(\\s*['\\\"]([A-Za-z_][\\w.-]*)['\\\"]\\s*\\)\\s*;?$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (createCollection.Success)
            {
                await CreateMongoClient(profile, password).GetDatabase(profile.Database)
                    .CreateCollectionAsync(createCollection.Groups[2].Value, cancellationToken: cancellationToken);
                return new DatabaseQueryResult { Message = $"Collection '{createCollection.Groups[2].Value}' created." };
            }
        }
        if (profile.Engine != DatabaseEngine.MongoDb)
        {
            await using var connection = CreateSqlConnection(profile, password);
            // A manually executed query owns its physical connection. On Stop it
            // must be closed, not returned to the pool with work still pending.
            var connectionSettings = new SqlConnectionStringBuilder(connection.ConnectionString) { Pooling = false };
            connection.ConnectionString = connectionSettings.ConnectionString;
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = query;
            command.CommandTimeout = 60;
            // Closing this dedicated connection is the fallback if the server or
            // provider does not promptly honor the command's attention request.
            using var closeRegistration = cancellationToken.Register(() =>
            {
                try { connection.Close(); }
                catch (Exception) { /* The execution path reports provider errors. */ }
            });
            using var cancellationRegistration = cancellationToken.Register(() =>
            {
                // Do not let a blocked Cancel callback prevent the connection's
                // close callback from running.
                _ = Task.Run(() =>
                {
                    try { command.Cancel(); }
                    catch (Exception) { /* The command may already be disposed. */ }
                });
            });
            cancellationToken.ThrowIfCancellationRequested();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var result = await DatabaseResultReader.ReadAsync(reader, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        var parsedQuery = MongoQueryDiagnostics.ParseSupportedQuery(query);
        var (collectionName, filter, projection, findOne, limit) =
            (parsedQuery.Collection, (FilterDefinition<BsonDocument>)parsedQuery.Filter,
                (ProjectionDefinition<BsonDocument, BsonDocument>?)parsedQuery.Projection, parsedQuery.FindOne, parsedQuery.Limit);
        var mongoCollection = CreateMongoClient(profile, password).GetDatabase(profile.Database)
            .GetCollection<BsonDocument>(collectionName);
        var find = mongoCollection.Find(filter);
        if (findOne) find = find.Limit(1);
        else if (limit > 0) find = find.Limit(limit);
        var documents = projection is null
            ? await find.ToListAsync(cancellationToken)
            : await find.Project(projection).ToListAsync(cancellationToken);
        var mongoColumns = documents.SelectMany(document => document.Names).Distinct(StringComparer.Ordinal).ToArray();
        var mongoRows = documents.Select(document => (IReadOnlyList<string?>)mongoColumns.Select(column =>
            document.TryGetValue(column, out var value) ? value.ToJson() : null).ToArray()).ToArray();
        return new DatabaseQueryResult
        {
            Columns = mongoColumns,
            Rows = mongoRows,
            MongoDocuments = documents.Select(document => document.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { Indent = true })).ToArray(),
            MongoCollectionName = collectionName,
            Message = $"{documents.Count} document(s)."
        };
    }

    public async Task<string?> ReplaceMongoDocumentAsync(DatabaseConnectionProfile profile, string password,
        string database, string collectionName, string originalJson, string replacementJson,
        CancellationToken cancellationToken = default)
    {
        var original = BsonDocument.Parse(originalJson);
        var replacement = BsonDocument.Parse(replacementJson);
        if (!original.TryGetValue("_id", out var id))
            throw new InvalidOperationException("The MongoDB document has no _id and cannot be safely replaced.");
        if (replacement.TryGetValue("_id", out var replacementId) && !replacementId.Equals(id))
            throw new InvalidOperationException("The MongoDB document _id cannot be changed.");
        var collection = CreateMongoClient(profile, password).GetDatabase(database)
            .GetCollection<BsonDocument>(collectionName);
        var existing = await collection.Find(new BsonDocument("_id", id)).FirstOrDefaultAsync(cancellationToken);
        if (existing is null) return null;

        // Results may have been generated from a projection. Apply only changes
        // made to fields visible in the result so hidden fields are not discarded.
        foreach (var element in original)
        {
            if (element.Name == "_id") continue;
            if (!replacement.TryGetValue(element.Name, out var updatedValue))
                existing.Remove(element.Name);
            else if (!element.Value.Equals(updatedValue))
                existing[element.Name] = updatedValue;
        }
        foreach (var element in replacement)
        {
            if (element.Name != "_id" && !original.Contains(element.Name))
                existing[element.Name] = element.Value;
        }

        await collection.ReplaceOneAsync(new BsonDocument("_id", id), existing, cancellationToken: cancellationToken);
        return existing.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { Indent = true });
    }

    public async Task<bool> DeleteMongoDocumentAsync(DatabaseConnectionProfile profile, string password,
        string database, string collectionName, string documentJson,
        CancellationToken cancellationToken = default)
    {
        var document = BsonDocument.Parse(documentJson);
        if (!document.TryGetValue("_id", out var id))
            throw new InvalidOperationException("The MongoDB document has no _id and cannot be safely deleted.");

        var result = await CreateMongoClient(profile, password).GetDatabase(database)
            .GetCollection<BsonDocument>(collectionName)
            .DeleteOneAsync(new BsonDocument("_id", id), cancellationToken);
        return result.DeletedCount > 0;
    }

    public async Task<string> InsertMongoDocumentAsync(DatabaseConnectionProfile profile, string password,
        string database, string collectionName, string documentJson,
        CancellationToken cancellationToken = default)
    {
        var document = BsonDocument.Parse(documentJson);
        document.Remove("_id");
        await CreateMongoClient(profile, password).GetDatabase(database)
            .GetCollection<BsonDocument>(collectionName)
            .InsertOneAsync(document, cancellationToken: cancellationToken);
        return document.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { Indent = true });
    }

    public static string CloneMongoDocumentJson(string documentJson)
    {
        var document = BsonDocument.Parse(documentJson);
        document.Remove("_id");
        return document.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { Indent = true });
    }

    private static MongoClient CreateMongoClient(DatabaseConnectionProfile profile, string password)
    {
        var endpoint = profile.Endpoint.Trim();
        if (!endpoint.StartsWith("mongodb://", StringComparison.OrdinalIgnoreCase) &&
            !endpoint.StartsWith("mongodb+srv://", StringComparison.OrdinalIgnoreCase))
            endpoint = "mongodb://" + endpoint;
        var builder = new MongoUrlBuilder(endpoint);
        if (!string.IsNullOrWhiteSpace(profile.UserName))
        {
            builder.Username = profile.UserName;
            builder.Password = password;
        }
        return new MongoClient(builder.ToMongoUrl());
    }

    private static BsonValue ParseMongoEditableValue(string? value, BsonValue? original)
    {
        if (value is null) return BsonNull.Value;
        return original?.BsonType switch
        {
            BsonType.Int32 => BsonInt32.Create(int.Parse(value, CultureInfo.InvariantCulture)),
            BsonType.Int64 => BsonInt64.Create(long.Parse(value, CultureInfo.InvariantCulture)),
            BsonType.Double => BsonDouble.Create(double.Parse(value, CultureInfo.InvariantCulture)),
            BsonType.Decimal128 => BsonDecimal128.Create(Decimal128.Parse(value)),
            BsonType.Boolean => BsonBoolean.Create(bool.Parse(value)),
            BsonType.DateTime => BsonDateTime.Create(DateTime.Parse(value, CultureInfo.InvariantCulture)),
            BsonType.ObjectId => BsonObjectId.Create(ObjectId.Parse(value)),
            BsonType.String => BsonString.Create(value),
            BsonType.Null or null => BsonNull.Value,
            _ => throw new InvalidOperationException("This MongoDB field type cannot be edited in the grid.")
        };
    }

    private static string FormatMongoEditableValue(BsonValue value) => value.BsonType switch
    {
        BsonType.String => value.AsString,
        BsonType.DateTime => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        BsonType.ObjectId => value.AsObjectId.ToString(),
        BsonType.Int32 => value.AsInt32.ToString(CultureInfo.InvariantCulture),
        BsonType.Int64 => value.AsInt64.ToString(CultureInfo.InvariantCulture),
        BsonType.Double => value.AsDouble.ToString("R", CultureInfo.InvariantCulture),
        BsonType.Decimal128 => value.AsDecimal128.ToString(),
        BsonType.Boolean => value.AsBoolean.ToString(),
        BsonType.Null => null!,
        _ => value.ToJson()
    };

    private static object ConvertSqlEditableValue(string? value, string dataType)
    {
        if (value is null) return DBNull.Value;
        return dataType.ToLowerInvariant() switch
        {
            "int" => int.Parse(value, CultureInfo.InvariantCulture),
            "bigint" => long.Parse(value, CultureInfo.InvariantCulture),
            "smallint" => short.Parse(value, CultureInfo.InvariantCulture),
            "tinyint" => byte.Parse(value, CultureInfo.InvariantCulture),
            "bit" => bool.Parse(value),
            "decimal" or "numeric" or "money" or "smallmoney" => decimal.Parse(value, CultureInfo.InvariantCulture),
            "float" => double.Parse(value, CultureInfo.InvariantCulture),
            "real" => float.Parse(value, CultureInfo.InvariantCulture),
            "uniqueidentifier" => Guid.Parse(value),
            "date" => DateOnly.Parse(value, CultureInfo.InvariantCulture),
            "datetime" or "datetime2" or "smalldatetime" => DateTime.Parse(value, CultureInfo.InvariantCulture),
            "datetimeoffset" => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture),
            "time" => TimeSpan.Parse(value, CultureInfo.InvariantCulture),
            _ => value
        };
    }

    private static async Task<List<DatabaseConnectionProfile>> LoadProfilesCoreAsync(CancellationToken cancellationToken)
    {
        var json = File.Exists(ProfilesPath) ? await File.ReadAllTextAsync(ProfilesPath, cancellationToken) : null;
        return string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<List<DatabaseConnectionProfile>>(json, JsonOptions) ?? [];
    }

    private static async Task<Dictionary<Guid, string>> LoadCredentialsCoreAsync()
    {
        var json = await SecureStorage.Default.GetAsync(CredentialsKey);
        return string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<Dictionary<Guid, string>>(json, JsonOptions) ?? [];
    }

    private static async Task<Dictionary<Guid, string>> LoadLocalCredentialsAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(LocalCredentialsPath))
            return [];
        var json = await File.ReadAllTextAsync(LocalCredentialsPath, cancellationToken);
        return string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<Dictionary<Guid, string>>(json, JsonOptions) ?? [];
    }

    private static async Task WriteLocalCredentialsAsync(Dictionary<Guid, string> credentials,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(FileSystem.AppDataDirectory);
        var temporaryPath = LocalCredentialsPath + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(credentials, JsonOptions), cancellationToken);
        File.Move(temporaryPath, LocalCredentialsPath, overwrite: true);
    }
}
