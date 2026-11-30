using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace CodeBadger.Services;

/// <summary>Bounded host controller for one guest SDK session. Completion means
/// SDK pipes closed only; the owner must still confirm VM/helper termination.</summary>
public sealed class MacSandboxControlSession : IAsyncDisposable
{
    private const int MaximumFrame = 65536, MaximumText = 32000;
    private readonly Stream _stream;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly object _sync = new();
    private readonly TaskCompletionSource _ready = NewCompletion();
    private readonly TaskCompletionSource _closed = NewCompletion();
    private TaskCompletionSource<string>? _turn;
    private TaskCompletionSource? _interrupt;
    private int _next, _promptCount, _turnId, _interruptId;
    private string? _text;
    private bool _busySeen, _stopping, _disposed;
    private string _state = "starting";
    public Task Ready => _ready.Task;
    public Task Completion { get; }
    public string State { get { lock (_sync) return _state; } }

    public MacSandboxControlSession(Stream stream)
    {
        if (!stream.CanRead || !stream.CanWrite) throw new ArgumentException("Duplex host channel required.");
        _stream = stream;
        Completion = ReadAsync();
    }

    public async Task<string> PromptAsync(string text, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0') || Encoding.UTF8.GetByteCount(text) > MaximumText)
            throw new ArgumentException("Prompt requires 1–32,000 UTF-8 bytes without NUL.");
        await Ready.WaitAsync(token);
        await _commands.WaitAsync(token);
        TaskCompletionSource<string> turn;
        try
        {
            int id;
            lock (_sync)
            {
                if (_state != "ready" || _stopping || _disposed || _promptCount >= 100)
                    throw new InvalidOperationException("Session is not ready for another prompt.");
                _promptCount++;
                id = NextId();
                _turnId = id;
                _text = null;
                _busySeen = false;
                _state = "busy";
                turn = _turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            await SendAsync(new { id, operation = "prompt", text }, token);
        }
        finally { _commands.Release(); }
        // Cancellation makes channel/session unusable; it cannot abandon an
        // active guest turn and return a false idle/termination indication.
        try { return await turn.Task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Fail(new OperationCanceledException(token)); throw; }
    }

    public async Task InterruptAsync(CancellationToken token = default)
    {
        await Ready.WaitAsync(token);
        await _commands.WaitAsync(token);
        TaskCompletionSource interrupt;
        try
        {
            int id;
            lock (_sync)
            {
                if (_state is not ("ready" or "busy") || _stopping || _disposed)
                    throw new InvalidOperationException("Session cannot be interrupted in this state.");
                id = NextId();
                _interruptId = id;
                _state = "interrupting";
                interrupt = _interrupt = NewCompletion();
            }
            await SendAsync(new { id, operation = "interrupt" }, token);
        }
        finally { _commands.Release(); }
        try { await interrupt.Task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Fail(new OperationCanceledException(token)); throw; }
    }

    public async Task StopAsync(CancellationToken token = default)
    {
        await Ready.WaitAsync(token);
        await _commands.WaitAsync(token);
        try
        {
            int id = 0;
            lock (_sync)
            {
                if (_disposed || _state == "failed") throw new InvalidOperationException("Session channel has failed; process cleanup is required.");
                if (!_stopping && _state != "closed")
                {
                    _stopping = true;
                    _state = "stopping";
                    id = NextId();
                }
            }
            if (id != 0) await SendAsync(new { id, operation = "stop" }, token);
        }
        finally { _commands.Release(); }
        try { await _closed.Task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Fail(new OperationCanceledException(token)); throw; }
    }

    private async Task SendAsync(object command, CancellationToken token)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(command);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, checked((uint)body.Length));
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            await _stream.WriteAsync(header, linked.Token);
            await _stream.WriteAsync(body, linked.Token);
            await _stream.FlushAsync(linked.Token);
        }
        catch (Exception error) { Fail(error); throw; }
    }

    private async Task ReadAsync()
    {
        try
        {
            byte[] header = new byte[4];
            for (int events = 0; events < 1000; events++)
            {
                await _stream.ReadExactlyAsync(header, _lifetime.Token);
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
                if (length is 0 or > MaximumFrame) throw new InvalidDataException("Guest control frame exceeds bound.");
                byte[] body = new byte[(int)length];
                await _stream.ReadExactlyAsync(body, _lifetime.Token);
                using var document = JsonDocument.Parse(new UTF8Encoding(false, true).GetString(body), new JsonDocumentOptions { MaxDepth = 8 });
                lock (_sync)
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Guest event object required.");
                    var fields = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in root.EnumerateObject())
                        if (!fields.Add(property.Name)) throw new InvalidDataException("Duplicate guest control field.");
                    string? name = root.GetProperty("event").GetString();
                    int id = root.TryGetProperty("id", out var identifier) ? identifier.GetInt32() : 0;
                    switch (name)
                    {
                        case "ready" when _state == "starting" && fields.SetEquals(["event"]):
                            _state = "ready"; _ready.TrySetResult(); break;
                        case "busy" when _turn is not null && id == _turnId && !_busySeen && fields.SetEquals(["event", "id"]):
                            _busySeen = true; break;
                        case "text" when _turn is not null && id == _turnId && _busySeen && _text is null && fields.SetEquals(["event", "id", "text"]):
                            _text = root.GetProperty("text").GetString() ?? throw new InvalidDataException("Guest text required.");
                            if (Encoding.UTF8.GetByteCount(_text) > MaximumText) throw new InvalidDataException("Guest text exceeds bound.");
                            break;
                        case "idle" when _turn is not null && id == _turnId && _busySeen && _text is not null && fields.SetEquals(["event", "id"]):
                            _turn.TrySetResult(_text); _turn = null;
                            if (_state == "busy") _state = "ready";
                            break;
                        case "interrupted" when _interrupt is not null && id == _interruptId && fields.SetEquals(["event", "id"]):
                            _turn?.TrySetCanceled(); _turn = null;
                            _interrupt.TrySetResult(); _interrupt = null;
                            if (!_stopping) _state = "ready";
                            break;
                        case "sdk-closed" when _stopping && fields.SetEquals(["event"]):
                            _turn?.TrySetCanceled(); _turn = null;
                            _interrupt?.TrySetCanceled(); _interrupt = null;
                            _state = "closed"; _closed.TrySetResult(); return;
                        default: throw new InvalidDataException("Unexpected guest state, ID or fields.");
                    }
                }
            }
            throw new InvalidDataException("Guest control event quota exceeded.");
        }
        catch (Exception error) { Fail(error); throw; }
    }

    private void Fail(Exception error)
    {
        lock (_sync)
        {
            _state = "failed";
            _ready.TrySetException(error);
            _closed.TrySetException(error);
            _turn?.TrySetException(error);
            _interrupt?.TrySetException(error);
        }
        _lifetime.Cancel();
        _stream.Dispose();
        _ = _ready.Task.Exception;
        _ = _closed.Task.Exception;
    }
    private int NextId() => ++_next <= 1000000 ? _next : throw new InvalidOperationException("Command IDs exhausted.");
    private static TaskCompletionSource NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async ValueTask DisposeAsync()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; }
        // Never leave Ready/prompt/stop callers hanging after transport disposal.
        // Dispose is not an acknowledgement of SDK or VM termination.
        Fail(new ObjectDisposedException(nameof(MacSandboxControlSession)));
        try { await Completion; } catch { /* Owner must independently terminate VM/helper. */ }
    }
}
