using CodeBadger.Services;
using System.Text;
using System.Text.Json;

internal static class ControlTests
{
    public static async Task RunAsync()
    {
        string prefix = "{\"event\":\"isolation-verified\",\"hostFilesDenied\":true,\"networkDenied\":true}\n{\"event\":\"configuration-valid\",\"networkDevices\":0,\"sharedDirectories\":0,\"socketDevices\":1}\n{\"event\":\"vm-started\"}\n";
        string Event(object body) => JsonSerializer.Serialize(new { @event = "control-event", bodyBase64 = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(body)) }) + "\n";
        string controls = Event(new { @event = "ready" }) + Event(new { @event = "busy", id = 1 }) +
            Event(new { @event = "text", id = 1, text = "guest synthetic reply" }) + Event(new { @event = "idle", id = 1 }) +
            Event(new { @event = "busy", id = 2 }) + Event(new { @event = "text", id = 2, text = "guest synthetic reply" }) +
            Event(new { @event = "idle", id = 2 }) + Event(new { @event = "interrupted", id = 3 }) + Event(new { @event = "sdk-closed" });
        string suffix = "{\"event\":\"control-verified\"}\n{\"event\":\"vm-stopped\"}\n";
        using (var input = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(prefix + controls + suffix))))
        using (var bytes = new MemoryStream())
        using (var output = new StreamWriter(bytes, leaveOpen: true))
        {
            await MacSandboxControlDiagnostic.RunAsync(input, output, CancellationToken.None);
            if (bytes.Length == 0) throw new Exception("No framed control commands written.");
        }
        foreach (string invalid in new[] { controls + suffix, prefix + controls, prefix + controls + suffix.Replace("vm-stopped", "vm-started"),
            prefix + controls.Replace(Event(new { @event = "busy", id = 1 }), Event(new { @event = "busy", id = 99 })) + suffix })
        {
            bool refused = false;
            try
            {
                using var input = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(invalid)));
                using var output = new StreamWriter(new MemoryStream());
                await MacSandboxControlDiagnostic.RunAsync(input, output, CancellationToken.None);
            }
            catch (InvalidDataException) { refused = true; }
            if (!refused) throw new Exception("Unsafe control state accepted.");
        }
        var reviewChunk = JsonSerializer.Serialize(new { @event = "review-chunk", sequence = 0,
            bodyBase64 = Convert.ToBase64String("CBRV0002"u8.ToArray()) }) + "\n";
        string review = JsonSerializer.Serialize(new { @event = "review-complete", chunks = 1, length = 8,
            sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("CBRV0002"u8.ToArray())) }) + "\n";
        using (var input = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(prefix + controls + "{\"event\":\"vm-stopped\"}\n" + reviewChunk + review))))
        using (var bytes = new MemoryStream())
        using (var output = new StreamWriter(bytes, leaveOpen: true))
        {
            string result = await MacSandboxControlDiagnostic.RunAsync(input, output, CancellationToken.None, interactive: true, snapshotSent: Task.CompletedTask);
            if (!result.Contains("workspace-review")) throw new Exception("Stopped interactive review missing.");
        }
        bool reversed = false;
        try
        {
            using var input = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(prefix + controls + reviewChunk + "{\"event\":\"vm-stopped\"}\n")));
            using var output = new StreamWriter(new MemoryStream());
            await MacSandboxControlDiagnostic.RunAsync(input, output, CancellationToken.None, interactive: true);
        }
        catch (InvalidDataException) { reversed = true; }
        if (!reversed) throw new Exception("Interactive review accepted before VM stop.");
        Console.WriteLine("PASS: host control state ordering, IDs, isolated VM prerequisite and confirmed stop required.");
    }
}
