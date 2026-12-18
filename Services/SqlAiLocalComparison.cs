using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MongoDB.Bson;

namespace CodeBadger.Services;

// Exact local comparison, never arbitrary AI-generated SQL. Only keys go to disk;
// approved row values are bounded in memory and discarded after the operation.
internal static class SqlAiLocalComparison
{
    internal sealed record Result(long LeftRows, long RightRows, long LeftMatched, long RightMatched,
        long LeftUnmatched, long RightUnmatched, long LeftNullKeys, long RightNullKeys, long LeftDuplicateKeys, long RightDuplicateKeys)
    {
        internal IReadOnlyList<string>? LeftOnlyKeys { get; init; }
        internal IReadOnlyList<string>? RightOnlyKeys { get; init; }
        public long ChangedRows { get; init; }
        internal RecordDifferences? Records { get; init; }
    }
    internal sealed record ChangedRecord(string?[] Left, string?[] Right);
    internal sealed record RecordDifferences(IReadOnlyList<string?[]> LeftOnly, IReadOnlyList<string?[]> RightOnly,
        IReadOnlyList<ChangedRecord> Changed);
    internal sealed record Fields(int LeftKeyCount, int RightKeyCount, int LeftFieldCount, int RightFieldCount,
        IReadOnlyList<(int Left, int Right)> Compared);
    internal enum Stage { ReadingLeft, ReadingRight, Indexing, Comparing }
    internal sealed record Progress(Stage Stage, long LeftRows, long RightRows);

    internal static async Task<Result> CompareAsync(string directory, IAsyncEnumerable<object?[]> left,
        IAsyncEnumerable<object?[]> right, CancellationToken cancellationToken = default, Action<Progress>? progress = null, Fields? fields = null)
    {
        if (fields is not null && (fields.LeftKeyCount <= 0 || fields.LeftKeyCount != fields.RightKeyCount ||
            fields.LeftKeyCount > fields.LeftFieldCount || fields.RightKeyCount > fields.RightFieldCount ||
            fields.Compared.Any(pair => pair.Left < 0 || pair.Left >= fields.LeftFieldCount || pair.Right < 0 || pair.Right >= fields.RightFieldCount)))
            throw new InvalidOperationException("Invalid comparison fields.");
        var leftValues = fields is null ? null : new Dictionary<string, string?[]>(StringComparer.Ordinal);
        var rightValues = fields is null ? null : new Dictionary<string, string?[]>(StringComparer.Ordinal);
        long valueCharacters = 0;
        void Retain(Dictionary<string, string?[]>? values, string? key, object?[] row)
        {
            if (values is null || key is null) return;
            var encoded = row.Select(value => value is null || value is DBNull ? null : Canonicalize(value)).ToArray();
            valueCharacters += key.Length + encoded.Sum(value => (value?.Length ?? 0) + 16) + 64;
            if (valueCharacters > 16000000 || values.Count >= 250000)
                throw new InvalidOperationException("The complete local row comparison exceeds the memory limit. No partial result was used. Request fewer fields.");
            values.TryAdd(key, encoded); // Duplicate counts are computed independently; details are withheld below.
        }
        SQLitePCL.Batteries_V2.Init();
        Directory.CreateDirectory(directory);
        var folder = Path.Combine(directory, "sql-ai-compare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        FileStream? lease = null;
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            lease = new FileStream(Path.Combine(folder, "lease"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            CleanupAbandoned(directory, folder);
            var path = Path.Combine(folder, "data.sqlite");
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
            await db.OpenAsync(cancellationToken);
            using var interrupt = cancellationToken.Register(() =>
            {
                try { SQLitePCL.raw.sqlite3_interrupt(db.Handle); }
                catch (ObjectDisposedException) { }
            });
            await using (var setup = db.CreateCommand())
            {
                setup.CommandText = "PRAGMA journal_mode=DELETE; CREATE TABLE l (k TEXT); CREATE TABLE r (k TEXT);";
                await setup.ExecuteNonQueryAsync(cancellationToken);
            }
            progress?.Invoke(new(Stage.ReadingLeft, 0, 0));
            var (leftRows, leftTypes) = await ImportAsync(db, "l", left, cancellationToken,
                count => progress?.Invoke(new(Stage.ReadingLeft, count, 0)), fields?.LeftKeyCount, fields?.LeftFieldCount,
                (key, row) => Retain(leftValues, key, row));
            progress?.Invoke(new(Stage.ReadingRight, leftRows, 0));
            var (rightRows, rightTypes) = await ImportAsync(db, "r", right, cancellationToken,
                count => progress?.Invoke(new(Stage.ReadingRight, leftRows, count)), fields?.RightKeyCount, fields?.RightFieldCount,
                (key, row) => Retain(rightValues, key, row));
            if (leftTypes.Count > 1 || rightTypes.Count > 1)
                throw new InvalidOperationException("Comparison keys contain mixed types. No comparison was performed.");
            if (leftTypes.Count > 0 && rightTypes.Count > 0 && !leftTypes.SetEquals(rightTypes))
                throw new InvalidOperationException("Comparison key types differ between sources. No comparison was performed.");
            await using var command = db.CreateCommand();
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Invoke(new(Stage.Indexing, leftRows, rightRows));
            command.CommandText = "CREATE INDEX li ON l(k); CREATE INDEX ri ON r(k);";
            await command.ExecuteNonQueryAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Invoke(new(Stage.Comparing, leftRows, rightRows));
            async Task<long> Scalar(string sql)
            {
                await using var cmd = db.CreateCommand();
                cancellationToken.ThrowIfCancellationRequested();
                cmd.CommandText = sql;
                return (long)(await cmd.ExecuteScalarAsync(cancellationToken) ?? 0L);
            }
            var leftMatched = await Scalar("SELECT COUNT(*) FROM l WHERE k IS NOT NULL AND EXISTS (SELECT 1 FROM r WHERE r.k=l.k)");
            var rightMatched = await Scalar("SELECT COUNT(*) FROM r WHERE k IS NOT NULL AND EXISTS (SELECT 1 FROM l WHERE l.k=r.k)");
            var leftNull = await Scalar("SELECT COUNT(*) FROM l WHERE k IS NULL");
            var rightNull = await Scalar("SELECT COUNT(*) FROM r WHERE k IS NULL");
            var leftDuplicates = await Scalar("SELECT COUNT(*) FROM (SELECT k FROM l WHERE k IS NOT NULL GROUP BY k HAVING COUNT(*)>1)");
            var rightDuplicates = await Scalar("SELECT COUNT(*) FROM (SELECT k FROM r WHERE k IS NOT NULL GROUP BY k HAVING COUNT(*)>1)");
            async Task<IReadOnlyList<string>?> ReadUnmatched(string own, string other)
            {
                // Preserve all differences or none; never expose a silently partial list.
                const int maxCount = 10000, maxChars = 1000000;
                await using var cmd = db.CreateCommand();
                cmd.CommandText = $"SELECT k FROM {own} WHERE k IS NOT NULL AND NOT EXISTS (SELECT 1 FROM {other} WHERE {other}.k={own}.k) ORDER BY k";
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                var keys = new List<string>();
                var length = 0;
                while (await reader.ReadAsync(cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = reader.GetString(0);
                    length += key.Length;
                    if (keys.Count >= maxCount || length > maxChars) return null;
                    keys.Add(key);
                }
                return keys;
            }
            var leftKeys = await ReadUnmatched("l", "r");
            var rightKeys = await ReadUnmatched("r", "l");
            long changedRows = 0;
            RecordDifferences? records = null;
            if (fields is not null && leftDuplicates == 0 && rightDuplicates == 0)
            {
                var changed = new List<ChangedRecord>();
                var leftOnly = new List<string?[]>();
                var rightOnly = new List<string?[]>();
                long detailCharacters = 0;
                var complete = true;
                void AddSize(params string?[][] rows)
                {
                    detailCharacters += rows.Sum(row => row.Sum(value => (value?.Length ?? 0) + 8));
                    if (detailCharacters > 1000000 || leftOnly.Count + rightOnly.Count + changed.Count >= 10000)
                    {
                        complete = false;
                        leftOnly.Clear(); rightOnly.Clear(); changed.Clear();
                    }
                }
                foreach (var (key, row) in leftValues!)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!rightValues!.TryGetValue(key, out var other))
                    {
                        if (complete) { AddSize(row); if (complete) leftOnly.Add(row); }
                    }
                    else if (fields.Compared.Any(pair => !string.Equals(row[pair.Left], other[pair.Right], StringComparison.Ordinal)))
                    {
                        changedRows++;
                        if (complete) { AddSize(row, other); if (complete) changed.Add(new(row, other)); }
                    }
                }
                foreach (var (key, row) in rightValues!)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!leftValues!.ContainsKey(key) && complete) { AddSize(row); if (complete) rightOnly.Add(row); }
                }
                if (complete) records = new(leftOnly, rightOnly, changed);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new(leftRows, rightRows, leftMatched, rightMatched, leftRows - leftMatched, rightRows - rightMatched,
                leftNull, rightNull, leftDuplicates, rightDuplicates) { LeftOnlyKeys = leftKeys, RightOnlyKeys = rightKeys,
                    ChangedRows = changedRows, Records = records };
        }
        catch (SqliteException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            // Only this operation's freshly generated directory is removed. SQLite pooling is disabled.
            lease?.Dispose();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    private static void CleanupAbandoned(string directory, string currentFolder)
    {
        foreach (var candidate in Directory.EnumerateDirectories(directory, "sql-ai-compare-*"))
        {
            if (candidate == currentFolder || (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0) continue;
            var name = Path.GetFileName(candidate);
            if (!Guid.TryParseExact(name["sql-ai-compare-".Length..], "N", out _)) continue;
            try
            {
                // Missing lease is not proof of ownership: never delete such directories.
                using var lease = new FileStream(Path.Combine(candidate, "lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                // Remove owned data while holding the exclusive lease; never delete another active comparison.
                var data = Path.Combine(candidate, "data.sqlite");
                foreach (var file in new[] { data, data + "-journal", data + "-wal", data + "-shm" })
                    if (File.Exists(file)) File.Delete(file);
                // Keep the lease file and directory: deleting them would race another process acquiring the lease.
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<(long Count, HashSet<string> Types)> ImportAsync(SqliteConnection db, string table, IAsyncEnumerable<object?[]> rows, CancellationToken token, Action<long> progress,
        int? keyCount, int? fieldCount, Action<string?, object?[]> retain)
    {
        await using var transaction = await db.BeginTransactionAsync(token);
        await using var insert = db.CreateCommand();
        insert.Transaction = (SqliteTransaction)transaction;
        insert.CommandText = $"INSERT INTO {table}(k) VALUES ($key)";
        var parameter = insert.Parameters.Add("$key", SqliteType.Text);
        long count = 0;
        var types = new HashSet<string>(StringComparer.Ordinal);
        var lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
        await foreach (var row in rows.WithCancellation(token))
        {
            token.ThrowIfCancellationRequested();
            if (fieldCount is not null && row.Length != fieldCount) throw new InvalidOperationException("Comparison row has an unexpected field count.");
            var keys = keyCount is null ? row : row.Take(keyCount.Value).ToArray();
            var key = EncodeKey(keys);
            if (key is not null)
            {
                types.Add(JsonSerializer.Serialize(keys.Select(value => Canonicalize(value).Split(':', 2)[0]).ToArray()));
                if (types.Count > 1) throw new InvalidOperationException("Comparison keys contain mixed types. No comparison was performed.");
            }
            retain(key, row);
            parameter.Value = key is not null ? key : DBNull.Value;
            await insert.ExecuteNonQueryAsync(token);
            count++;
            if (System.Diagnostics.Stopwatch.GetElapsedTime(lastReport) >= TimeSpan.FromMilliseconds(250))
            {
                progress(count);
                lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }
        await transaction.CommitAsync(token);
        progress(count);
        return (count, types);
    }

    internal static string? EncodeKey(object?[] values)
    {
        if (values.Length == 0) throw new InvalidOperationException("Comparison keys cannot be empty.");
        if (values.Any(value => value is null || value is DBNull)) return null;
        return JsonSerializer.Serialize(values.Select(Canonicalize).ToArray());
    }

    internal static string DescribeKeys(IReadOnlyList<string> encodedKeys)
    {
        // Each value retains its explicit type prefix; no numeric or ObjectId coercion.
        var rows = encodedKeys.Select(key => JsonSerializer.Deserialize<string[]>(key)
            ?? throw new InvalidOperationException("Invalid comparison key."));
        return JsonSerializer.Serialize(rows);
    }

    private static string Canonicalize(object? value) => value switch
    {
        string text => "s:" + text,
        byte[] bytes => "b:" + Convert.ToBase64String(bytes),
        Guid guid => "g:" + guid.ToString("D"),
        ObjectId id => "oid:" + id.ToString(),
        bool boolean => boolean ? "bool:1" : "bool:0",
        byte or short or int or long or decimal => "n:" + Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString("G29", CultureInfo.InvariantCulture),
        // Temporal key types are deliberately rejected: timezone and SQL datetime precision semantics differ.
        _ => throw new InvalidOperationException($"Unsupported comparison key type: {value?.GetType().Name}. No comparison was performed.")
    };
}
