#if MAC_SANDBOX_XPC_PROBE
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using CodeBadger.Services;
using Foundation;

namespace CodeBadger;

/// <summary>Opt-in host-owned XPC session. Not registered for production UI:
/// supervisor lifetime and release capability hardening remain security gates.</summary>
internal sealed class MacSandboxXpcSession : IAsyncDisposable
{
    [DllImport("__Internal")]
    private static extern int codebadger_xpc_probe(string bundle, int mode, int snapshotFd, int reviewFd,
        int providerFd, int controlFd, out int servicePid);
    private readonly Guid _repository;
    private readonly MacSandboxSessionLifetime _lifetime;
    private readonly SandboxWorkspace.PreparedWorkspace _snapshot;
    private readonly FileStream _transfer, _review;
    private readonly Socket _controlHost, _controlWorker;
    private readonly MacSandboxProviderChannel _provider;
    private readonly CancellationTokenSource _cancel = new();
    private readonly Task _process;
    private readonly object _sync = new();
    private bool _stoppedNormally, _aborted, _disposed;
    private IReadOnlyList<SandboxWorkspace.FileChange>? _changes;
    public MacSandboxControlSession Control { get; }
    public Task Completion => _process;
    public bool TerminationConfirmed { get; private set; }
    public bool IsStopping { get { lock (_sync) return _stoppedNormally || _aborted; } }

    private MacSandboxXpcSession(Guid repository, MacSandboxSessionLifetime lifetime,
        SandboxWorkspace.PreparedWorkspace snapshot, FileStream transfer, FileStream review,
        MacSandboxProviderChannel provider, Socket controlHost, Socket controlWorker, MacSandboxControlSession control)
    {
        _repository = repository;
        _lifetime = lifetime;
        _snapshot = snapshot;
        _transfer = transfer;
        _review = review;
        _provider = provider;
        _controlHost = controlHost;
        _controlWorker = controlWorker;
        Control = control;
        _process = lifetime.RunAsync(repository, RunOwnedAsync, _cancel.Token);
        _ = Control.Completion.ContinueWith(_ => Abort(), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _ = provider.Completion.ContinueWith(_ => Abort(), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _ = _process.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public static async Task<MacSandboxXpcSession> StartAsync(Guid repository, string repositoryPath,
        IReadOnlyList<string> selectedFiles, SandboxWorkspace.Limits limits, string model,
        MacSandboxProviderProtocol protocol, MacSandboxSessionLifetime lifetime, CancellationToken token = default)
    {
        if (!OperatingSystem.IsMacCatalyst()) throw new PlatformNotSupportedException();
        if (repository == Guid.Empty || string.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(char.IsControl))
            throw new ArgumentException("Host repository/model binding required.");
        string bundle = Path.Combine(NSBundle.MainBundle.BundlePath, "Contents", "XPCServices", "CodeBadgerXpcProbe.xpc");
        using var worker = NSBundle.FromPath(Path.Combine(bundle, "Contents", "XPCServices", "CodeBadgerXpcWorker.xpc"));
        if (worker?.ObjectForInfoDictionary("CodeBadgerGeneralRunner") is not NSNumber { BoolValue: true })
            throw new InvalidOperationException("A verified general-runner bundle is required; no smoke fallback.");
        string cache = Path.GetFullPath(FileSystem.CacheDirectory);
        string copies = MacSandboxWorkspace.PrepareReviewDirectory(cache);
        // Existing snapshot logic refuses either size limit, links and sensitive
        // paths. Only explicit selections; never original-repository sharing.
        var snapshot = await Task.Run(() => MacSandboxWorkspace.Create(repositoryPath, copies, selectedFiles, limits), token);
        FileStream? transfer = null, review = null;
        MacSandboxProviderChannel? provider = null;
        Socket? controlHost = null, controlWorker = null;
        MacSandboxControlSession? control = null;
        MacSandboxXpcSession? session = null;
        try
        {
            transfer = MacSandboxWorkspace.CreateReviewStagingStream(cache);
            review = MacSandboxWorkspace.CreateReviewStagingStream(cache);
            await MacSandboxWorkspace.WriteTransferAsync(snapshot, transfer, token);
            if (transfer.Length > 16 * 1024 * 1024) throw new InvalidDataException("XPC snapshot transport exceeds current bound; startup refused.");
            transfer.Flush(flushToDisk: true);
            transfer.Position = 0;
            provider = new MacSandboxProviderChannel(protocol);
            (controlHost, controlWorker) = MacSandboxProviderChannel.CreatePair();
            var stream = new NetworkStream(controlHost, ownsSocket: false);
            byte[] config = JsonSerializer.SerializeToUtf8Bytes(new { model }, new JsonSerializerOptions {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            byte[] header = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)config.Length);
            await stream.WriteAsync(header, token);
            await stream.WriteAsync(config, token);
            control = new MacSandboxControlSession(stream);
            session = new(repository, lifetime, snapshot, transfer, review, provider, controlHost, controlWorker, control);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            await Task.WhenAny(control.Ready, session.Completion).WaitAsync(deadline.Token);
            if (session.Completion.IsCompleted) await session.Completion;
            await control.Ready.WaitAsync(deadline.Token);
            return session;
        }
        catch
        {
            if (session is not null) await session.DisposeAsync();
            else
            {
                if (control is not null) await control.DisposeAsync();
                controlHost?.Dispose(); controlWorker?.Dispose(); provider?.Dispose(); transfer?.Dispose(); review?.Dispose();
            }
            throw;
        }
    }

    private async Task RunOwnedAsync(CancellationToken token)
    {
        using var registration = token.Register(AbortChannels);
        string bundle = Path.Combine(NSBundle.MainBundle.BundlePath, "Contents", "XPCServices", "CodeBadgerXpcProbe.xpc");
        int result = await Task.Run(() => codebadger_xpc_probe(bundle, 18,
            checked((int)_transfer.SafeFileHandle.DangerousGetHandle()), checked((int)_review.SafeFileHandle.DangerousGetHandle()),
            _provider.WorkerDescriptor, checked((int)_controlWorker.Handle), out _));
        if (result is not (0 or 55)) throw new IOException("VM/worker termination unconfirmed; session remains fenced. Native result=" + result);
        TerminationConfirmed = true;
        _provider.Stop();
        await _provider.Completion;
        if (token.IsCancellationRequested || _aborted || result == 55) throw new OperationCanceledException(token);
        await Control.Completion;
        lock (_sync)
        {
            if (!_stoppedNormally) throw new InvalidDataException("Unexpected SDK shutdown; review refused.");
        }
        if (_review.Length > MacSandboxReviewChunks.MaximumBytes) throw new InvalidDataException("Review output exceeds host bound.");
        _review.Position = 0;
        var changes = await MacSandboxWorkspace.ReadReviewAsync(_snapshot, _review, token);
        lock (_sync)
        {
            if (_aborted || token.IsCancellationRequested) throw new OperationCanceledException(token);
            _changes = changes;
        }
    }

    public Task<string> PromptAsync(string prompt, CancellationToken token = default)
    {
        lock (_sync)
        {
            if (_stoppedNormally || _aborted || _disposed) throw new InvalidOperationException("Session is stopping; no prompt accepted.");
        }
        return Control.PromptAsync(prompt, token);
    }
    public Task InterruptAsync(CancellationToken token = default)
    {
        lock (_sync)
        {
            if (_stoppedNormally || _aborted || _disposed) throw new InvalidOperationException("Session is stopping; no interrupt accepted.");
        }
        return Control.InterruptAsync(token);
    }
    public async Task<IReadOnlyList<SandboxWorkspace.FileChange>> StopAndReviewAsync(CancellationToken token = default)
    {
        lock (_sync)
        {
            if (_aborted || _disposed) throw new InvalidOperationException("Session aborted; no review is available.");
            _stoppedNormally = true;
        }
        try
        {
            await Control.StopAsync(token);
            await _process.WaitAsync(token);
            lock (_sync) return !_aborted && _changes is not null ? _changes : throw new InvalidDataException("Completed review unavailable.");
        }
        catch { Abort(); throw; }
    }
    public void Abort()
    {
        lock (_sync) { _aborted = true; _changes = null; }
        _cancel.Cancel();
        AbortChannels();
    }
    private void AbortChannels()
    {
        lock (_sync) { _aborted = true; _changes = null; }
        _provider.Stop();
        try { _controlHost.Shutdown(SocketShutdown.Both); } catch (SocketException) { } catch (ObjectDisposedException) { }
    }
    public async ValueTask DisposeAsync()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; }
        if (!_process.IsCompleted) Abort();
        // Unconfirmed cleanup is deliberately not swallowed as success.
        try { await _process; }
        catch (OperationCanceledException) when (TerminationConfirmed) { }
        finally
        {
            await Control.DisposeAsync();
            _provider.Dispose(); _controlHost.Dispose(); _controlWorker.Dispose();
            _transfer.Dispose(); _review.Dispose();
        }
    }
}
#endif
