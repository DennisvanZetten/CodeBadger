using System.Text;
using System.Text.Json;
using CodeBadger.Services;

if (args.Contains("--mock"))
{
    var input = Console.OpenStandardInput();
    var output = Console.OpenStandardOutput();
    async Task Send(object value)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n"));
        await output.WriteAsync(payload);
        await output.FlushAsync();
    }
    async Task<JsonDocument> Receive()
    {
        var header = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            await input.ReadExactlyAsync(one);
            header.Add(one[0]);
            var n = header.Count;
            if (n >= 4 && header[n - 4] == 13 && header[n - 3] == 10 && header[n - 2] == 13 && header[n - 1] == 10) break;
        }
        var length = int.Parse(Encoding.ASCII.GetString(header.ToArray()).Split('\r')[0].Split(':')[1]);
        var bytes = new byte[length];
        await input.ReadExactlyAsync(bytes);
        return JsonDocument.Parse(bytes);
    }
    using (var request = await Receive())
    {
        var id = request.RootElement.GetProperty("id").GetInt64();
        await Send(new { jsonrpc = "2.0", id = "server-request", method = "workspace/configuration", @params = new { items = new[] { new { section = "razor" }, new { section = "other" } } } });
        using var reply = await Receive();
        var result = reply.RootElement.GetProperty("result");
        if (result.GetArrayLength() != 2 || result[0].ValueKind != JsonValueKind.Null || result[1].ValueKind != JsonValueKind.Null) throw new Exception("Invalid workspace configuration response");
        await Send(new { jsonrpc = "2.0", method = "test/notification", @params = new { text = "é😃" } });
        await Send(new { jsonrpc = "2.0", id, result = new { text = "é😃" } });
    }
    await Task.Delay(10000);
    return;
}

var executable = Environment.ProcessPath ?? throw new Exception("No process path");
var arguments = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
    ? new[] { typeof(Program).Assembly.Location, "--mock" } : new[] { "--mock" };
await using var connection = EditorLanguageServerConnection.Start(executable, arguments, Environment.CurrentDirectory);
var notification = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
connection.Notification += (method, value) => { if (method == "test/notification") notification.TrySetResult(value.GetProperty("text").GetString()!); };
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
var response = await connection.RequestAsync("test/request", new { value = "é😃" }, timeout.Token);
if (response.GetProperty("text").GetString() != "é😃" || await notification.Task.WaitAsync(timeout.Token) != "é😃") throw new Exception("Unicode response was corrupted");
using var diagnostics = JsonDocument.Parse("""
    [{"range":{"start":{"line":1,"character":2},"end":{"line":1,"character":3}},"message":"type error","severity":1},
     {"range":{"start":{"line":1,"character":8},"end":{"line":1,"character":9}},"message":"invalid position"},
     {"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":0}},"message":"hint","severity":4}]
    """);
var converted = EditorLanguageServerDiagnostics.Convert("first\r\n😃x\n", diagnostics.RootElement);
if (converted.Count != 1 || converted[0].Start != 9 || converted[0].End != 10 || converted[0].Line != 2 || converted[0].Column != 3)
    throw new Exception("Diagnostic UTF-16/CRLF conversion failed");
Console.WriteLine("Editor language-server transport tests passed.");
