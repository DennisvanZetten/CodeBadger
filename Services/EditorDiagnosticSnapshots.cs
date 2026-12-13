using System.Threading.Channels;

namespace CodeBadger.Services;

/// <summary>Coordinates short-lived language servers for unversioned diagnostics.</summary>
public sealed class EditorDiagnosticSnapshots : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<EditorLanguageServerSession>> _createSession;
    private readonly Func<long, IReadOnlyList<EditorLanguageServerDiagnostic>, Task> _publish;
    private readonly Action<long, Exception>? _failed;
    private readonly bool _pull;
    private readonly bool _projectReady;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _current;
    private Task _lastTask = Task.CompletedTask;
    private long _revision;
    private bool _disposed;

    public EditorDiagnosticSnapshots(Func<CancellationToken, Task<EditorLanguageServerSession>> createSession,
        Func<long, IReadOnlyList<EditorLanguageServerDiagnostic>, Task> publish, Action<long, Exception>? failed = null, bool pull = false, bool projectReady = false)
    {
        _createSession = createSession;
        _publish = publish;
        _failed = failed;
        _pull = pull;
        _projectReady = projectReady;
    }

    /// <summary>Replaces the current analysis. Call as soon as an editor input changes.</summary>
    public long Schedule(string text, TimeSpan delay)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var revision = checked(++_revision);
            _current?.Cancel();
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _current = cancellation;
            var previous = _lastTask;
            _lastTask = AnalyzeAsync(previous, text, revision, delay, cancellation);
            return revision;
        }
    }

    private async Task AnalyzeAsync(Task previous, string text, long revision, TimeSpan delay, CancellationTokenSource cancellation)
    {
        try
        {
            // One process at a time, even if initialization was interrupted.
            try { await previous.ConfigureAwait(false); }
            catch (Exception) { /* A previous failure must not prevent a new analysis. */ }
            await Task.Delay(delay, cancellation.Token).ConfigureAwait(false);
            await using var session = await _createSession(cancellation.Token).ConfigureAwait(false);
            if (_projectReady)
            {
                using var ready = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                ready.CancelAfter(TimeSpan.FromMinutes(2));
                try { await session.WaitForProjectAsync(ready.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                { throw new TimeoutException("Language server did not finish loading the project."); }
            }
            var received = Channel.CreateBounded<IReadOnlyList<EditorLanguageServerDiagnostic>>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true
            });
            var refresh = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
            session.Diagnostics += (_, diagnostics) => received.Writer.TryWrite(diagnostics);
            session.RefreshRequested += () => refresh.Writer.TryWrite(true);
            await session.UpdateAsync(text, cancellation.Token).ConfigureAwait(false);
            if (_pull)
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                budget.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    if (!await session.PullDiagnosticsAsync(budget.Token).ConfigureAwait(false))
                        throw new InvalidOperationException("Language server does not provide document diagnostics.");
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                { throw new TimeoutException("Language server did not provide diagnostics."); }
            }
            var nextRefresh = _pull ? refresh.Reader.ReadAsync(cancellation.Token).AsTask() : null;
            var firstResult = true;
            Task<IReadOnlyList<EditorLanguageServerDiagnostic>>? next = null;
            while (true)
            {
                next ??= received.Reader.ReadAsync(cancellation.Token).AsTask();
                var candidates = new List<Task> { next, session.Completion };
                if (nextRefresh is not null) candidates.Add(nextRefresh);
                if (firstResult) candidates.Add(Task.Delay(TimeSpan.FromSeconds(60), cancellation.Token));
                var finished = await Task.WhenAny(candidates).ConfigureAwait(false);
                if (finished == nextRefresh)
                {
                    await nextRefresh!;
                    nextRefresh = refresh.Reader.ReadAsync(cancellation.Token).AsTask();
                    await session.PullDiagnosticsAsync(cancellation.Token).ConfigureAwait(false);
                    continue;
                }
                if (finished != next && finished != session.Completion)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    throw new TimeoutException("Language server did not provide diagnostics.");
                }
                if (finished == session.Completion)
                {
                    await session.Completion.ConfigureAwait(false);
                    throw new EndOfStreamException("Language server stopped unexpectedly.");
                }
                var diagnostics = await next.ConfigureAwait(false);
                next = null;
                firstResult = false;
                lock (_gate)
                    if (_disposed || revision != _revision || cancellation.IsCancellationRequested) return;
                // The consumer must also compare revision immediately before rendering;
                // the editor can change while a UI dispatch is queued.
                await _publish(revision, diagnostics).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (IsCurrent(revision))
            {
                try { _failed?.Invoke(revision, exception); }
                catch (Exception) { /* Failure reporting must not strand the coordinator. */ }
            }
        }
        finally
        {
            lock (_gate)
                if (ReferenceEquals(_current, cancellation)) _current = null;
            cancellation.Dispose();
        }
    }

    public bool IsCurrent(long revision)
    {
        lock (_gate) return !_disposed && revision == _revision;
    }

    public void Cancel()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _revision++;
            _current?.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task task;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            task = _lastTask;
        }
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally { _lifetime.Dispose(); }
    }
}
