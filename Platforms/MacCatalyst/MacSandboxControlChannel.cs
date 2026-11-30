#if MAC_SANDBOX_XPC_PROBE
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;

namespace CodeBadger;

// Fixed host two-turn protocol exercise; no UI/session enablement.
internal sealed class MacSandboxControlChannel : IDisposable
{
    private readonly Socket _host;
    private readonly Socket _worker;
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(75));
    private readonly bool _invalidId;
    public bool InvalidCommandRefused { get; private set; }
    public int WorkerDescriptor => checked((int)_worker.Handle);
    public Task Completion { get; }
    public Services.MacSandboxControlSession? Session { get; }
    public MacSandboxControlChannel(bool invalidId = false)
    {
        _invalidId = invalidId;
        (_host, _worker) = MacSandboxProviderChannel.CreatePair();
        Completion = RunAsync();
    }
    public MacSandboxControlChannel(string[] prompts, string? model = null)
    {
        (_host, _worker) = MacSandboxProviderChannel.CreatePair();
        var stream = new NetworkStream(_host, ownsSocket: false);
        if (model is not null)
        {
            if (string.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(char.IsControl))
                throw new ArgumentException("Host-selected guest model required.");
            byte[] config = JsonSerializer.SerializeToUtf8Bytes(new { model }, new JsonSerializerOptions {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            byte[] header = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)config.Length);
            stream.Write(header);
            stream.Write(config);
        }
        Session = new Services.MacSandboxControlSession(stream);
        Completion = RunGeneralAsync(prompts);
    }
    private async Task RunGeneralAsync(string[] prompts)
    {
        try
        {
            await Session!.Ready.WaitAsync(_stop.Token);
            foreach (string prompt in prompts)
            {
                string response = await Session.PromptAsync(prompt, _stop.Token);
                if (response != "guest synthetic reply") throw new InvalidDataException("General controller fixture reply mismatch.");
            }
            await Session.InterruptAsync(_stop.Token);
            await Session.StopAsync(_stop.Token);
            await Session.Completion;
        }
        catch { _host.Shutdown(SocketShutdown.Both); throw; }
    }
    private async Task RunAsync()
    {
        using var stream = new NetworkStream(_host, ownsSocket: false);
        int phase = 0;
        try
        {
            for (int events = 0; events < 1000; events++)
            {
                byte[] header = new byte[4];
                await stream.ReadExactlyAsync(header, _stop.Token);
                uint count = BinaryPrimitives.ReadUInt32LittleEndian(header);
                if (count is 0 or > 65536) throw new InvalidDataException("Control frame exceeds bound.");
                byte[] body = new byte[(int)count];
                await stream.ReadExactlyAsync(body, _stop.Token);
                using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8 });
                var root = document.RootElement;
                var fields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in root.EnumerateObject())
                    if (!fields.Add(property.Name)) throw new InvalidDataException("Duplicate control field.");
                string name = root.GetProperty("event").GetString()!;
                int id = root.TryGetProperty("id", out var identifier) ? identifier.GetInt32() : 0;
                switch (phase, name)
                {
                    case (0, "ready") when fields.SetEquals(["event"]):
                        phase = 1; await SendAsync(new { id = _invalidId ? 0 : 1, operation = "prompt", text = "First synthetic turn" }); break;
                    case (1, "sdk-closed") when _invalidId && fields.SetEquals(["event"]):
                        InvalidCommandRefused = true;
                        _host.Shutdown(SocketShutdown.Both);
                        return;
                    case (1, "busy") when id == 1 && fields.SetEquals(["event", "id"]): phase = 2; break;
                    case (2, "text") when id == 1 && fields.SetEquals(["event", "id", "text"]):
                        CheckText(root); phase = 3; break;
                    case (3, "idle") when id == 1 && fields.SetEquals(["event", "id"]):
                        phase = 4; await SendAsync(new { id = 2, operation = "prompt", text = "Second synthetic turn" }); break;
                    case (4, "busy") when id == 2 && fields.SetEquals(["event", "id"]): phase = 5; break;
                    case (5, "text") when id == 2 && fields.SetEquals(["event", "id", "text"]):
                        CheckText(root); phase = 6; break;
                    case (6, "idle") when id == 2 && fields.SetEquals(["event", "id"]):
                        phase = 7; await SendAsync(new { id = 3, operation = "interrupt" }); break;
                    case (7, "interrupted") when id == 3 && fields.SetEquals(["event", "id"]):
                        phase = 8; await SendAsync(new { id = 4, operation = "stop" }); break;
                    case (8, "sdk-closed") when fields.SetEquals(["event"]): return;
                    default: throw new InvalidDataException("Unexpected control state/ID.");
                }
            }
            throw new InvalidDataException("Control event quota exceeded.");
        }
        catch { _host.Shutdown(SocketShutdown.Both); throw; }

        async Task SendAsync(object command)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(command);
            byte[] header = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)bytes.Length);
            await stream.WriteAsync(header, _stop.Token);
            await stream.WriteAsync(bytes, _stop.Token);
        }
        static void CheckText(JsonElement root)
        {
            if (root.GetProperty("text").GetString() != "guest synthetic reply") throw new InvalidDataException("Synthetic control reply mismatch.");
        }
    }
    public void Dispose()
    {
        _stop.Cancel(); _host.Dispose(); _worker.Dispose();
        Session?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
#endif
