using System.Security.Cryptography;
using System.Text.Json;

namespace CodeBadger.Services;

/// <summary>Host-owned completed-review persistence. Save only after confirmed
/// helper exit; loading does not apply edits or restart a sandbox.</summary>
public sealed class MacSandboxReviewStore(string privateDirectory)
{
    private const long MaximumRecordBytes = 2048L * 1024 * 1024 + 16 * 1024 * 1024;
    private const int MaximumMetadataBytes = 16 * 1024 * 1024;
    private const int MaximumLegacyRecordBytes = 24 * 1024 * 1024;
    private static readonly byte[] RecordMagic = "CBRREV02"u8.ToArray();
    internal Action<string>? PublicationCheckpoint { get; init; }
    public sealed record Summary(Guid Id, int ChangeCount, long ContentBytes);
    public sealed record Discovery(IReadOnlyList<Summary> Reviews, int UnavailableCount);
    private sealed record Item(string Path, string OriginalHash, string? UpdatedHash, byte[]? Content);
    private sealed record Record(int Schema, Guid RepositoryId, string RepositoryPath, SandboxWorkspace.Limits Limits, Item[] Changes);
    private sealed record StreamItem(string Path, string OriginalHash, string? UpdatedHash, long ContentLength);
    private sealed record StreamRecord(int Schema, Guid RepositoryId, string RepositoryPath, SandboxWorkspace.Limits Limits, StreamItem[] Changes);
    private sealed record SummaryData(Guid RepositoryId, string RepositoryPath, int ChangeCount, long ContentBytes);
    public Guid Save(Guid repositoryId, string repositoryPath, IReadOnlyList<SandboxWorkspace.FileChange> changes)
    {
        if (!OperatingSystem.IsMacCatalyst() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        ValidateRepository(repositoryId, repositoryPath);
        if (changes.Count == 0 || changes.Count > 10000) throw new InvalidDataException("Completed review requires bounded changes.");
        var limits = changes[0].Limits;
        limits.Validate();
        if (changes.Any(change => change.Limits != limits)) throw new InvalidDataException("Review limit mismatch.");
        var metadata = new StreamRecord(2, repositoryId, Path.GetFullPath(repositoryPath), limits,
            changes.Select(change => new StreamItem(change.RelativePath, change.OriginalSha256, change.UpdatedSha256, change.ContentLength)).ToArray());
        byte[] metadataBytes = JsonSerializer.SerializeToUtf8Bytes(metadata);
        if (metadataBytes.Length > MaximumMetadataBytes) throw new InvalidDataException("Review metadata exceeds its protocol bound.");
        using var recordBuffer = MacSandboxWorkspace.CreateReviewStagingStream(privateDirectory);
        recordBuffer.Write(RecordMagic);
        WriteUInt32(recordBuffer, (uint)metadataBytes.Length);
        recordBuffer.Write(metadataBytes);
        long total = 0;
        byte[] buffer = new byte[65536];
        foreach (var change in changes)
        {
            if (change.ContentLength > limits.FileBytes || (total += change.ContentLength) > limits.TotalBytes)
                throw new InvalidDataException("Durable review exceeds its configured workspace quota.");
            if (!change.Deleted)
            {
                using var content = change.OpenContentRead();
                long remaining = change.ContentLength;
                while (remaining > 0)
                {
                    int count = (int)Math.Min(buffer.Length, remaining);
                    content.ReadExactly(buffer.AsSpan(0, count));
                    recordBuffer.Write(buffer, 0, count);
                    remaining -= count;
                    if (recordBuffer.Length > MaximumRecordBytes) throw new InvalidDataException("Durable review exceeds its protocol storage bound.");
                }
            }
        }
        if (recordBuffer.Length > MaximumRecordBytes) throw new InvalidDataException("Durable review exceeds its protocol storage bound.");
        Guid id = Guid.NewGuid();
        recordBuffer.Position = 0;
        MacSandboxWorkspace.WriteReviewRecord(privateDirectory, Name(id), recordBuffer, MaximumRecordBytes, PublicationCheckpoint);
        return id;
    }

    private static void WriteUInt32(Stream output, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        output.Write(bytes);
    }

    public IReadOnlyList<SandboxWorkspace.FileChange> Load(Guid id, Guid repositoryId, string repositoryPath)
    {
        if (!OperatingSystem.IsMacCatalyst() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        ValidateRepository(repositoryId, repositoryPath);
        LoadedReview loaded = MacSandboxWorkspace.ReadReviewRecord(privateDirectory, Name(id), MaximumRecordBytes,
            stream => ReadReviewRecord(stream, repositoryId, repositoryPath, privateDirectory));
        return loaded.Changes;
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
                var record = MacSandboxWorkspace.ReadReviewRecord(privateDirectory, Name(id), MaximumRecordBytes, stream =>
                {
                    Span<byte> magic = stackalloc byte[8];
                    stream.ReadExactly(magic);
                    stream.Position = 0;
                    if (magic.SequenceEqual(RecordMagic))
                    {
                        var metadata = ReadStreamingMetadata(stream);
                        ValidateAndDrainStreaming(stream, metadata);
                        return new SummaryData(metadata.RepositoryId, metadata.RepositoryPath, metadata.Changes.Length,
                            metadata.Changes.Sum(change => change.ContentLength));
                    }
                    if (stream.Length > MaximumLegacyRecordBytes) throw new InvalidDataException("Legacy JSON review exceeds its compatibility bound.");
                    var legacy = Decode(stream);
                    return new SummaryData(legacy.RepositoryId, legacy.RepositoryPath,
                        legacy.Changes.Length, legacy.Changes.Sum(item => item.Content?.LongLength ?? 0));
                });
                if (record.RepositoryId == repositoryId && record.RepositoryPath == Path.GetFullPath(repositoryPath))
                    reviews.Add(new(id, record.ChangeCount, record.ContentBytes));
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
            Span<byte> magic = stackalloc byte[8];
            stream.ReadExactly(magic);
            stream.Position = 0;
            if (magic.SequenceEqual(RecordMagic))
            {
                var metadata = ReadStreamingMetadata(stream);
                if (metadata.RepositoryId != repositoryId || metadata.RepositoryPath != Path.GetFullPath(repositoryPath))
                    throw new UnauthorizedAccessException("Review belongs to another repository.");
                ValidateAndDrainStreaming(stream, metadata);
            }
            else
            {
                if (stream.Length > MaximumLegacyRecordBytes) throw new InvalidDataException("Legacy JSON review exceeds its compatibility bound.");
                Decode(stream, repositoryId, repositoryPath);
            }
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

    private static StreamRecord ReadStreamingMetadata(Stream stream)
    {
        Span<byte> magic = stackalloc byte[8];
        stream.ReadExactly(magic);
        if (!magic.SequenceEqual(RecordMagic)) throw new InvalidDataException("Unknown review record version.");
        Span<byte> lengthBytes = stackalloc byte[4];
        stream.ReadExactly(lengthBytes);
        uint metadataLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(lengthBytes);
        if (metadataLength is 0 or > MaximumMetadataBytes) throw new InvalidDataException("Review metadata length exceeds bounds.");
        byte[] metadata = new byte[checked((int)metadataLength)];
        stream.ReadExactly(metadata);
        using var document = JsonDocument.Parse(metadata, new JsonDocumentOptions { MaxDepth = 8 });
        RefuseDuplicateFields(document.RootElement);
        RequireFields(document.RootElement, ["Schema", "RepositoryId", "RepositoryPath", "Limits", "Changes"]);
        var record = JsonSerializer.Deserialize<StreamRecord>(metadata, new JsonSerializerOptions {
            MaxDepth = 8, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Review metadata invalid.");
        var limitsElement = document.RootElement.GetProperty("Limits");
        var limitFields = limitsElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        if (!(limitFields.SetEquals(["FileMb", "TotalMb"]) || limitFields.SetEquals(["FileMb", "TotalMb", "FileBytes", "TotalBytes"])))
            throw new InvalidDataException("Review limit fields are missing or unexpected.");
        if (limitsElement.TryGetProperty("FileBytes", out var fileBytes) && fileBytes.GetInt64() != record.Limits.FileBytes ||
            limitsElement.TryGetProperty("TotalBytes", out var totalBytes) && totalBytes.GetInt64() != record.Limits.TotalBytes)
            throw new InvalidDataException("Review byte limits do not match their configured MiB limits.");
        foreach (var item in document.RootElement.GetProperty("Changes").EnumerateArray())
            RequireFields(item, ["Path", "OriginalHash", "UpdatedHash", "ContentLength"]);
        ValidateStreamingMetadata(record);
        return record;
    }

    private sealed record LoadedReview(Guid RepositoryId, string RepositoryPath, SandboxWorkspace.Limits Limits,
        IReadOnlyList<SandboxWorkspace.FileChange> Changes);

    private static LoadedReview ReadReviewRecord(Stream stream, Guid repositoryId,
        string repositoryPath, string privateDirectory)
    {
        Span<byte> magic = stackalloc byte[8];
        stream.ReadExactly(magic);
        stream.Position = 0;
        if (!magic.SequenceEqual(RecordMagic))
        {
            if (stream.Length > MaximumLegacyRecordBytes) throw new InvalidDataException("Legacy JSON review exceeds its compatibility bound.");
            var legacy = Decode(stream, repositoryId, repositoryPath);
            return new(legacy.RepositoryId, legacy.RepositoryPath, legacy.Limits,
                legacy.Changes.Select(item => new SandboxWorkspace.FileChange(item.Path, item.OriginalHash, item.Content, legacy.Limits)).ToArray());
        }
        var metadata = ReadStreamingMetadata(stream);
        if (metadata.RepositoryId != repositoryId || metadata.RepositoryPath != Path.GetFullPath(repositoryPath))
            throw new UnauthorizedAccessException("Review belongs to another repository.");
        var changes = new List<SandboxWorkspace.FileChange>(metadata.Changes.Length);
        try
        {
            long total = 0;
            byte[] buffer = new byte[65536];
            foreach (var item in metadata.Changes)
            {
                if (item.UpdatedHash is null)
                {
                    if (item.ContentLength != 0) throw new InvalidDataException("Deletion has unexpected review content.");
                    changes.Add(new(item.Path, item.OriginalHash, null, metadata.Limits));
                    continue;
                }
                if (item.ContentLength <= 0 || item.ContentLength > metadata.Limits.FileBytes ||
                    checked(total += item.ContentLength) > metadata.Limits.TotalBytes)
                    throw new InvalidDataException("Durable review exceeds workspace limits.");
                var content = MacSandboxWorkspace.CreateReviewStagingStream(privateDirectory);
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long remaining = item.ContentLength;
                while (remaining > 0)
                {
                    int count = (int)Math.Min(buffer.Length, remaining);
                    stream.ReadExactly(buffer.AsSpan(0, count));
                    content.Write(buffer, 0, count);
                    digest.AppendData(buffer, 0, count);
                    remaining -= count;
                }
                string hash = Convert.ToHexString(digest.GetHashAndReset());
                if (!hash.Equals(item.UpdatedHash, StringComparison.OrdinalIgnoreCase))
                { content.Dispose(); throw new InvalidDataException("Durable review content hash mismatch."); }
                content.Flush(flushToDisk: true);
                changes.Add(new(item.Path, item.OriginalHash, content, 0, item.ContentLength, item.UpdatedHash, metadata.Limits));
            }
            if (stream.ReadByte() != -1) throw new InvalidDataException("Trailing durable review bytes.");
            return new LoadedReview(metadata.RepositoryId, metadata.RepositoryPath, metadata.Limits, changes.AsReadOnly());
        }
        catch
        {
            foreach (var change in changes) change.Dispose();
            throw;
        }
    }

    private static void ValidateAndDrainStreaming(Stream stream, StreamRecord metadata)
    {
        long total = 0;
        byte[] buffer = new byte[65536];
        foreach (var item in metadata.Changes)
        {
            if (item.UpdatedHash is null)
            {
                if (item.ContentLength != 0) throw new InvalidDataException("Deletion has unexpected content.");
                continue;
            }
            if (item.ContentLength <= 0 || item.ContentLength > metadata.Limits.FileBytes ||
                checked(total += item.ContentLength) > metadata.Limits.TotalBytes) throw new InvalidDataException("Review content exceeds workspace quota.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = item.ContentLength;
            while (remaining > 0)
            {
                int count = (int)Math.Min(buffer.Length, remaining);
                stream.ReadExactly(buffer.AsSpan(0, count));
                hash.AppendData(buffer, 0, count);
                remaining -= count;
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(item.UpdatedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Review content hash mismatch.");
        }
        if (stream.ReadByte() != -1) throw new InvalidDataException("Trailing durable review bytes.");
    }

    private static void ValidateStreamingMetadata(StreamRecord record)
    {
        if (record.Schema != 2 || record.Limits is null || record.Changes is null || record.Changes.Length is < 1 or > 10000)
            throw new InvalidDataException("Streaming review schema/count invalid.");
        record.Limits.Validate();
        ValidateRepository(record.RepositoryId, record.RepositoryPath);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var item in record.Changes)
        {
            if (item is null || !paths.Add(MacSandboxWorkspace.ValidateSelection(item.Path)) || !Hash(item.OriginalHash))
                throw new InvalidDataException("Invalid or duplicate streaming review path/hash.");
            if (item.UpdatedHash is null)
            {
                if (item.ContentLength != 0) throw new InvalidDataException("Deletion metadata/content mismatch.");
                continue;
            }
            if (!Hash(item.UpdatedHash) || item.ContentLength <= 0 || item.ContentLength > record.Limits.FileBytes ||
                checked(total += item.ContentLength) > record.Limits.TotalBytes)
                throw new InvalidDataException("Streaming review metadata exceeds workspace quotas.");
        }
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
