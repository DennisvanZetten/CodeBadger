using System.Text;
using System.Text.Json;

namespace CodeBadger.Services;

/// <summary>
/// Host-owned provider binding for future Mac VM sessions. Guest JSON cannot
/// select another model, endpoint, repository, key or approval outcome.
/// No process/socket session is enabled by this protocol handler.
/// </summary>
public sealed class MacSandboxProviderProtocol
{
    private readonly string _model;
    private readonly Func<string, CancellationToken, Task<string>> _complete;
    private int _requests;
    public const int MaximumRequestBytes = 4 * 1024 * 1024;
    public const int MaximumResponseBytes = 1024 * 1024;

    public MacSandboxProviderProtocol(Guid repositoryId, string repositoryPath, Uri configuredEndpoint,
        string model, string hostApiKey, SandboxNetworkBroker broker, SandboxApprovalService approvals)
        : this(model, (body, token) => broker.CompleteWithApprovalAsync(repositoryId, repositoryPath,
            configuredEndpoint, hostApiKey, body, approvals, token))
    {
        if (repositoryId == Guid.Empty || !Path.IsPathFullyQualified(repositoryPath))
            throw new ArgumentException("A host-bound repository is required.");
        if (!configuredEndpoint.IsAbsoluteUri || configuredEndpoint.Scheme != Uri.UriSchemeHttps || configuredEndpoint.Port != 443 ||
            !configuredEndpoint.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(configuredEndpoint.UserInfo) || !string.IsNullOrEmpty(configuredEndpoint.Query) ||
            !string.IsNullOrEmpty(configuredEndpoint.Fragment))
            throw new ArgumentException("A host-configured HTTPS completion endpoint is required.");
        if (string.IsNullOrWhiteSpace(hostApiKey) || hostApiKey.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException("A host-managed API key is required.");
    }

    internal MacSandboxProviderProtocol(string model, Func<string, CancellationToken, Task<string>> complete)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(char.IsControl))
            throw new ArgumentException("A host-configured model is required.");
        _model = model;
        _complete = complete;
    }

    public async Task<string> HandleAsync(string message, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.Increment(ref _requests) > 100) throw new UnauthorizedAccessException("Mac session provider quota exceeded.");
        if (Encoding.UTF8.GetByteCount(message) > MaximumRequestBytes) throw new InvalidDataException("Mac provider request exceeds its bound.");
        using var document = JsonDocument.Parse(message, new JsonDocumentOptions { MaxDepth = 64 });
        var root = document.RootElement;
        ExactFields(root, ["operation", "body"]);
        if (root.GetProperty("operation").ValueKind != JsonValueKind.String || root.GetProperty("operation").GetString() != "complete")
            throw new InvalidDataException("Only completion operations are permitted.");
        var body = root.GetProperty("body");
        UniqueFields(body);
        if (!body.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String || model.GetString() != _model)
            throw new UnauthorizedAccessException("The guest cannot change the host-selected model.");
        if (!body.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array ||
            !body.TryGetProperty("stream", out var stream) || stream.ValueKind != JsonValueKind.False)
            throw new InvalidDataException("A bounded non-streaming completion is required.");
        // Avoid caller-supplied authority/credentials even when the current
        // broker would ignore them. This protocol is not a generic HTTP proxy.
        foreach (string forbidden in new[] { "apiKey", "api_key", "headers", "url", "endpoint", "repositoryId", "repositoryPath", "approval" })
            if (body.TryGetProperty(forbidden, out _)) throw new UnauthorizedAccessException("Guest-supplied network authority is forbidden.");
        string response = await _complete(body.GetRawText(), token);
        token.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(response) > MaximumResponseBytes) throw new InvalidDataException("Mac provider response exceeds its bound.");
        using var parsed = JsonDocument.Parse(response, new JsonDocumentOptions { MaxDepth = 64 });
        UniqueFields(parsed.RootElement);
        string reply = JsonSerializer.Serialize(new { response = parsed.RootElement });
        if (Encoding.UTF8.GetByteCount(reply) > MaximumResponseBytes)
            throw new InvalidDataException("Framed Mac provider response exceeds its bound.");
        return reply;
    }

    private static HashSet<string> UniqueFields(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Provider protocol expects an object.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate provider fields are forbidden.");
        return names;
    }
    private static void ExactFields(JsonElement root, string[] expected)
    {
        if (!UniqueFields(root).SetEquals(expected)) throw new InvalidDataException("Unexpected provider protocol fields.");
    }
}
