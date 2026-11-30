using System.Security.Cryptography;
using System.Text.Json;

namespace CodeBadger.Services;

/// <summary>Host-owned completed-review persistence. Save only after confirmed
/// helper exit; loading does not apply edits or restart a sandbox.</summary>
public sealed class MacSandboxReviewStore(string privateDirectory)
{
    // Stored per-file before/after content and JSON envelope are protocol-capped.
    private const int MaximumRecordBytes = int.MaxValue - 64 * 1024 * 1024;
    internal Action<string>? PublicationCheckpoint { get; init; }
    public sealed record Summary(Guid Id, int ChangeCount, long ContentBytes);
    public sealed record Discovery(IReadOnlyList<Summary> Reviews, int UnavailableCount);
    private sealed record Item(string Path, string OriginalHash, string? UpdatedHash, byte[]? Content);
    private sealed record Record(int Schema, Guid RepositoryId, string RepositoryPath, SandboxWorkspace.Limits Limits, Item[] Changes);
    public Guid Save(Guid repositoryId, string repositoryPath, IReadOnlyList<SandboxWorkspace.FileChange> changes)
    {
        if (!OperatingSystem.IsMacCatalyst() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        ValidateRepository(repositoryId, repositoryPath);
        if (changes.Count == 0 || changes.Count > 10000) throw new InvalidDataException("Completed review requires bounded changes.");
        var limits = changes[0].Limits;
        limits.Validate();
        if (changes.Any(change => change.Limits != limits)) throw new InvalidDataException("Review limit mismatch.");
        using var recordBuffer = MacSandboxWorkspace.CreateReviewStagingStream(privateDirectory);
        WriteUtf8(recordBuffer, "{\"Schema\":1,\"RepositoryId\":");
        WriteJsonValue(recordBuffer, repositoryId.ToString());
        WriteUtf8(recordBuffer, ",\"RepositoryPath\":");
        WriteJsonValue(recordBuffer, Path.GetFullPath(repositoryPath));
        WriteUtf8(recordBuffer, ",\"Limits\":");
        JsonSerializer.Serialize(recordBuffer, new { limits.FileMb, limits.TotalMb });
        WriteUtf8(recordBuffer, ",\"Changes\":[");
        long total = 0;
        byte[] buffer = new byte[48 * 1024]; // divisible by three for streaming base64
        for (int index = 0; index < changes.Count; index++)
        {
            var change = changes[index];
            if (change.ContentLength > limits.FileBytes || (total += change.ContentLength) > limits.TotalBytes)
                throw new InvalidDataException("Durable review exceeds its configured workspace quota.");
            if (index > 0) WriteUtf8(recordBuffer, ",");
            WriteUtf8(recordBuffer, "{\"Path\":"); WriteJsonValue(recordBuffer, change.RelativePath);
            WriteUtf8(recordBuffer, ",\"OriginalHash\":"); WriteJsonValue(recordBuffer, change.OriginalSha256);
            WriteUtf8(recordBuffer, ",\"UpdatedHash\":");
            if (change.UpdatedSha256 is null) WriteUtf8(recordBuffer, "null"); else WriteJsonValue(recordBuffer, change.UpdatedSha256);
            WriteUtf8(recordBuffer, ",\"Content\":");
            if (change.Deleted) WriteUtf8(recordBuffer, "null");
            else
            {
                WriteUtf8(recordBuffer, "\"");
                using var content = change.OpenContentRead();
                long remaining = change.ContentLength;
                while (remaining > 0)
                {
                    int count = (int)Math.Min(buffer.Length, remaining);
                    content.ReadExactly(buffer.AsSpan(0, count));
                    string encoded = Convert.ToBase64String(buffer, 0, count);
                    WriteUtf8(recordBuffer, encoded);
                    remaining -= count;
                    if (recordBuffer.Length > MaximumRecordBytes) throw new InvalidDataException("Durable review exceeds its protocol storage bound.");
                }
                WriteUtf8(recordBuffer, "\"");
            }
            WriteUtf8(recordBuffer, "}");
            if (recordBuffer.Length > MaximumRecordBytes) throw new InvalidDataException("Durable review exceeds its protocol storage bound.");
        }
        WriteUtf8(recordBuffer, "]}");
        if (recordBuffer.Length > MaximumRecordBytes) throw new InvalidDataException("Durable review exceeds its protocol storage bound.");
        Guid id = Guid.NewGuid();
        recordBuffer.Position = 0;
        MacSandboxWorkspace.WriteReviewRecord(privateDirectory, Name(id), recordBuffer, MaximumRecordBytes, PublicationCheckpoint);
        return id;
    }

    private static void WriteUtf8(Stream output, string text) => output.Write(System.Text.Encoding.UTF8.GetBytes(text));
    private static void WriteJsonValue(Stream output, string value)
    {
        output.Write(JsonSerializer.SerializeToUtf8Bytes(value));
    }

    public IReadOnlyList<SandboxWorkspace.FileChange> Load(Guid id, Guid repositoryId, string repositoryPath)
    {
        if (!OperatingSystem.IsMacCatalyst() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        ValidateRepository(repositoryId, repositoryPath);
        return MacSandboxWorkspace.ReadReviewRecord(privateDirectory, Name(id), MaximumRecordBytes, stream =>
        {
            var record = Decode(stream, repositoryId, repositoryPath);
            return record.Changes.Select(item => new SandboxWorkspace.FileChange(item.Path, item.OriginalHash, item.Content, record.Limits)).ToArray();
        });
    }

    public Discovery Discover(Guid repositoryId, string repositoryPath)
    {
        if (!OperatingSystem.IsMacCatalyst() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        ValidateRepository(repositoryId, repositoryPath);
        var reviews = new List<Summary>();
        int unavailable = 0;
        foreach (Guid id in MacSandboxWorkspace.ListReviewRecords(privateDirectory))
        {
            try
            {
                var record = MacSandboxWorkspace.ReadReviewRecord(privateDirectory, Name(id), MaximumRecordBytes, stream => Decode(stream));
                if (record.RepositoryId == repositoryId && record.RepositoryPath == Path.GetFullPath(repositoryPath))
                    reviews.Add(new(id, record.Changes.Length, record.Changes.Sum(item => item.Content?.LongLength ?? 0)));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
            { unavailable++; }
        }
        return new(reviews.AsReadOnly(), unavailable);
    }

    public void Discard(Guid id, Guid repositoryId, string repositoryPath)
    {
        if (!OperatingSystem.IsMacCatalyst() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        ValidateRepository(repositoryId, repositoryPath);
        var (size, hash) = MacSandboxWorkspace.ReadReviewRecord(privateDirectory, Name(id), MaximumRecordBytes, stream =>
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            long length = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) { digest.AppendData(buffer, 0, read); length += read; }
            stream.Position = 0;
            Decode(stream, repositoryId, repositoryPath);
            return (length, Convert.ToHexString(digest.GetHashAndReset()));
        });
        MacSandboxWorkspace.DeleteReviewRecord(privateDirectory, Name(id), size, hash);
    }

    private static Record Decode(Stream stream, Guid? repositoryId = null, string? repositoryPath = null)
    {
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
        RefuseDuplicateFields(document.RootElement);
        var root = document.RootElement;
        RequireFields(root, ["Schema", "RepositoryId", "RepositoryPath", "Limits", "Changes"]);
        RequireFields(root.GetProperty("Limits"), ["FileMb", "TotalMb"]);
        int schema = root.GetProperty("Schema").GetInt32();
        Guid repository = root.GetProperty("RepositoryId").GetGuid();
        string path = root.GetProperty("RepositoryPath").GetString()!;
        var limits = root.GetProperty("Limits").Deserialize<SandboxWorkspace.Limits>() ?? throw new InvalidDataException("Review limits missing.");
        var items = new List<Item>();
        long total = 0;
        foreach (var item in root.GetProperty("Changes").EnumerateArray())
        {
            RequireFields(item, ["Path", "OriginalHash", "UpdatedHash", "Content"]);
            string itemPath = item.GetProperty("Path").GetString()!;
            string originalHash = item.GetProperty("OriginalHash").GetString()!;
            JsonElement updated = item.GetProperty("UpdatedHash");
            string? updatedHash = updated.ValueKind == JsonValueKind.Null ? null : updated.GetString();
            JsonElement contentElement = item.GetProperty("Content");
            byte[]? content = contentElement.ValueKind == JsonValueKind.Null ? null : contentElement.GetBytesFromBase64();
            if (content is not null && (content.LongLength > limits.FileBytes || (total += content.LongLength) > limits.TotalBytes))
                throw new InvalidDataException("Review record exceeds workspace quota.");
            items.Add(new(itemPath, originalHash, updatedHash, content));
            if (items.Count > 10000) throw new InvalidDataException("Review record exceeds file count quota.");
        }
        var record = new Record(schema, repository, path, limits, items.ToArray());
        if (repositoryId is not null && (record.RepositoryId != repositoryId || record.RepositoryPath != Path.GetFullPath(repositoryPath!)))
            throw new UnauthorizedAccessException("Review belongs to another repository.");
        Validate(record);
        return record;
    }
    private static void RequireFields(JsonElement value, string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal).SetEquals(expected))
            throw new InvalidDataException("Review record has missing or unexpected fields.");
    }

    private static void Validate(Record record)
    {
        if (record.Schema != 1 || record.Changes is null || record.Limits is null || record.Changes.Length is < 1 or > 10000)
            throw new InvalidDataException("Review schema/count invalid.");
        if (record.Limits.FileMb is < 1 or > 512 || record.Limits.TotalMb is < 1 or > 2048)
            throw new InvalidDataException("Review limits invalid.");
        ValidateRepository(record.RepositoryId, record.RepositoryPath);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var item in record.Changes)
        {
            if (item is null || !paths.Add(MacSandboxWorkspace.ValidateSelection(item.Path)) || !Hash(item.OriginalHash))
                throw new InvalidDataException("Invalid or duplicate review path/hash.");
            if (item.Content is null) {
                if (item.UpdatedHash is not null) throw new InvalidDataException("Deletion content/hash mismatch.");
                continue;
            }
            if (item.Content.LongLength > record.Limits.FileBytes || (total += item.Content.LongLength) > record.Limits.TotalBytes ||
                !Hash(item.UpdatedHash) ||
                !Convert.ToHexString(SHA256.HashData(item.Content)).Equals(item.UpdatedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Review contents exceed bounds or hash mismatch.");
        }
    }
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static void RefuseDuplicateFields(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject()) {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate review record fields.");
                RefuseDuplicateFields(property.Value);
            }
        }
        else if (root.ValueKind == JsonValueKind.Array)
            foreach (var item in root.EnumerateArray()) RefuseDuplicateFields(item);
    }
    private static string Name(Guid id) => id != Guid.Empty ? "review-" + id.ToString("N") + ".json" : throw new ArgumentException("Review ID required.");
    private static void ValidateRepository(Guid id, string path)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("Host repository binding required.");
    }
}
