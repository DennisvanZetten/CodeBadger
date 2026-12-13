using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodeBadger.Services;

public sealed class EditorLanguageServerRequestException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>A bounded stdio JSON-RPC transport for a single editor language-server process.</summary>
public sealed class EditorLanguageServerConnection : IAsyncDisposable
{
    private const int MaxHeaderBytes = 8192;
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private readonly Process _process;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _readTask;
    private readonly Task _errorTask;
    private long _nextId;
    private int _disposed;
    private readonly IReadOnlyDictionary<string, object>? _configuration;

    public event Action<string, JsonElement>? Notification;
    public event Action? DiagnosticsRefreshRequested;
    public Task Completion => _readTask;

    private EditorLanguageServerConnection(Process process, IReadOnlyDictionary<string, object>? configuration)
    {
        _process = process;
        _configuration = configuration;
        _input = process.StandardInput.BaseStream;
        _output = process.StandardOutput.BaseStream;
        _errorTask = DrainErrorsAsync();
        _readTask = ReadLoopAsync();
    }

    public static EditorLanguageServerConnection Start(string executable, IReadOnlyList<string> arguments, string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null, IReadOnlyDictionary<string, object>? configuration = null)
    {
        var info = EditorProcessStart.Create(executable, workingDirectory, arguments);
        if (environment is not null)
            foreach (var pair in environment) info.Environment[pair.Key] = pair.Value;
        return new EditorLanguageServerConnection(Process.Start(info) ?? throw new InvalidOperationException("Language server failed to start."), configuration);
    }

    public async Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_readTask.IsCompleted) { await _readTask; throw new EndOfStreamException("Language-server connection is closed."); }
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion)) throw new InvalidOperationException("Duplicate language-server request ID.");
        try
        {
            if (_readTask.IsCompleted) { await _readTask; throw new EndOfStreamException("Language-server connection is closed."); }
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, cancellationToken);
            return await completion.Task.WaitAsync(cancellationToken);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    public Task NotifyAsync(string method, object? parameters, CancellationToken cancellationToken = default) =>
        SendAsync(new { jsonrpc = "2.0", method, @params = parameters }, cancellationToken);

    private async Task SendAsync(object message, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length > MaxMessageBytes) throw new InvalidDataException("Language-server message is too large.");
        var header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            // Once a frame begins, cancellation must not leave a partial JSON-RPC message on the stream.
            cancellationToken.ThrowIfCancellationRequested();
            await _input.WriteAsync(header, _stopping.Token);
            await _input.WriteAsync(payload, _stopping.Token);
            await _input.FlushAsync(_stopping.Token);
        }
        finally { _writeGate.Release(); }
    }

    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                var payload = await ReadFrameAsync(_output, _stopping.Token);
                using var document = JsonDocument.Parse(payload);
                var message = document.RootElement;
                if (message.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String)
                {
                    var name = method.GetString()!;
                    if (message.TryGetProperty("id", out var requestId))
                    {
                        if (name is "client/registerCapability" or "client/unregisterCapability")
                        {
                            var registration = message.TryGetProperty("params", out var value) ? value.Clone() : default;
                            try { Notification?.Invoke(name, registration); } catch { }
                        }
                        if (name == "workspace/diagnostic/refresh")
                        {
                            try { DiagnosticsRefreshRequested?.Invoke(); } catch { }
                        }
                        await RespondToServerRequestAsync(requestId.Clone(), name, message);
                    }
                    else
                    {
                        var parameters = message.TryGetProperty("params", out var supplied) ? supplied.Clone() : default;
                        try { Notification?.Invoke(name, parameters); }
                        catch { /* A consumer must not stop the protocol reader. */ }
                    }
                }
                else if (message.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number) && _pending.TryRemove(number, out var completion))
                {
                    if (message.TryGetProperty("error", out var error))
                    {
                        var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.Number && codeElement.TryGetInt32(out var parsedCode) ? parsedCode : 0;
                        completion.TrySetException(new EditorLanguageServerRequestException(code, error.ToString()));
                    }
                    else if (message.TryGetProperty("result", out var result)) completion.TrySetResult(result.Clone());
                    else completion.TrySetException(new InvalidDataException("Language-server response has no result."));
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception exception) { failure = exception; }
        finally
        {
            failure ??= new EndOfStreamException("Language server connection closed.");
            foreach (var item in _pending)
                if (_pending.TryRemove(item.Key, out var completion)) completion.TrySetException(failure);
        }
        if (failure is not null && !_stopping.IsCancellationRequested) throw failure;
    }

    private async Task RespondToServerRequestAsync(JsonElement id, string method, JsonElement message)
    {
        if (method == "workspace/configuration")
        {
            JsonElement items = default;
            var count = message.TryGetProperty("params", out var parameters) && parameters.TryGetProperty("items", out items) && items.ValueKind == JsonValueKind.Array
                ? items.GetArrayLength() : 0;
            var result = new object?[count];
            if (_configuration is not null)
                for (var index = 0; index < count; index++)
                    if (items[index].ValueKind == JsonValueKind.Object && items[index].TryGetProperty("section", out var section) &&
                        section.ValueKind == JsonValueKind.String && _configuration.TryGetValue(section.GetString()!, out var value)) result[index] = value;
            await SendAsync(new { jsonrpc = "2.0", id, result }, _stopping.Token);
        }
        else if (method is "client/registerCapability" or "client/unregisterCapability" or "window/workDoneProgress/create" or "workspace/diagnostic/refresh")
            await SendAsync(new { jsonrpc = "2.0", id, result = (object?)null }, _stopping.Token);
        else if (method == "workspace/workspaceFolders")
        {
            var root = _process.StartInfo.WorkingDirectory;
            var uri = new Uri(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).AbsoluteUri;
            await SendAsync(new { jsonrpc = "2.0", id, result = new[] { new { uri, name = Path.GetFileName(Path.GetFullPath(root)) } } }, _stopping.Token);
        }
        else
            await SendAsync(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not supported by the editor." } }, _stopping.Token);
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new List<byte>();
        var one = new byte[1];
        while (header.Count < MaxHeaderBytes)
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0) throw new EndOfStreamException("Language server closed its output.");
            header.Add(one[0]);
            var n = header.Count;
            if (n >= 4 && header[n - 4] == 13 && header[n - 3] == 10 && header[n - 2] == 13 && header[n - 1] == 10) break;
        }
        if (header.Count >= MaxHeaderBytes) throw new InvalidDataException("Language-server header is too large.");
        int? length = null;
        foreach (var line in Encoding.ASCII.GetString(header.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':');
            if (separator < 0) throw new InvalidDataException("Invalid language-server header.");
            if (!line[..separator].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            if (length is not null || !int.TryParse(line[(separator + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 0 || value > MaxMessageBytes)
                throw new InvalidDataException("Invalid language-server content length.");
            length = value;
        }
        if (length is null) throw new InvalidDataException("Missing language-server content length.");
        var payload = new byte[length.Value];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return payload;
    }

    private async Task DrainErrorsAsync()
    {
        try
        {
            var buffer = new char[4096];
            while (await _process.StandardError.ReadAsync(buffer, _stopping.Token) > 0) { }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping.Cancel();
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        try { await _process.WaitForExitAsync(); }
        catch (InvalidOperationException) { }
        try { await Task.WhenAll(_readTask, _errorTask); }
        catch (Exception) when (_readTask.IsFaulted) { /* The active request reports the connection failure. */ }
        _process.Dispose();
        _stopping.Dispose();
    }
}
