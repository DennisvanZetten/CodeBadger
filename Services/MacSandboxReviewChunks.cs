using System.Security.Cryptography;
using System.Text.Json;

namespace CodeBadger.Services;

/// <summary>Bounded diagnostic reassembly. No guest paths; never accepts a
/// partial stream. The original manifest is decoded separately after exit.</summary>
internal sealed class MacSandboxReviewChunks : IDisposable
{
    internal const long MaximumProtocolBytes = 2048L * 1024 * 1024 + 10000L * 4 + 20;
    private readonly Stream _bytes;
    private readonly long _maximumBytes;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private int _sequence;
    public bool Complete { get; private set; }

    internal MacSandboxReviewChunks(Stream? storage = null, long maximumBytes = MaximumProtocolBytes)
    {
        if (maximumBytes <= 0 || maximumBytes > MaximumProtocolBytes) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        _maximumBytes = maximumBytes;
        _bytes = storage ?? new MemoryStream();
        if (!_bytes.CanRead || !_bytes.CanWrite || !_bytes.CanSeek || _bytes.Length != 0)
            throw new ArgumentException("Empty read/write seekable review storage required.");
    }

    public void Accept(JsonElement root)
    {
        if (Complete || root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Review stream already closed or invalid.");
        var fields = new HashSet<string>();
        foreach (var property in root.EnumerateObject())
            if (!fields.Add(property.Name)) throw new InvalidDataException("Duplicate review stream field.");
        string? name = root.GetProperty("event").GetString();
        if (name == "review-chunk")
        {
            if (!fields.SetEquals(["event", "sequence", "bodyBase64"]) || root.GetProperty("sequence").GetInt32() != _sequence)
                throw new InvalidDataException("Missing, duplicate or reordered review chunk.");
            string encoded = root.GetProperty("bodyBase64").GetString() ?? throw new InvalidDataException("Review chunk required.");
            if (encoded.Length > 87384) throw new InvalidDataException("Oversized review chunk.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(encoded); }
            catch (FormatException error) { throw new InvalidDataException("Invalid chunk base64.", error); }
            if (bytes.Length == 0 || bytes.Length > 65536 || _bytes.Length + bytes.Length > _maximumBytes)
                throw new InvalidDataException("Review stream exceeds diagnostic bound.");
            _bytes.Write(bytes);
            _hash.AppendData(bytes);
            _sequence++;
        }
        else if (name == "review-complete")
        {
            if (!fields.SetEquals(["event", "chunks", "length", "sha256"]) || _sequence == 0 ||
                root.GetProperty("chunks").GetInt32() != _sequence || root.GetProperty("length").GetInt64() != _bytes.Length ||
                !Convert.ToHexString(_hash.GetHashAndReset())
                    .Equals(root.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Review completion length/hash mismatch.");
            Complete = true;
        }
        else throw new InvalidDataException("Unknown review stream event.");
    }

    public string DiagnosticEvent()
    {
        if (!Complete) throw new InvalidDataException("Review stream incomplete.");
        if (_bytes.Length > 1024 * 1024)
            throw new InvalidDataException("Review cannot be materialized into one JSON event; decode staged chunks instead.");
        _bytes.Position = 0;
        if (_bytes.Length > 1024 * 1024) throw new InvalidDataException("Large review cannot be encoded as a single JSON frame.");
        byte[] bytes = new byte[checked((int)_bytes.Length)];
        _bytes.ReadExactly(bytes);
        return JsonSerializer.Serialize(new { @event = "workspace-review", bodyBase64 = Convert.ToBase64String(bytes) });
    }
    internal async Task<IReadOnlyList<SandboxWorkspace.FileChange>> DecodeAsync(SandboxWorkspace.PreparedWorkspace workspace,
        string privateParent, CancellationToken token)
    {
        if (!Complete) throw new InvalidDataException("Review stream incomplete.");
        _bytes.Flush();
        _bytes.Position = 0;
        return await MacSandboxWorkspace.ReadReviewAsync(workspace, _bytes, token, privateParent);
    }
    public void Dispose() { _hash.Dispose(); _bytes.Dispose(); }
}
