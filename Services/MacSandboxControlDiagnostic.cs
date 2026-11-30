using System.Text;
using System.Text.Json;

namespace CodeBadger.Services;

/// <summary>Fixed two-turn diagnostic over the helper's isolated vsock control
/// channel. No arbitrary prompts, model settings or user credentials.</summary>
internal static class MacSandboxControlDiagnostic
{
    public static async Task<string> RunAsync(StreamReader reader, StreamWriter writer, CancellationToken token,
        bool interactive = false, Task? snapshotSent = null, MacSandboxProviderProtocol? provider = null,
        SandboxWorkspace.PreparedWorkspace? reviewWorkspace = null, Action<IReadOnlyList<SandboxWorkspace.FileChange>>? stagedReview = null)
    {
        var diagnostics = new List<string>();
        using var reviewChunks = new MacSandboxReviewChunks(reviewWorkspace is null ? null :
            MacSandboxWorkspace.CreateReviewStagingStream(Path.GetDirectoryName(reviewWorkspace.Directory)!),
            reviewWorkspace is null ? MacSandboxReviewChunks.MaximumProtocolBytes : checked(reviewWorkspace.Limits.TotalBytes + (long)reviewWorkspace.Files.Count * 4 + 20));
        var line = new StringBuilder();
        char[] buffer = new char[4096];
        int count, phase = 0, replies = 0, providerRequests = 0;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            for (int i = 0; i < count; i++)
            {
                if (buffer[i] != '\n')
                {
                    if (line.Length >= (provider is not null ? 5592500 : interactive ? 1404096 : 90000)) throw new InvalidDataException("Control diagnostic exceeds its bound.");
                    line.Append(buffer[i]);
                    continue;
                }
                using var document = JsonDocument.Parse(line.ToString(), new JsonDocumentOptions { MaxDepth = 4 });
                string raw = line.ToString();
                line.Clear();
                var root = document.RootElement;
                Fields(root);
                if (!root.TryGetProperty("event", out var eventName) || eventName.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Control diagnostic event required.");
                if (interactive && eventName.GetString() is "review-chunk" or "review-complete")
                {
                    if (phase != 9 || diagnostics.Count != 4) throw new InvalidDataException("Review chunk before confirmed VM stop.");
                    MacSandboxHelperService.ValidateBootEvents(string.Join('\n', diagnostics.Take(3)) + "\n{\"event\":\"workspace-verified\"}\n" + diagnostics[3], checkWorkspace: true);
                    reviewChunks.Accept(root);
                    continue;
                }
                if (provider is not null && eventName.GetString() == "provider-request")
                {
                    if (diagnostics.Count != 3 || phase < 1 || phase >= 8 ||
                        !Fields(root).SetEquals(["event", "bodyBase64", "requestId"]) || ++providerRequests > 100 ||
                        root.GetProperty("requestId").GetInt32() != providerRequests)
                        throw new InvalidDataException("Invalid or replayed multiplexed provider request.");
                    if (snapshotSent is not null) await snapshotSent.WaitAsync(token);
                    MacSandboxHelperService.ValidateBootEvents(string.Join('\n', diagnostics) + "\n{\"event\":\"guest-booted\"}\n{\"event\":\"vm-stopped\"}");
                    byte[] request = Convert.FromBase64String(root.GetProperty("bodyBase64").GetString()!);
                    if (request.Length > MacSandboxProviderProtocol.MaximumRequestBytes) throw new InvalidDataException("Oversized provider request.");
                    string reply = await provider.HandleAsync(new UTF8Encoding(false, true).GetString(request), token);
                    await SendFrameAsync(2, (uint)providerRequests, Encoding.UTF8.GetBytes(reply));
                    continue;
                }
                if (eventName.GetString() != "control-event")
                {
                    if (raw.Length > (interactive ? 1404096 : 4096) || diagnostics.Count >= 5) throw new InvalidDataException("Unexpected control diagnostic.");
                    diagnostics.Add(raw);
                    continue;
                }
                if (diagnostics.Count != 3 || !Fields(root).SetEquals(["event", "bodyBase64"]))
                    throw new InvalidDataException("Control traffic outside a live isolated VM.");
                MacSandboxHelperService.ValidateBootEvents(string.Join('\n', diagnostics) + "\n{\"event\":\"guest-booted\"}\n{\"event\":\"vm-stopped\"}");
                if (root.GetProperty("bodyBase64").ValueKind != JsonValueKind.String) throw new InvalidDataException("Control payload required.");
                byte[] payload = Convert.FromBase64String(root.GetProperty("bodyBase64").GetString()!);
                if (payload.Length > 65536) throw new InvalidDataException("Oversized guest event.");
                using var control = JsonDocument.Parse(new UTF8Encoding(false, true).GetString(payload));
                var message = control.RootElement;
                var fields = Fields(message);
                string name = message.GetProperty("event").GetString()!;
                int id = message.TryGetProperty("id", out var identifier) ? identifier.GetInt32() : 0;
                switch (phase, name)
                {
                    case (0, "ready") when fields.SetEquals(["event"]):
                        if (snapshotSent is not null) await snapshotSent.WaitAsync(token);
                        phase = 1;
                        await SendAsync(new { id = 1, operation = "prompt", text = "First synthetic turn" });
                        break;
                    case (1, "busy") when id == 1 && fields.SetEquals(["event", "id"]): phase = 2; break;
                    case (2, "text") when id == 1 && fields.SetEquals(["event", "id", "text"]):
                        CheckText(message); replies++; phase = 3; break;
                    case (3, "idle") when id == 1 && fields.SetEquals(["event", "id"]):
                        phase = 4;
                        await SendAsync(new { id = 2, operation = "prompt", text = "Second synthetic turn" });
                        break;
                    case (4, "busy") when id == 2 && fields.SetEquals(["event", "id"]): phase = 5; break;
                    case (5, "text") when id == 2 && fields.SetEquals(["event", "id", "text"]):
                        CheckText(message); replies++; phase = 6; break;
                    case (6, "idle") when id == 2 && fields.SetEquals(["event", "id"]):
                        phase = 7;
                        await SendAsync(new { id = 3, operation = "interrupt" });
                        break;
                    case (7, "interrupted") when id == 3 && fields.SetEquals(["event", "id"]):
                        phase = 8;
                        await SendAsync(new { id = 4, operation = "stop" });
                        writer.Close();
                        break;
                    case (8, "sdk-closed") when fields.SetEquals(["event"]): phase = 9; break;
                    default: throw new InvalidDataException("Unexpected guest control state or reply.");
                }
            }
        }
        if (reviewChunks.Complete)
        {
            if (phase != 9 || line.Length != 0 || diagnostics.Count < 4 || diagnostics.Count > 5)
                throw new InvalidDataException("Review completed outside stopped control state.");
            if (reviewWorkspace is not null && stagedReview is not null)
            {
                stagedReview(await reviewChunks.DecodeAsync(reviewWorkspace,
                    Path.GetDirectoryName(reviewWorkspace.Directory)!, token));
                // Marker is internal only. The process owner publishes captured
                // changes only after successful helper exit; no base64 rebuild.
                if (diagnostics.Count == 4) diagnostics.Add("{\"event\":\"workspace-review\",\"bodyBase64\":\"\"}");
                else diagnostics[4] = "{\"event\":\"workspace-review\",\"bodyBase64\":\"\"}";
            }
            else diagnostics.Add(reviewChunks.DiagnosticEvent());
        }
        if (phase != 9 || (interactive && replies != 2) || line.Length != 0 || diagnostics.Count != 5)
            throw new InvalidDataException("Incomplete guest control diagnostic.");
        if (provider is not null && providerRequests < 3) throw new InvalidDataException("Multiplexed provider diagnostic incomplete.");
        if (interactive)
        {
            MacSandboxHelperService.ValidateBootEvents(string.Join('\n', diagnostics.Take(3)) + "\n{\"event\":\"workspace-verified\"}\n" + diagnostics[3], checkWorkspace: true);
            using var review = JsonDocument.Parse(diagnostics[4]);
            if (!Fields(review.RootElement).SetEquals(["event", "bodyBase64"]) || review.RootElement.GetProperty("event").GetString() != "workspace-review")
                throw new InvalidDataException("Interactive review missing after VM stop.");
            return string.Join('\n', diagnostics);
        }
        using (var complete = JsonDocument.Parse(diagnostics[3]))
            if (complete.RootElement.GetProperty("event").GetString() != "control-verified" || !Fields(complete.RootElement).SetEquals(["event"]))
                throw new InvalidDataException("Control channel not confirmed closed.");
        MacSandboxHelperService.ValidateBootEvents(string.Join('\n', diagnostics.Take(3)) + "\n{\"event\":\"guest-booted\"}\n" + diagnostics[4]);
        return "control-verified";

        async Task SendAsync(object command)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(command);
            await SendFrameAsync(1, 0, bytes);
        }
        async Task SendFrameAsync(byte lane, uint id, byte[] bytes)
        {
            byte[] header = new byte[provider is null ? 4 : 9];
            if (provider is not null) {
                header[0] = lane;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(1), id);
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(provider is null ? 0 : 5), (uint)bytes.Length);
            await writer.BaseStream.WriteAsync(header, token);
            await writer.BaseStream.WriteAsync(bytes, token);
            await writer.BaseStream.FlushAsync(token);
        }
    }
    private static HashSet<string> Fields(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Control object required.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate control fields.");
        return names;
    }
    private static void CheckText(JsonElement root)
    {
        if (root.GetProperty("text").ValueKind != JsonValueKind.String || root.GetProperty("text").GetString() != "guest synthetic reply")
            throw new InvalidDataException("Synthetic guest reply mismatch.");
    }
}
