using System.Text.Json;
using CodeBadger.Models;
using Microsoft.Maui.Storage;
using MongoDB.Bson;
using MongoDB.Driver;
using Microsoft.Data.SqlClient;

namespace CodeBadger.Services;

public sealed class DatabaseWorkspaceService
{
    private const string CredentialsKey = "codebadger.database.credentials.v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, string> _volatileCredentials = [];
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

    public async Task<bool> SaveProfileAsync(DatabaseConnectionProfile profile, string password,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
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

    public async Task<IReadOnlyList<string>> GetDatabasesAsync(DatabaseConnectionProfile profile, string password,
        CancellationToken cancellationToken = default)
    {
        if (profile.Engine == DatabaseEngine.MongoDb)
        {
            var client = CreateMongoClient(profile, password);
            using var cursor = await client.ListDatabaseNamesAsync(cancellationToken);
            return await cursor.ToListAsync(cancellationToken);
        }

        await using var connection = new SqlConnection(BuildConnectionString(profile, password));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sys.databases WHERE database_id > 4 ORDER BY name";
        var databases = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            databases.Add(reader.GetString(0));
        return databases;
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
        await using var connection = new SqlConnection(BuildConnectionString(scopedProfile, password));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TABLE_SCHEMA + '.' + TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_SCHEMA, TABLE_NAME";
        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tables.Add(reader.GetString(0));
        return tables;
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
        await using var connection = new SqlConnection(BuildConnectionString(profile.ForDatabase(database), password));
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

    public async Task<DatabaseQueryResult> ExecuteAsync(DatabaseConnectionProfile profile, string password,
        string query, CancellationToken cancellationToken = default)
    {
        if (profile.Engine != DatabaseEngine.MongoDb)
        {
            await using var connection = new SqlConnection(BuildConnectionString(profile, password));
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = query;
            command.CommandTimeout = 60;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var columns = Enumerable.Range(0, Math.Min(reader.FieldCount, 100)).Select(reader.GetName).ToArray();
            var rows = new List<IReadOnlyList<string?>>();
            while (rows.Count < 500 && await reader.ReadAsync(cancellationToken))
            {
                var row = new string?[columns.Length];
                for (var index = 0; index < columns.Length; index++)
                {
                    var value = await reader.IsDBNullAsync(index, cancellationToken)
                        ? null : Convert.ToString(reader.GetValue(index), System.Globalization.CultureInfo.InvariantCulture);
                    row[index] = LimitCell(value);
                }
                rows.Add(row);
            }
            var message = rows.Count == 500 ? "Showing the first 500 rows." : $"{rows.Count} row(s).";
            return new DatabaseQueryResult { Columns = columns, Rows = rows, Message = message };
        }

        var (collectionName, filter, projection) = ParseMongoQuery(query);
        var mongoCollection = CreateMongoClient(profile, password).GetDatabase(profile.Database)
            .GetCollection<BsonDocument>(collectionName);
        var find = mongoCollection.Find(filter);
        var documents = projection is null
            ? await find.Limit(500).ToListAsync(cancellationToken)
            : await find.Project(projection).Limit(500).ToListAsync(cancellationToken);
        var mongoColumns = documents.SelectMany(document => document.Names).Distinct(StringComparer.Ordinal).Take(100).ToArray();
        var mongoRows = documents.Select(document => (IReadOnlyList<string?>)mongoColumns.Select(column =>
            document.TryGetValue(column, out var value) ? LimitCell(value.ToJson()) : null).ToArray()).ToArray();
        return new DatabaseQueryResult { Columns = mongoColumns, Rows = mongoRows, Message = $"{documents.Count} document(s); maximum 500." };
    }

    private static string? LimitCell(string? value) => value is { Length: > 10_000 } ? value[..10_000] + "…" : value;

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

    private static (string Collection, FilterDefinition<BsonDocument> Filter, ProjectionDefinition<BsonDocument, BsonDocument>? Projection) ParseMongoQuery(string query)
    {
        var text = query.Trim();
        var match = System.Text.RegularExpressions.Regex.Match(text,
            @"^(?:db\.)?(?<collection>[A-Za-z_][\w.-]*)\.(?:find|findOne)\s*\(\s*(?<filter>\{[^{}]*\})?\s*(?:,\s*(?<projection>\{[^{}]*\})\s*)?\)\s*;?$",
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success)
            throw new InvalidOperationException("MongoDB query syntax: db.collection.find({ filter })");
        var filterText = match.Groups["filter"].Value;
        var filter = string.IsNullOrWhiteSpace(filterText)
            ? new BsonDocument()
            : BsonDocument.Parse(filterText);
        var projectionText = match.Groups["projection"].Value;
        ProjectionDefinition<BsonDocument, BsonDocument>? projection = string.IsNullOrWhiteSpace(projectionText)
            ? null : BsonDocument.Parse(projectionText);
        return (match.Groups["collection"].Value, filter, projection);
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
