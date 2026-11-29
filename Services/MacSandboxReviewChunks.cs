using System.Security.Cryptography;
using System.Text.Json;

namespace CodeBadger.Services;

/// <summary>Bounded diagnostic reassembly. No guest paths; never accepts a
/// partial stream. The original manifest is decoded separately after exit.</summary>
internal sealed class MacSandboxReviewChunks : IDisposable
{
    internal const int MaximumBytes = 16 * 1024 * 1024;
    private readonly MemoryStream _bytes = new();
    private int _sequence;
    public bool Complete { get; private set; }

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
            if (bytes.Length == 0 || bytes.Length > 65536 || _bytes.Length + bytes.Length > MaximumBytes)
                throw new InvalidDataException("Review stream exceeds diagnostic bound.");
            _bytes.Write(bytes);
            _sequence++;
        }
        else if (name == "review-complete")
        {
            if (!fields.SetEquals(["event", "chunks", "length", "sha256"]) || _sequence == 0 ||
                root.GetProperty("chunks").GetInt32() != _sequence || root.GetProperty("length").GetInt64() != _bytes.Length ||
                !Convert.ToHexString(SHA256.HashData(_bytes.GetBuffer().AsSpan(0, (int)_bytes.Length)))
                    .Equals(root.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Review completion length/hash mismatch.");
            Complete = true;
        }
        else throw new InvalidDataException("Unknown review stream event.");
    }

    public string DiagnosticEvent()
    {
        if (!Complete) throw new InvalidDataException("Review stream incomplete.");
        return JsonSerializer.Serialize(new { @event = "workspace-review", bodyBase64 = Convert.ToBase64String(_bytes.GetBuffer(), 0, (int)_bytes.Length) });
    }
    public void Dispose() => _bytes.Dispose();
}
