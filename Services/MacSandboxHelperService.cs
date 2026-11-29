using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace CodeBadger.Services;

/// <summary>Boot diagnostics only. Never starts OpenCode or grants repository access.</summary>
public sealed class MacSandboxHelperService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public bool IsAvailable => OperatingSystem.IsMacCatalyst() && File.Exists(Executable);

    private static string HelperBundle
    {
        get
        {
#if MACCATALYST
            return Path.Combine(Foundation.NSBundle.MainBundle.BundlePath, "Contents", "Helpers", "CodeBadgerSandboxHelper.app");
#else
            throw new PlatformNotSupportedException();
#endif
        }
    }
    private static string Executable => Path.Combine(HelperBundle, "Contents", "MacOS", "CodeBadgerSandboxHelper");

    public async Task CheckBootAsync(CancellationToken cancellationToken = default)
        => await CheckAsync(checkVsock: false, cancellationToken);

#if MAC_SANDBOX_RELEASE_LAUNCH_DIAGNOSTIC
    internal static async Task CheckLaunchServicesBootAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        await RunCheckedAsync("/usr/bin/codesign", ["--verify", "--strict", AppBundle], deadline.Token);
        await RunCheckedAsync("/usr/bin/codesign", ["--verify", "--strict", HelperBundle], deadline.Token);
        ValidateEntitlements(await RunCheckedAsync("/usr/bin/codesign", ["-d", "--entitlements", ":-", HelperBundle], deadline.Token));
        // Native LS call avoids an /usr/bin/open subprocess inheriting the
        // parent's sandbox. Acceptance is not boot or termination confirmation.
        // External harness reads fixed evidence in the helper's own container.
        using (var bundle = Foundation.NSBundle.FromPath(HelperBundle))
        {
            string? fixture = bundle?.ObjectForInfoDictionary("CodeBadgerLaunchServicesFixture")?.ToString();
            if (!Guid.TryParseExact(fixture, "N", out Guid id) || id == Guid.Empty || fixture != id.ToString("N"))
                throw new InvalidDataException("Independent launch requires an explicitly marked local boot fixture.");
        }
        using var url = Foundation.NSUrl.FromFilename(HelperBundle);
        int result = LSOpenCFURLRef(url.Handle, out IntPtr launched);
        if (launched != IntPtr.Zero) CFRelease(launched);
        if (result != 0) throw new InvalidOperationException("Native LaunchServices refused: " + result);
        Console.WriteLine("LAUNCHSERVICES_REQUEST_ACCEPTED_NOT_BOOT_PROOF");
    }
    [DllImport("/System/Library/Frameworks/CoreServices.framework/CoreServices")]
    private static extern int LSOpenCFURLRef(IntPtr url, out IntPtr launchedUrl);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr value);
#endif

    public async Task CheckVsockAsync(CancellationToken cancellationToken = default)
        => await CheckAsync(checkVsock: true, cancellationToken);

    public async Task CheckWorkspaceAsync(SandboxWorkspace.PreparedWorkspace workspace, CancellationToken cancellationToken = default)
        => await CheckAsync(checkVsock: false, cancellationToken, workspace);

    // Synthetic diagnostic only: no repository, network or provider key.
    public async Task CheckProviderAsync(CancellationToken cancellationToken = default)
    {
        var protocol = new MacSandboxProviderProtocol("fixture-model", (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult("{\"choices\":[{\"message\":{\"content\":\"synthetic provider reply\"}}]}");
        });
        await CheckProviderAsync(protocol, cancellationToken);
    }

    internal Task CheckProviderAsync(MacSandboxProviderProtocol protocol, CancellationToken token)
        => CheckAsync(false, token, provider: protocol);

    internal Task CheckRepositoryProviderAsync(Guid repositoryId, MacSandboxProviderProtocol protocol,
        MacSandboxSessionLifetime lifetime, CancellationToken token)
        => lifetime.RunAsync(repositoryId, canceled => CheckProviderAsync(protocol, canceled), token);

    internal Task CheckRepositoryMuxAsync(Guid repositoryId, SandboxWorkspace.PreparedWorkspace workspace,
        MacSandboxProviderProtocol protocol, MacSandboxSessionLifetime lifetime, CancellationToken token)
        => lifetime.RunAsync(repositoryId, canceled => CheckAsync(false, canceled, workspace: workspace, provider: protocol,
            checkSdkWorkspace: true, capture: _ => throw new InvalidOperationException("Revocation diagnostic unexpectedly returned review."),
            checkSdkSession: true, checkInteractive: true), token);

    public Task CheckRuntimeAsync(CancellationToken token = default)
        => CheckAsync(false, token, checkRuntime: true);

    public Task CheckSdkAsync(CancellationToken token = default)
        => CheckAsync(false, token, checkSdk: true);

    public Task CheckControlAsync(CancellationToken token = default)
        => CheckAsync(false, token, checkControl: true);

    public async Task<IReadOnlyList<SandboxWorkspace.FileChange>> CheckSdkWorkspaceAsync(
        SandboxWorkspace.PreparedWorkspace workspace, CancellationToken token = default, bool hostProvider = false, bool interactive = false)
    {
        if (workspace.Files.Count < 1 || workspace.Files.Count > 10000 || workspace.Files[0].RelativePath != "selected.txt" || workspace.Files[0].Length != 18)
            throw new InvalidDataException("Combined diagnostic requires the synthetic selected.txt fixture first.");
        if (!workspace.Files[0].Sha256.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("selected original\n"u8.ToArray())), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Combined diagnostic fixture hash mismatch.");
        IReadOnlyList<SandboxWorkspace.FileChange>? review = null;
        var fixture = hostProvider ? CreateEditingFixtureProvider() : null;
        await CheckAsync(false, token, workspace: workspace, provider: fixture, checkSdkWorkspace: true, capture: changes => review = changes, checkSdkSession: hostProvider, checkInteractive: interactive);
        return review ?? throw new InvalidDataException("Combined diagnostic returned no review.");
    }

    internal static MacSandboxProviderProtocol CreateEditingFixtureProvider()
    {
        bool issued = false;
        return new("fixture-model", (body, token) =>
        {
            token.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(body);
            bool canEdit = document.RootElement.TryGetProperty("tools", out var tools) && tools.EnumerateArray().Any(tool =>
                tool.TryGetProperty("function", out var function) && function.TryGetProperty("name", out var name) && name.GetString() == "edit");
            object message;
            bool toolCall = canEdit && !issued;
            if (toolCall)
            {
                issued = true;
                message = new { role = "assistant", content = (string?)null, tool_calls = new[] { new {
                    id = "fixture-edit", type = "function", function = new { name = "edit", arguments = JsonSerializer.Serialize(new {
                        path = "/workspace/selected.txt", oldString = "selected original", newString = "selected reviewed edit" }) }
                } } };
            }
            else message = new { role = "assistant", content = "guest synthetic reply" };
            return Task.FromResult(JsonSerializer.Serialize(new { id = "fixture", @object = "chat.completion", created = 1,
                model = "fixture-model", choices = new[] { new { index = 0, message, finish_reason = toolCall ? "tool_calls" : "stop" } },
                usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 } }));
        });
    }

    public Task CheckSdkProviderAsync(CancellationToken token = default)
    {
        var protocol = new MacSandboxProviderProtocol("fixture-model", (_, _) => Task.FromResult(
            "{\"id\":\"fixture\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"fixture-model\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"guest synthetic reply\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}"));
        return CheckAsync(false, token, provider: protocol, checkSdkProvider: true);
    }

    private async Task CheckAsync(bool checkVsock, CancellationToken cancellationToken,
        SandboxWorkspace.PreparedWorkspace? workspace = null, MacSandboxProviderProtocol? provider = null, bool checkRuntime = false, bool checkSdk = false, bool checkSdkProvider = false,
        bool checkSdkWorkspace = false, Action<IReadOnlyList<SandboxWorkspace.FileChange>>? capture = null, bool checkSdkSession = false, bool checkControl = false, bool checkInteractive = false)
    {
        if (!IsAvailable) throw new InvalidOperationException("The native Mac sandbox helper is not packaged. Sandbox sessions remain disabled.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(checkSdk || checkSdkProvider || checkSdkWorkspace || checkControl ? 80 : 50));
            // Verify the containing app too: checking only a replaceable nested
            // ad-hoc signature does not authenticate a helper to this bundle.
            await RunCheckedAsync("/usr/bin/codesign", ["--verify", "--strict", AppBundle], timeout.Token);
            await RunCheckedAsync("/usr/bin/codesign", ["--verify", "--strict", HelperBundle], timeout.Token);
            string signature = await RunCheckedAsync("/usr/bin/codesign", ["-d", "--entitlements", ":-", HelperBundle], timeout.Token);
            ValidateEntitlements(signature);
            IReadOnlyList<SandboxWorkspace.FileChange>? stagedChanges = null;
            string output = await RunCheckedAsync(Executable,
                [checkInteractive && provider is not null ? "--sdk-mux-check" : checkInteractive ? "--sdk-interactive-check" : checkControl ? "--sdk-control-check" : checkSdkSession ? "--sdk-session-check" : checkSdkWorkspace ? "--sdk-workspace-check" : checkSdkProvider ? "--sdk-provider-check" : checkSdk ? "--sdk-check" : checkRuntime ? "--runtime-check" : provider is not null ? "--provider-check" : workspace is not null ? "--workspace-check" : checkVsock ? "--vsock-check" : "--boot-check"], timeout.Token,
                workspace is null ? null : (stream, token) => MacSandboxWorkspace.WriteTransferAsync(workspace, stream, token), provider, checkSdkProvider, checkSdkSession, checkControl, checkInteractive,
                checkInteractive ? workspace : null, changes => stagedChanges = changes);
            if (checkControl) return;
            if (checkSdkWorkspace)
            {
                capture!(stagedChanges ?? await DecodeWorkspaceReviewAsync(output, workspace!, timeout.Token));
            }
            else ValidateBootEvents(output, checkVsock, workspace is not null, provider is not null, checkRuntime, checkSdk, checkSdkProvider);
        }
        finally { _gate.Release(); }
    }

    internal static async Task<IReadOnlyList<SandboxWorkspace.FileChange>> DecodeWorkspaceReviewAsync(string output,
        SandboxWorkspace.PreparedWorkspace workspace, CancellationToken token = default)
    {
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 5) throw new InvalidDataException("Incomplete combined workspace check.");
        // Require VM-stop before decoding untrusted review bytes. The process
        // owner must also verify successful helper exit before calling this.
        ValidateBootEvents(string.Join('\n', lines.Take(3)) + "\n{\"event\":\"workspace-verified\"}\n" + lines[3], checkWorkspace: true);
        using var document = JsonDocument.Parse(lines[4], new JsonDocumentOptions { MaxDepth = 4 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Review event must be an object.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate review fields.");
        if (!names.SetEquals(["event", "bodyBase64"]) || root.GetProperty("event").ValueKind != JsonValueKind.String ||
            root.GetProperty("event").GetString() != "workspace-review" || root.GetProperty("bodyBase64").ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Unexpected workspace review event.");
        string encoded = root.GetProperty("bodyBase64").GetString()!;
        // The current fixed one-file diagnostic is intentionally much smaller
        // than a production review stream. Never allocate arbitrary guest data.
        if (encoded.Length > ((long)MacSandboxReviewChunks.MaximumBytes + 2) / 3 * 4) throw new InvalidDataException("Review event exceeds its bound.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException error) { throw new InvalidDataException("Review payload is not valid base64.", error); }
        using var review = new MemoryStream(bytes, writable: false);
        return await MacSandboxWorkspace.ReadReviewAsync(workspace, review, token);
    }

    private static string AppBundle
    {
        get
        {
#if MACCATALYST
            return Foundation.NSBundle.MainBundle.BundlePath;
#else
            throw new PlatformNotSupportedException();
#endif
        }
    }

    internal static void ValidateEntitlements(string xml)
    {
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml), new System.Xml.XmlReaderSettings
        { DtdProcessing = System.Xml.DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 16384 });
        var document = System.Xml.Linq.XDocument.Load(reader);
        var elements = document.Root?.Element("dict")?.Elements().ToArray();
        if (elements is null || elements.Length != 4)
            throw new InvalidDataException("The helper must have exactly its own App Sandbox and virtualization entitlements.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < elements.Length; index += 2)
        {
            if (elements[index].Name != "key" || elements[index + 1].Name != "true" ||
                !keys.Add(elements[index].Value)) throw new InvalidDataException("Invalid helper entitlements.");
        }
        if (!keys.SetEquals(["com.apple.security.app-sandbox", "com.apple.security.virtualization"]))
            throw new InvalidDataException("Unexpected helper privileges; boot was refused.");
    }

    internal static void ValidateBootEvents(string output, bool checkVsock = false, bool checkWorkspace = false, bool checkProvider = false, bool checkRuntime = false, bool checkSdk = false, bool checkSdkProvider = false)
    {
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string[] expected = ["isolation-verified", "configuration-valid", "vm-started", checkSdkProvider ? "sdk-provider-verified" : checkSdk ? "sdk-verified" : checkRuntime ? "runtime-verified" : checkProvider ? "provider-verified" : checkWorkspace ? "workspace-verified" : checkVsock ? "vsock-verified" : "guest-booted", "vm-stopped"];
        if (lines.Length != expected.Length) throw new InvalidDataException("Incomplete helper boot check.");
        for (int index = 0; index < lines.Length; index++)
        {
            using var document = JsonDocument.Parse(lines[index], new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate helper diagnostic fields.");
            if (root.GetProperty("event").GetString() != expected[index])
                throw new InvalidDataException("Unexpected helper boot state.");
            if (index == 0 && (!names.SetEquals(["event", "hostFilesDenied", "networkDenied"]) ||
                root.GetProperty("hostFilesDenied").ValueKind != JsonValueKind.True ||
                root.GetProperty("networkDenied").ValueKind != JsonValueKind.True))
                throw new InvalidDataException("Helper process isolation was not verified.");
            if (index == 1 && (!names.SetEquals(["event", "networkDevices", "sharedDirectories", "socketDevices"]) ||
                root.GetProperty("networkDevices").GetInt32() != 0 ||
                root.GetProperty("sharedDirectories").GetInt32() != 0 ||
                root.GetProperty("socketDevices").GetInt32() != 1))
                throw new InvalidDataException("Unsafe helper VM configuration.");
            if (index > 1 && !names.SetEquals(["event"])) throw new InvalidDataException("Unexpected helper diagnostic fields.");
        }
    }

    private static async Task<string> RunCheckedAsync(string executable, string[] arguments, CancellationToken token,
        Func<Stream, CancellationToken, Task>? sendInput = null, MacSandboxProviderProtocol? provider = null, bool checkSdkProvider = false, bool checkSdkSession = false, bool checkControl = false, bool checkInteractive = false,
        SandboxWorkspace.PreparedWorkspace? reviewWorkspace = null, Action<IReadOnlyList<SandboxWorkspace.FileChange>>? stagedReview = null)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = sendInput is not null || provider is not null || checkControl,
            // Catalyst posix_spawn does not support an explicit working directory.
            // The helper accepts no relative paths and uses only bundle resources.
            CreateNoWindow = true
        };
        // Do not pass provider keys, developer-tool configuration or loader
        // overrides inherited from the host to the helper.
        process.StartInfo.Environment.Clear();
        process.StartInfo.Environment["PATH"] = "/usr/bin:/bin";
        foreach (string argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        using var io = CancellationTokenSource.CreateLinkedTokenSource(token);
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (sendInput is null) snapshotSent.SetResult();
        Task<string> stdout = checkControl || checkInteractive ? MacSandboxControlDiagnostic.RunAsync(process.StandardOutput, process.StandardInput, io.Token, checkInteractive, snapshotSent.Task, checkInteractive ? provider : null, reviewWorkspace, stagedReview)
            : provider is null ? ReadBoundedAsync(process.StandardOutput, io.Token)
            : ReadProviderEventsAsync(process.StandardOutput, process.StandardInput, provider, io.Token, checkSdkProvider, checkSdkSession, snapshotSent.Task);
        Task<string> stderr = ReadBoundedAsync(process.StandardError, io.Token);
        Task stdin = sendInput is null ? Task.CompletedTask : SendInputAsync();
        async Task SendInputAsync()
        {
            try { await sendInput!(process.StandardInput.BaseStream, io.Token); snapshotSent.TrySetResult(); }
            catch (Exception error) { snapshotSent.TrySetException(error); throw; }
            finally { if (!checkSdkSession && !checkInteractive) process.StandardInput.Close(); }
        }
        // A malformed/oversized stream must cancel the wait immediately rather
        // than leave the child blocked on a full pipe until timeout.
        foreach (Task task in new Task[] { stdout, stderr, stdin })
            _ = task.ContinueWith(_ => io.Cancel(), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            await process.WaitForExitAsync(io.Token);
            await Task.WhenAll(stdout, stderr, stdin);
            if (process.ExitCode != 0)
            {
#if MAC_SANDBOX_RELEASE_LAUNCH_DIAGNOSTIC
                // Fixed key-free Release boot experiment only. Never enable
                // child-output logging for normal provider/repository sessions.
                Console.WriteLine("RELEASE_LAUNCH_CHILD_FAILED " + executable + " exit=" + process.ExitCode + " stdout=" + await stdout + " stderr=" + await stderr);
#endif
                throw new InvalidOperationException("The Mac sandbox helper check failed; sandbox sessions remain disabled.");
            }
            return await stdout;
        }
        finally
        {
            if (!process.HasExited)
            {
                // The native helper handles SIGTERM on its VZ queue and stops
                // the VM before exiting. Still confirm process termination;
                // forced kill is a bounded fallback, never a successful check.
                if (OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS()) kill(process.Id, 15);
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            io.Cancel();
            try { await Task.WhenAll(stdout, stderr, stdin); } catch { /* Observe IO failures during shutdown. */ }
        }
    }

    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    internal static async Task<string> ReadProviderEventsAsync(StreamReader reader, StreamWriter writer,
        MacSandboxProviderProtocol provider, CancellationToken token, bool checkSdkProvider = false, bool checkSdkSession = false, Task? snapshotSent = null)
    {
        var events = new List<string>();
        bool requested = false;
        int requests = 0;
        var line = new System.Text.StringBuilder();
        char[] buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            for (int index = 0; index < count; index++)
            {
                if (buffer[index] != '\n')
                {
                    if (line.Length >= 5592500) throw new InvalidDataException("Provider event exceeds its bound.");
                    line.Append(buffer[index]);
                    continue;
                }
                await HandleLineAsync(line.ToString());
                line.Clear();
            }
        }
        if (!requested || line.Length != 0) throw new InvalidDataException("Incomplete provider relay.");
        string output = string.Join('\n', events);
        if (!checkSdkSession) ValidateBootEvents(output, checkProvider: true, checkSdkProvider: checkSdkProvider);
        else
        {
            if (events.Count != 5) throw new InvalidDataException("Incomplete host-provider workspace diagnostic.");
            ValidateBootEvents(string.Join('\n', events.Take(3)) + "\n{\"event\":\"workspace-verified\"}\n" + events[3], checkWorkspace: true);
            using var last = JsonDocument.Parse(events[4]);
            if (last.RootElement.GetProperty("event").GetString() != "workspace-review")
                throw new InvalidDataException("Review was not delivered after VM stop.");
        }
        return output;

        async Task HandleLineAsync(string text)
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("event", out var eventName) || eventName.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Relay event must have a string event name.");
            if (eventName.GetString() != "provider-request")
            {
                if (text.Length > (checkSdkSession ? 1404096 : 4096) || events.Count >= 5) throw new InvalidDataException("Unexpected provider diagnostics.");
                events.Add(text);
                return;
            }
            if ((!checkSdkSession && requested) || events.Count != 3 || ++requests > 100) throw new InvalidDataException("Unexpected or duplicate guest provider request.");
            if (snapshotSent is not null) await snapshotSent.WaitAsync(token);
            // Authenticate the diagnostic state before any callback invocation.
            ValidateBootEvents(string.Join('\n', events) + "\n{\"event\":\"provider-verified\"}\n{\"event\":\"vm-stopped\"}", checkProvider: true);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate relay fields.");
            if (!names.SetEquals(["event", "bodyBase64"]) || root.GetProperty("bodyBase64").ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Invalid guest provider relay event.");
            byte[] bytes = Convert.FromBase64String(root.GetProperty("bodyBase64").GetString()!);
            if (bytes.Length > MacSandboxProviderProtocol.MaximumRequestBytes) throw new InvalidDataException("Oversized relay request.");
            string request = new System.Text.UTF8Encoding(false, true).GetString(bytes);
            requested = true;
            byte[] response = System.Text.Encoding.UTF8.GetBytes(await provider.HandleAsync(request, token));
            byte[] header = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)response.Length);
            await writer.BaseStream.WriteAsync(header, token);
            await writer.BaseStream.WriteAsync(response, token);
            await writer.BaseStream.FlushAsync(token);
            if (!checkSdkSession) writer.Close();
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken token)
    {
        var result = new System.Text.StringBuilder();
        char[] buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            if (result.Length + count > 16384) throw new InvalidDataException("Helper diagnostic output exceeds its limit.");
            result.Append(buffer, 0, count);
        }
        return result.ToString();
    }
}
