using System.Security.Cryptography;
using System.Text.Json;

namespace CodeBadger.Services;

/// <summary>Host-owned completed-review persistence. Save only after confirmed
/// helper exit; loading does not apply edits or restart a sandbox.</summary>
public sealed class MacSandboxReviewStore(string privateDirectory)
{
    private const int MaximumRecordBytes = 24 * 1024 * 1024;
    internal Action<string>? PublicationCheckpoint { get; init; }
    public sealed record Summary(Guid Id, int ChangeCount, long ContentBytes);
    public sealed record Discovery(IReadOnlyList<Summary> Reviews, int UnavailableCount);
    private sealed record Item(string Path, string OriginalHash, string? UpdatedHash, byte[]? Content);
    private sealed record Record(int Schema, Guid RepositoryId, string RepositoryPath, SandboxWorkspace.Limits Limits, Item[] Changes);
    public Guid Save(Guid repositoryId, string repositoryPath, IReadOnlyList<SandboxWorkspace.FileChange> changes)
    {
        ValidateRepository(repositoryId, repositoryPath);
        if (changes.Count == 0 || changes.Count > 10000) throw new InvalidDataException("Completed review requires bounded changes.");
        var limits = changes[0].Limits;
        if (changes.Any(change => change.Limits != limits)) throw new InvalidDataException("Review limit mismatch.");
        var record = new Record(1, repositoryId, Path.GetFullPath(repositoryPath), limits,
            changes.Select(change => new Item(change.RelativePath, change.OriginalSha256, change.UpdatedSha256,
                change.Deleted ? null : change.GetContent())).ToArray());
        Validate(record);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record);
        if (bytes.Length > MaximumRecordBytes) throw new InvalidDataException("Durable diagnostic review exceeds its bound.");
        Guid id = Guid.NewGuid();
        MacSandboxWorkspace.WriteReviewRecord(privateDirectory, Name(id), bytes, PublicationCheckpoint);
        return id;
    }

    public IReadOnlyList<SandboxWorkspace.FileChange> Load(Guid id, Guid repositoryId, string repositoryPath)
    {
        ValidateRepository(repositoryId, repositoryPath);
        byte[] bytes = MacSandboxWorkspace.ReadReviewRecord(privateDirectory, Name(id), MaximumRecordBytes);
        var record = Decode(bytes, repositoryId, repositoryPath);
        return record.Changes.Select(item => new SandboxWorkspace.FileChange(item.Path, item.OriginalHash, item.Content, record.Limits)).ToArray();
    }

    public Discovery Discover(Guid repositoryId, string repositoryPath)
    {
        ValidateRepository(repositoryId, repositoryPath);
        var reviews = new List<Summary>();
        int unavailable = 0;
        long bytesRead = 0;
        foreach (Guid id in MacSandboxWorkspace.ListReviewRecords(privateDirectory))
        {
            try
            {
                byte[] bytes = MacSandboxWorkspace.ReadReviewRecord(privateDirectory, Name(id), MaximumRecordBytes);
                if ((bytesRead += bytes.Length) > 64L * 1024 * 1024) throw new InvalidDataException("Review discovery exceeds its byte bound.");
                var record = Decode(bytes);
                if (record.RepositoryId == repositoryId && record.RepositoryPath == Path.GetFullPath(repositoryPath))
                    reviews.Add(new(id, record.Changes.Length, record.Changes.Sum(item => item.Content?.LongLength ?? 0)));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
            { unavailable++; }
            if (bytesRead > 64L * 1024 * 1024) throw new InvalidDataException("Review discovery exceeds its byte bound.");
        }
        return new(reviews.AsReadOnly(), unavailable);
    }

    public void Discard(Guid id, Guid repositoryId, string repositoryPath)
    {
        ValidateRepository(repositoryId, repositoryPath);
        byte[] bytes = MacSandboxWorkspace.ReadReviewRecord(privateDirectory, Name(id), MaximumRecordBytes);
        Decode(bytes, repositoryId, repositoryPath);
        MacSandboxWorkspace.DeleteReviewRecord(privateDirectory, Name(id), bytes);
    }

    private static Record Decode(byte[] bytes, Guid? repositoryId = null, string? repositoryPath = null)
    {
        using (var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 }))
            RefuseDuplicateFields(document.RootElement);
        var record = JsonSerializer.Deserialize<Record>(bytes, new JsonSerializerOptions {
            MaxDepth = 8, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Review record invalid.");
        if (repositoryId is not null && (record.RepositoryId != repositoryId || record.RepositoryPath != Path.GetFullPath(repositoryPath!)))
            throw new UnauthorizedAccessException("Review belongs to another repository.");
        Validate(record);
        return record;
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
                total > MacSandboxReviewChunks.MaximumBytes || !Hash(item.UpdatedHash) ||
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
