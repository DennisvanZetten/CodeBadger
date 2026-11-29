using CodeBadger.Services;

internal static class LifetimeTests
{
    public static async Task RunAsync()
    {
        var lifetime = new MacSandboxSessionLifetime();
        Guid repository = Guid.NewGuid();
        var ready = new TaskCompletionSource();
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = lifetime.RunAsync(repository, async token =>
        {
            ready.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { canceled.SetResult(); await cleanup.Task; }
        });
        await ready.Task;
        var stop = lifetime.StopAsync(repository);
        await canceled.Task;
        if (stop.IsCompleted || !lifetime.IsRunning(repository)) throw new Exception("Stop succeeded before cleanup.");
        cleanup.SetResult();
        await stop;
        try { await run; throw new Exception("Canceled operation returned success."); }
        catch (OperationCanceledException) { }
        if (lifetime.IsRunning(repository)) throw new Exception("Terminated lifetime stayed active.");
        try { await lifetime.RunAsync(repository, _ => Task.CompletedTask); throw new Exception("Revocation start race allowed."); }
        catch (InvalidOperationException) { }
        Guid failed = Guid.NewGuid();
        try { await lifetime.RunAsync(failed, _ => Task.FromException(new IOException("Termination unconfirmed"))); }
        catch (IOException) { }
        try { await lifetime.StopAsync(failed); throw new Exception("Unconfirmed termination reported success."); }
        catch (IOException) { }
        Console.WriteLine("PASS: Mac revocation lifetime waits for cleanup, blocks racing restart and fails closed on unconfirmed termination.");
    }
}
