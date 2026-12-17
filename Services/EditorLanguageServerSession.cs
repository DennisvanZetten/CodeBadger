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
    private bool _registeredPull;
    private int _syncKind;
    private bool _disposed;
    private bool _failed;
    private readonly bool _immutableSnapshot;
    private readonly TaskCompletionSource _projectReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _razorRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public event Action<int, IReadOnlyList<EditorLanguageServerDiagnostic>>? Diagnostics;
    public event Action? RefreshRequested
    {
        add => _connection.DiagnosticsRefreshRequested += value;
        remove => _connection.DiagnosticsRefreshRequested -= value;
    }
    public Task Completion => _connection.Completion;
    public async Task WaitForProjectAsync(CancellationToken cancellationToken)
    {
        await WaitForWorkspaceAsync(cancellationToken).ConfigureAwait(false);
        await _razorRegistered.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task WaitForWorkspaceAsync(CancellationToken cancellationToken)
    {
        var ready = _projectReady.Task;
        var winner = await Task.WhenAny(ready, _connection.Completion).WaitAsync(cancellationToken);
        if (winner == _connection.Completion && !ready.IsCompletedSuccessfully)
        {
            await _connection.Completion;
            throw new EndOfStreamException("Language server exited while loading the project.");
        }
        await ready;
    }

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
            if (language == "csharp")
            {
                initializationOptions = new Dictionary<string, object?>
                {
                    ["csharp"] = new { useMetadataUris = true },
                    ["experimental"] = new { csharp = new { metadataUris = true } }
                };
            }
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
                    experimental = new { csharp = new { metadataUris = true } },
                    window = new { workDoneProgress = true },
                    workspace = new { configuration = true },
                    textDocument = pullDiagnostics
                        ? (object)new
                        {
                            publishDiagnostics = new { versionSupport = true },
                            diagnostic = new { dynamicRegistration = true },
                            definition = new { dynamicRegistration = true },
                            typeDefinition = new { dynamicRegistration = true },
                            implementation = new { dynamicRegistration = true },
                            callHierarchy = new { dynamicRegistration = true },
                            references = new { dynamicRegistration = true }
                        }
                        : new
                        {
                            publishDiagnostics = new { versionSupport = true },
                            definition = new { dynamicRegistration = true },
                            typeDefinition = new { dynamicRegistration = true },
                            implementation = new { dynamicRegistration = true },
                            callHierarchy = new { dynamicRegistration = true },
                            references = new { dynamicRegistration = true }
                        }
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
            string? previous;
            lock (_stateGate)
            {
                if (_open && _text == text) return _version;
                wasOpen = _open;
                previous = _text;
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
                    if (_syncKind == 2 && previous is not null)
                    {
                        var lines = previous.Split('\n');
                        var endColumn = lines[^1].Length;
                        if (endColumn > 0 && lines[^1][^1] == '\r') endColumn--;
                        await _connection.NotifyAsync("textDocument/didChange", new { textDocument = new { uri = _uri, version },
                            contentChanges = new[] { new { range = new { start = new { line = 0, character = 0 }, end = new { line = lines.Length - 1, character = endColumn } }, text } } }, cancellationToken);
                    }
                    else await _connection.NotifyAsync("textDocument/didChange", new { textDocument = new { uri = _uri, version }, contentChanges = new[] { new { text } } }, cancellationToken);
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
        lock (_stateGate) if (!_supportsPull && !_registeredPull) return false;
        string text;
        int version;
        lock (_stateGate)
        {
            if (!_open || _disposed || _text is null) return false;
            text = _text;
            version = _version;
        }
        JsonElement response;
        for (var attempt = 0; ; attempt++)
        {
            try { response = await _connection.RequestAsync("textDocument/diagnostic", new { textDocument = new { uri = _uri } }, cancellationToken); break; }
            catch (EditorLanguageServerRequestException exception) when (exception.Code is -32800 or -32801 or -32802 && attempt < 5)
            { await Task.Delay(250, cancellationToken); }
        }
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

    public async Task<IReadOnlyList<EditorLanguageServerLocation>> FindLocationsAsync(string method, string text,
        int line, int character, bool includeDeclaration, CancellationToken cancellationToken = default)
    {
        if (method is not ("textDocument/definition" or "textDocument/typeDefinition" or "textDocument/implementation" or "textDocument/references"))
            throw new ArgumentOutOfRangeException(nameof(method));
        await UpdateAsync(text, cancellationToken).ConfigureAwait(false);
        var parameters = method == "textDocument/references"
            ? (object)new { textDocument = new { uri = _uri }, position = new { line, character }, context = new { includeDeclaration } }
            : new { textDocument = new { uri = _uri }, position = new { line, character } };
        var response = await _connection.RequestAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        return ParseLocations(response);
    }

    public async Task<IReadOnlyList<EditorLanguageServerCallHierarchyItem>> PrepareCallHierarchyAsync(string text,
        int line, int character, CancellationToken cancellationToken = default)
    {
        await UpdateAsync(text, cancellationToken).ConfigureAwait(false);
        var response = await _connection.RequestAsync("textDocument/prepareCallHierarchy",
            new { textDocument = new { uri = _uri }, position = new { line, character } }, cancellationToken).ConfigureAwait(false);
        if (response.ValueKind != JsonValueKind.Array) return [];
        var items = new List<EditorLanguageServerCallHierarchyItem>();
        foreach (var item in response.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("range", out var range) || !TryReadRangeStart(range, out var lineNumber, out var characterNumber))
                continue;
            var parsedUri = new Uri(uri.GetString()!, UriKind.Absolute);
            items.Add(new EditorLanguageServerCallHierarchyItem(name.GetString()!, uri.GetString()!,
                parsedUri.IsFile ? parsedUri.LocalPath : string.Empty, lineNumber, characterNumber, item.Clone()));
        }
        return items;
    }

    public async Task<IReadOnlyList<EditorLanguageServerCallHierarchyItem>> GetCallHierarchyItemsAsync(
        EditorLanguageServerCallHierarchyItem item, bool incoming, CancellationToken cancellationToken = default)
    {
        var method = incoming ? "callHierarchy/incomingCalls" : "callHierarchy/outgoingCalls";
        var response = await _connection.RequestAsync(method, new { item = item.ProtocolItem }, cancellationToken).ConfigureAwait(false);
        if (response.ValueKind != JsonValueKind.Array) return [];
        var results = new List<EditorLanguageServerCallHierarchyItem>();
        foreach (var call in response.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object ||
                !call.TryGetProperty(incoming ? "from" : "to", out var target) || target.ValueKind != JsonValueKind.Object ||
                !target.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                !target.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String ||
                !target.TryGetProperty("range", out var range) || !TryReadRangeStart(range, out var lineNumber, out var characterNumber))
                continue;
            var parsedUri = new Uri(uri.GetString()!, UriKind.Absolute);
            results.Add(new EditorLanguageServerCallHierarchyItem(name.GetString()!, uri.GetString()!,
                parsedUri.IsFile ? parsedUri.LocalPath : string.Empty, lineNumber, characterNumber, target.Clone()));
        }
        return results;
    }

    private static bool TryReadRangeStart(JsonElement range, out int line, out int character)
    {
        line = character = 0;
        return range.ValueKind == JsonValueKind.Object && range.TryGetProperty("start", out var start) &&
               start.ValueKind == JsonValueKind.Object && start.TryGetProperty("line", out var lineElement) &&
               lineElement.TryGetInt32(out line) && start.TryGetProperty("character", out var characterElement) &&
               characterElement.TryGetInt32(out character) && line >= 0 && character >= 0;
    }

    public async Task<EditorLanguageServerMetadata> GetMetadataAsync(string uri, CancellationToken cancellationToken = default)
    {
        var response = await _connection.RequestAsync("csharp/metadata", new { textDocument = new { uri } }, cancellationToken)
            .ConfigureAwait(false);
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("C# language server returned invalid metadata source.");
        var project = response.TryGetProperty("projectName", out var projectName) && projectName.ValueKind == JsonValueKind.String ? projectName.GetString() : null;
        var assembly = response.TryGetProperty("assemblyName", out var assemblyName) && assemblyName.ValueKind == JsonValueKind.String ? assemblyName.GetString() : null;
        var symbol = response.TryGetProperty("symbolName", out var symbolName) && symbolName.ValueKind == JsonValueKind.String ? symbolName.GetString() : null;
        return new EditorLanguageServerMetadata(project, assembly, symbol, source.GetString()!);
    }

    private static IReadOnlyList<EditorLanguageServerLocation> ParseLocations(JsonElement response)
    {
        if (response.ValueKind == JsonValueKind.Null || response.ValueKind == JsonValueKind.Undefined) return [];
        var locations = response.ValueKind == JsonValueKind.Array ? response.EnumerateArray().ToArray() : [response];
        var result = new List<EditorLanguageServerLocation>(locations.Length);
        foreach (var location in locations)
        {
            if (location.ValueKind != JsonValueKind.Object) continue;
            var uriName = location.TryGetProperty("uri", out var uri) ? "uri" : "targetUri";
            if (!location.TryGetProperty(uriName, out uri) || uri.ValueKind != JsonValueKind.String) continue;
            var rangeName = location.TryGetProperty("range", out _) ? "range" : "targetSelectionRange";
            if (!location.TryGetProperty(rangeName, out var range) || range.ValueKind != JsonValueKind.Object ||
                !range.TryGetProperty("start", out var start) || start.ValueKind != JsonValueKind.Object ||
                !start.TryGetProperty("line", out var line) || !line.TryGetInt32(out var lineNumber) ||
                !start.TryGetProperty("character", out var character) || !character.TryGetInt32(out var characterNumber)) continue;
            try
            {
                var targetUri = location.TryGetProperty("uri", out var regularUri) ? regularUri : uri;
                var locationUri = targetUri.GetString()!;
                var parsedUri = new Uri(locationUri, UriKind.Absolute);
                var path = parsedUri.IsFile ? parsedUri.LocalPath : string.Empty;
                result.Add(new EditorLanguageServerLocation(locationUri, path, lineNumber, characterNumber));
            }
            catch (UriFormatException) { }
        }
        return result;
    }

    private void OnNotification(string method, JsonElement parameters)
    {
        if (method == "workspace/projectInitializationComplete" ||
            (method == "window/logMessage" && parameters.ValueKind == JsonValueKind.Object &&
             parameters.TryGetProperty("message", out var log) && log.ValueKind == JsonValueKind.String &&
             (log.GetString() ?? "").Contains("[LanguageServerProjectSystem] Completed (re)load of all projects", StringComparison.Ordinal)))
        { _projectReady.TrySetResult(); return; }
        if (method == "client/registerCapability" && parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("registrations", out var registrations) && registrations.ValueKind == JsonValueKind.Array &&
            registrations.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("method", out var name) && name.GetString() == "textDocument/diagnostic" &&
                item.TryGetProperty("registerOptions", out var options) && options.ValueKind == JsonValueKind.Object &&
                (!options.TryGetProperty("identifier", out var identifier) || identifier.ValueKind == JsonValueKind.Null) &&
                options.TryGetProperty("documentSelector", out var selectors) && selectors.ValueKind == JsonValueKind.Array &&
                selectors.EnumerateArray().Any(selector => selector.ValueKind == JsonValueKind.Object && selector.TryGetProperty("language", out var language) && language.ValueKind == JsonValueKind.String && language.GetString() == "aspnetcorerazor")))
        { lock (_stateGate) _registeredPull = true; _razorRegistered.TrySetResult(); return; }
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

public sealed record EditorLanguageServerLocation(string Uri, string FilePath, int Line, int Character,
    string? MetadataSource = null, string? MetadataTitle = null);
public sealed record EditorLanguageServerCallHierarchyItem(string Name, string Uri, string FilePath, int Line,
    int Character, JsonElement ProtocolItem);
public sealed record EditorLanguageServerMetadata(string? ProjectName, string? AssemblyName, string? SymbolName, string Source);
