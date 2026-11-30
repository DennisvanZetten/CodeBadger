using CodeBadger.Services;
using System.Buffers.Binary;
using System.Text.Json;
using System.Threading.Channels;

internal static class ControlSessionTests
{
    internal static async Task RunAsync()
    {
        var (host, guest) = Pair();
        await using var session = new MacSandboxControlSession(host);
        await Send(guest, new { @event = "ready" });
        await session.Ready;
        Task<string> first = session.PromptAsync("Arbitrary host prompt α");
        var command = await Read(guest);
        if (command.GetProperty("text").GetString() != "Arbitrary host prompt α") throw new Exception("Prompt changed.");
        await RefuseAsync(() => session.PromptAsync("overlap"));
        await Send(guest, new { @event = "busy", id = 1 });
        await Send(guest, new { @event = "text", id = 1, text = "arbitrary reply β" });
        await Send(guest, new { @event = "idle", id = 1 });
        if (await first != "arbitrary reply β") throw new Exception("Reply changed.");
        Task<string> second = session.PromptAsync("interrupt this turn");
        await Read(guest);
        await Send(guest, new { @event = "busy", id = 2 });
        Task interrupted = session.InterruptAsync();
        if ((await Read(guest)).GetProperty("id").GetInt32() != 3) throw new Exception("Command IDs not increasing.");
        await Send(guest, new { @event = "interrupted", id = 3 });
        await interrupted;
        try { await second; throw new Exception("Interrupted prompt completed."); } catch (OperationCanceledException) { }
        Task stop = session.StopAsync();
        if ((await Read(guest)).GetProperty("operation").GetString() != "stop") throw new Exception("Stop not sent.");
        await Send(guest, new { @event = "sdk-closed" });
        await stop;
        await session.Completion;
        if (session.State != "closed") throw new Exception("SDK close not recorded.");
        await RefuseAsync(() => session.PromptAsync("after close"));
        await RefuseAsync(() => session.PromptAsync(new string('é', 16001)));

        var (badHost, badGuest) = Pair();
        await using var bad = new MacSandboxControlSession(badHost);
        await Send(badGuest, new { @event = "ready" });
        await bad.Ready;
        Task<string> rejected = bad.PromptAsync("test replay/ID");
        await Read(badGuest);
        await Send(badGuest, new { @event = "busy", id = 99 });
        await RefuseAsync(async () => { await rejected; });
        await RefuseAsync(() => bad.Completion);
        if (bad.State != "failed") throw new Exception("Bad guest did not fail closed.");
        var (cancelHost, cancelGuest) = Pair();
        await using var canceled = new MacSandboxControlSession(cancelHost);
        await Send(cancelGuest, new { @event = "ready" });
        await canceled.Ready;
        using var cancellation = new CancellationTokenSource();
        Task<string> pending = canceled.PromptAsync("cancel pending caller", cancellation.Token);
        await Read(cancelGuest);
        cancellation.Cancel();
        try { await pending; throw new Exception("Canceled prompt succeeded."); }
        catch (OperationCanceledException) { }
        if (canceled.State != "failed") throw new Exception("Caller cancellation did not fail the channel.");

        var (disposeHost, _) = Pair();
        var disposed = new MacSandboxControlSession(disposeHost);
        Task waiting = disposed.Ready;
        await disposed.DisposeAsync();
        await RefuseAsync(() => waiting);

        foreach (object malformed in new object[] {
            new { @event = "text", id = 1, text = "unsolicited" },
            new { @event = "sdk-closed" },
            new { @event = "ready", unexpected = true },
        })
        {
            var (malformedHost, malformedGuest) = Pair();
            await using var malformedSession = new MacSandboxControlSession(malformedHost);
            await Send(malformedGuest, malformed);
            await RefuseAsync(() => malformedSession.Completion);
            await RefuseAsync(() => malformedSession.Ready);
        }
        Console.WriteLine("PASS: general host prompts/replies, overlap/UTF8 bounds, interrupt/stop, command correlation and failed-channel refusal; SDK close not VM exit.");
    }
    private static async Task RefuseAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or IOException) { return; }
        throw new Exception("Unsafe control operation accepted.");
    }
    private static async Task Send(Stream stream, object body)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(body), header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)data.Length);
        await stream.WriteAsync(header);
        await stream.WriteAsync(data);
    }
    private static async Task<JsonElement> Read(Stream stream)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header);
        byte[] data = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header)];
        await stream.ReadExactlyAsync(data);
        using var document = JsonDocument.Parse(data);
        return document.RootElement.Clone();
    }
    private static (Stream, Stream) Pair()
    {
        var a = Channel.CreateUnbounded<byte[]>();
        var b = Channel.CreateUnbounded<byte[]>();
        return (new Duplex(a, b), new Duplex(b, a));
    }
    private sealed class Duplex(Channel<byte[]> input, Channel<byte[]> output) : Stream
    {
        private byte[]? pending;
        private int position;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (pending is null || position == pending.Length) { pending = await input.Reader.ReadAsync(token); position = 0; }
            int count = Math.Min(buffer.Length, pending.Length - position);
            pending.AsMemory(position, count).CopyTo(buffer); position += count; return count;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default) => output.Writer.WriteAsync(bytes.ToArray(), token);
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
