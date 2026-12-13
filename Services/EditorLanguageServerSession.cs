using System.Text.Json;

namespace CodeBadger.Services;

/// <summary>Tracks an editor buffer and synchronizes it with one LSP server.</summary>
public sealed class EditorLanguageServerSession : IAsyncDisposable
{
    private readonly EditorLanguageServerConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly string _uri;
    private readonly string _language;
    private string? _text;
    private int _version;
    private bool _open;
    private bool _supportsPull;
    private int _syncKind;
    private bool _disposed;
    private bool _failed;
    private readonly bool _immutableSnapshot;

    public event Action<int, IReadOnlyList<EditorLanguageServerDiagnostic>>? Diagnostics;
    public Task Completion => _connection.Completion;

    private EditorLanguageServerSession(EditorLanguageServerConnection connection, string filePath, string language, bool immutableSnapshot)
    {
        _connection = connection;
        _uri = new Uri(Path.GetFullPath(filePath)).AbsoluteUri;
        _language = language;
        _immutableSnapshot = immutableSnapshot;
        _connection.Notification += OnNotification;
    }

    public static async Task<EditorLanguageServerSession> StartAsync(EditorLanguageServerConnection connection,
        string workspacePath, string filePath, string language, CancellationToken cancellationToken = default,
        object? initializationOptions = null, bool immutableSnapshot = false, bool pullDiagnostics = true)
    {
        var session = new EditorLanguageServerSession(connection, filePath, language, immutableSnapshot);
        try
        {
            var rootUri = new Uri(Path.GetFullPath(workspacePath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).AbsoluteUri;
            var response = await connection.RequestAsync("initialize", new
            {
                processId = Environment.ProcessId,
                rootUri,
                initializationOptions,
                workspaceFolders = new[] { new { uri = rootUri, name = Path.GetFileName(Path.GetFullPath(workspacePath)) } },
                capabilities = new
                {
                    general = new { positionEncodings = new[] { "utf-16" } },
                    workspace = new { configuration = true },
                    textDocument = pullDiagnostics
                        ? (object)new { publishDiagnostics = new { versionSupport = true }, diagnostic = new { dynamicRegistration = false } }
                        : new { publishDiagnostics = new { versionSupport = true } }
                }
            }, cancellationToken);
            if (!response.TryGetProperty("capabilities", out var capabilities) || capabilities.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Language server did not provide capabilities.");
            if (capabilities.TryGetProperty("positionEncoding", out var encoding) && encoding.ValueKind == JsonValueKind.String && encoding.GetString() != "utf-16")
                throw new InvalidDataException("Language server selected an unsupported position encoding.");
            session._supportsPull = capabilities.TryGetProperty("diagnosticProvider", out var provider) && provider.ValueKind is JsonValueKind.Object or JsonValueKind.True;
            if (capabilities.TryGetProperty("textDocumentSync", out var sync))
            {
                if (sync.ValueKind == JsonValueKind.Number && sync.TryGetInt32(out var syncValue)) session._syncKind = syncValue;
                else if (sync.ValueKind == JsonValueKind.Object && sync.TryGetProperty("change", out var change) && change.ValueKind == JsonValueKind.Number && change.TryGetInt32(out var changeValue)) session._syncKind = changeValue;
            }
            await connection.NotifyAsync("initialized", new { }, cancellationToken);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>Returns the monotonically increasing LSP document version.</summary>
    public async Task<int> UpdateAsync(string text, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("Language-server document synchronization failed; restart the session.");
            int version;
            bool wasOpen;
            lock (_stateGate)
            {
                if (_open && _text == text) return _version;
                wasOpen = _open;
                if (wasOpen && _immutableSnapshot)
                    throw new InvalidOperationException("An immutable language-server snapshot cannot be updated.");
                version = checked(++_version);
                _text = text;
                _open = true;
            }
            try
            {
                if (!wasOpen)
                    await _connection.NotifyAsync("textDocument/didOpen", new { textDocument = new { uri = _uri, languageId = _language, version, text } }, cancellationToken);
                else if (_syncKind != 0)
                {
                    // A full replacement is legal for both full and incremental sync.
                    await _connection.NotifyAsync("textDocument/didChange", new { textDocument = new { uri = _uri, version }, contentChanges = new[] { new { text } } }, cancellationToken);
                }
                else throw new InvalidOperationException("Language server does not support document changes.");
            }
            catch
            {
                // A failed write leaves the synchronization state unknown; do not reuse this session.
                lock (_stateGate) { _open = false; _failed = true; }
                throw;
            }
            return version;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> PullDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        if (!_supportsPull) return false;
        string text;
        int version;
        lock (_stateGate)
        {
            if (!_open || _disposed || _text is null) return false;
            text = _text;
            version = _version;
        }
        var response = await _connection.RequestAsync("textDocument/diagnostic", new { textDocument = new { uri = _uri } }, cancellationToken);
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "full" ||
            !response.TryGetProperty("items", out var items)) return false;
        var diagnostics = EditorLanguageServerDiagnostics.Convert(text, items);
        lock (_stateGate)
        {
            if (_disposed || !_open || version != _version) return false;
        }
        Diagnostics?.Invoke(version, diagnostics);
        return true;
    }

    private void OnNotification(string method, JsonElement parameters)
    {
        if (method != "textDocument/publishDiagnostics" || parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String || uri.GetString() != _uri ||
            !parameters.TryGetProperty("diagnostics", out var items) || items.ValueKind != JsonValueKind.Array) return;
        int? publishedVersion = null;
        if (parameters.TryGetProperty("version", out var versionElement) && versionElement.ValueKind != JsonValueKind.Null)
        {
            if (versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out var number)) return;
            publishedVersion = number;
        }
        string text;
        int version;
        lock (_stateGate)
        {
            // Unversioned results are safe only when this server instance has never
            // received another version of the document and cannot receive one later.
            if (_disposed || !_open || _text is null || (publishedVersion is null && !_immutableSnapshot) ||
                (publishedVersion is not null && publishedVersion != _version)) return;
            text = _text;
            version = _version;
        }
        var diagnostics = EditorLanguageServerDiagnostics.Convert(text, items);
        lock (_stateGate)
            if (_disposed || !_open || version != _version) return;
        Diagnostics?.Invoke(version, diagnostics);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            lock (_stateGate) _disposed = true;
            _connection.Notification -= OnNotification;
            await _connection.DisposeAsync();
        }
        finally { _gate.Release(); }
    }
}
