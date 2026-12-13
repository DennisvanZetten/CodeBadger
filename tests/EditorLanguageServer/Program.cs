using System.Text;
using System.Text.Json;
using System.Diagnostics;
using CodeBadger.Services;

if (args.Contains("--process-probe"))
{
    Console.Write(JsonSerializer.Serialize(new { directory = Environment.CurrentDirectory, value = args[^1] }));
    return;
}
if (args.Contains("--mock") || args.Contains("--session-mock") || args.Contains("--snapshot-mock"))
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
    if (args.Contains("--snapshot-mock"))
    {
        using (var initialize = await Receive())
            await Send(new { jsonrpc = "2.0", id = initialize.RootElement.GetProperty("id").GetInt64(), result = new { capabilities = new { textDocumentSync = 2 } } });
        using var initialized = await Receive();
        using var opened = await Receive();
        var uri = opened.RootElement.GetProperty("params").GetProperty("textDocument").GetProperty("uri").GetString();
        var error = new { range = new { start = new { line = 0, character = 0 }, end = new { line = 0, character = 1 } }, message = "snapshot", severity = 1 };
    await Send(new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics", @params = new { uri, diagnostics = new[] { error } } });
        await Task.Delay(50);
        await Send(new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics", @params = new { uri, diagnostics = Array.Empty<object>() } });
        await Task.Delay(10000);
        return;
    }
    if (args.Contains("--session-mock"))
    {
        using (var initialize = await Receive())
            await Send(new { jsonrpc = "2.0", id = initialize.RootElement.GetProperty("id").GetInt64(), result = new { capabilities = new { textDocumentSync = new { change = 2 }, diagnosticProvider = new { } } } });
        using var initialized = await Receive();
        using var opened = await Receive();
        var uri = opened.RootElement.GetProperty("params").GetProperty("textDocument").GetProperty("uri").GetString();
        using var pull = await Receive();
        using var changed = await Receive();
        var version = changed.RootElement.GetProperty("params").GetProperty("textDocument").GetProperty("version").GetInt32();
        if (version != 2) throw new Exception("Wrong change version");
        var error = new { range = new { start = new { line = 0, character = 0 }, end = new { line = 0, character = 1 } }, message = "stale", severity = 1 };
        await Send(new { jsonrpc = "2.0", id = pull.RootElement.GetProperty("id").GetInt64(), result = new { kind = "full", items = new[] { error } } });
        await Send(new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics", @params = new { uri, version = 1, diagnostics = new[] { error } } });
        await Send(new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics", @params = new { uri, version = 2, diagnostics = new[] { error } } });
        await Task.Delay(10000);
        return;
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
if (!OperatingSystem.IsWindows())
{
    var directory = Path.Combine(Path.GetTempPath(), "codebadger cwd ' ; $(touch unsafe) " + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var probeArgs = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? new[] { typeof(Program).Assembly.Location, "--process-probe", "value ' ; $(touch unsafe)" }
            : new[] { "--process-probe", "value ' ; $(touch unsafe)" };
        using var process = Process.Start(EditorProcessStart.Create(executable, directory, probeArgs, useCatalystWorkaround: true))!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        using var parsed = JsonDocument.Parse(output);
        var expectedDirectory = Path.GetFullPath(directory);
        if (OperatingSystem.IsMacOS() && expectedDirectory.StartsWith("/var/", StringComparison.Ordinal)) expectedDirectory = "/private" + expectedDirectory;
        if (process.ExitCode != 0 || Path.GetFullPath(parsed.RootElement.GetProperty("directory").GetString()!) != expectedDirectory ||
            parsed.RootElement.GetProperty("value").GetString() != probeArgs[^1] || File.Exists(Path.Combine(directory, "unsafe")))
            throw new Exception("Catalyst working-directory process launch failed");
    }
    finally { Directory.Delete(directory); }
}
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
var sessionArguments = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
    ? new[] { typeof(Program).Assembly.Location, "--session-mock" } : new[] { "--session-mock" };
var sessionConnection = EditorLanguageServerConnection.Start(executable, sessionArguments, Environment.CurrentDirectory);
await using var session = await EditorLanguageServerSession.StartAsync(sessionConnection, Environment.CurrentDirectory,
    Path.Combine(Environment.CurrentDirectory, "example.ts"), "typescript", timeout.Token);
var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
var delivered = new System.Collections.Concurrent.ConcurrentQueue<int>();
session.Diagnostics += (version, _) => { delivered.Enqueue(version); received.TrySetResult(version); };
await session.UpdateAsync("a", timeout.Token);
var oldPull = session.PullDiagnosticsAsync(timeout.Token);
await session.UpdateAsync("b", timeout.Token);
if (await oldPull || await received.Task.WaitAsync(timeout.Token) != 2 || delivered.Any(version => version != 2))
    throw new Exception("Stale diagnostics were published");
var snapshotArguments = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
    ? new[] { typeof(Program).Assembly.Location, "--snapshot-mock" } : new[] { "--snapshot-mock" };
await using var snapshot = await EditorLanguageServerSession.StartAsync(
    EditorLanguageServerConnection.Start(executable, snapshotArguments, Environment.CurrentDirectory), Environment.CurrentDirectory,
    Path.Combine(Environment.CurrentDirectory, "example.ts"), "typescript", timeout.Token, immutableSnapshot: true);
var snapshotReceived = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
snapshot.Diagnostics += (version, _) => snapshotReceived.TrySetResult(version);
await snapshot.UpdateAsync("a", timeout.Token);
if (await snapshotReceived.Task.WaitAsync(timeout.Token) != 1) throw new Exception("Snapshot diagnostics were lost");
try { await snapshot.UpdateAsync("b", timeout.Token); throw new Exception("Snapshot accepted a second version"); }
catch (InvalidOperationException exception) when (exception.Message.Contains("immutable", StringComparison.Ordinal)) { }
var snapshotUpdates = new System.Collections.Concurrent.ConcurrentQueue<(long Revision, int Count)>();
var emptyUpdate = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
await using (var coordinator = new EditorDiagnosticSnapshots(
    token => EditorLanguageServerSession.StartAsync(
        EditorLanguageServerConnection.Start(executable, snapshotArguments, Environment.CurrentDirectory), Environment.CurrentDirectory,
        Path.Combine(Environment.CurrentDirectory, "example.ts"), "typescript", token, immutableSnapshot: true),
    (revision, items) => { snapshotUpdates.Enqueue((revision, items.Count)); if (items.Count == 0) emptyUpdate.TrySetResult(revision); return Task.CompletedTask; }))
{
    var obsolete = coordinator.Schedule("old", TimeSpan.FromMilliseconds(500));
    var latest = coordinator.Schedule("new", TimeSpan.Zero);
    if (obsolete == latest || coordinator.IsCurrent(obsolete) || !coordinator.IsCurrent(latest)) throw new Exception("Snapshot revision tracking failed");
    if (await emptyUpdate.Task.WaitAsync(timeout.Token) != latest || snapshotUpdates.Any(item => item.Revision != latest) || !snapshotUpdates.Any(item => item.Count == 1))
        throw new Exception("Snapshot updates were dropped or stale");
}
var tsServer = Environment.GetEnvironmentVariable("CODEBADGER_TEST_TS_SERVER");
var razorServer = Environment.GetEnvironmentVariable("CODEBADGER_TEST_RAZOR_SERVER");
var razorRoot = Environment.GetEnvironmentVariable("CODEBADGER_TEST_RAZOR_ROOT");
var razorInstallRoot = Environment.GetEnvironmentVariable("CODEBADGER_TEST_RAZOR_INSTALL_ROOT");
if (!string.IsNullOrEmpty(razorInstallRoot))
{
    using var installTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var installer = new EditorCSharpLanguageTools(razorInstallRoot, razor: true);
    razorServer = await installer.EnsureAsync(installTimeout.Token);
    if (razorServer != await installer.EnsureAsync(installTimeout.Token)) throw new Exception("Razor server was not reused");
    Console.WriteLine("Managed Razor language-server installation passed.");
}
if (!string.IsNullOrEmpty(razorServer) && !string.IsNullOrEmpty(razorRoot))
{
    using var razorTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
    await using var razor = await EditorLanguageServerSession.StartAsync(
        EditorLanguageServerConnection.Start(razorServer, ["--stdio", "--autoLoadProjects"], razorRoot), razorRoot,
        Path.Combine(razorRoot, "Probe.razor"), "aspnetcorerazor", razorTimeout.Token);
    await razor.WaitForProjectAsync(razorTimeout.Token);
    var result = new TaskCompletionSource<IReadOnlyList<EditorLanguageServerDiagnostic>>(TaskCreationOptions.RunContinuationsAsynchronously);
    razor.Diagnostics += (_, diagnostics) => result.TrySetResult(diagnostics);
    await razor.UpdateAsync("<h1>Test</h1>\n@code { int n = \"abc\"; }\n", razorTimeout.Token);
    if (!await razor.PullDiagnosticsAsync(razorTimeout.Token)) throw new Exception("Razor pull not available");
    var reported = await result.Task.WaitAsync(razorTimeout.Token);
    if (!reported.Any(item => item.Message.Contains("Cannot implicitly convert", StringComparison.Ordinal)))
        throw new Exception("Razor C# error missing: " + string.Join(" | ", reported.Select(x => x.Message)));
    Console.WriteLine("Real Razor diagnostics passed.");
    async Task<IReadOnlyList<EditorLanguageServerDiagnostic>> AnalyzeRazor(string text)
    {
        var pending = new TaskCompletionSource<IReadOnlyList<EditorLanguageServerDiagnostic>>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDiagnostics(int _, IReadOnlyList<EditorLanguageServerDiagnostic> items) => pending.TrySetResult(items);
        razor.Diagnostics += OnDiagnostics;
        try
        {
            await razor.UpdateAsync(text, razorTimeout.Token);
            if (!await razor.PullDiagnosticsAsync(razorTimeout.Token)) throw new Exception("Razor pull failed");
            return await pending.Task.WaitAsync(razorTimeout.Token);
        }
        finally { razor.Diagnostics -= OnDiagnostics; }
    }
    IReadOnlyList<EditorLanguageServerDiagnostic> valid;
    try { valid = await AnalyzeRazor("<h1>Test</h1>\n@code { int n = 1; }\n"); }
    catch (Exception exception) { Console.WriteLine("Razor second analysis failed: " + exception); throw; }
    if (valid.Any(item => item.Severity == "error")) throw new Exception("Valid Razor reported an error: " + string.Join(" | ", valid.Select(x => x.Message)));
    var missing = await AnalyzeRazor("<div><span>Test</div>\n");
    if (!missing.Any(item => item.Severity == "error")) throw new Exception("Unclosed Razor tag was not detected");
    var realistic = await AnalyzeRazor("""
        @using System.Collections.Generic
        @if (items.Count > 0)
        {
            <div title="@(items.Count > 0 ? "yes" : "no")"><span>@items.Count</span></div>
        }
        @code { List<string> items = new(); }
        """);
    if (realistic.Any(item => item.Severity == "error")) throw new Exception("Valid Razor expressions reported an error: " + string.Join(" | ", realistic.Select(x => x.Message)));
    Console.WriteLine("Valid and malformed Razor markup tests passed.");
    var published = new TaskCompletionSource<IReadOnlyList<EditorLanguageServerDiagnostic>>(TaskCreationOptions.RunContinuationsAsynchronously);
    var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
    await razor.DisposeAsync();
    await using var coordinator = new EditorDiagnosticSnapshots(async token => {
        var connection = EditorLanguageServerConnection.Start(razorServer, ["--stdio", "--autoLoadProjects"], razorRoot);
        return await EditorLanguageServerSession.StartAsync(connection, razorRoot,
            Path.Combine(razorRoot, "Probe.razor"), "aspnetcorerazor", token, immutableSnapshot: true);
    },
        (_, items) => { published.TrySetResult(items); return Task.CompletedTask; }, (_, exception) => failed.TrySetResult(exception), pull: true, projectReady: true);
    coordinator.Schedule("<div><span>Test</div>\n", TimeSpan.Zero);
    var completed = await Task.WhenAny(published.Task, failed.Task).WaitAsync(razorTimeout.Token);
    if (completed == failed.Task) throw new Exception("Razor coordinator failed", await failed.Task);
    if (!(await published.Task).Any(item => item.Severity == "error")) throw new Exception("Razor coordinator missed malformed markup");
    Console.WriteLine("Razor editor coordinator test passed.");
}
var csharpServer = Environment.GetEnvironmentVariable("CODEBADGER_TEST_CSHARP_SERVER");
var csharpRoot = Environment.GetEnvironmentVariable("CODEBADGER_TEST_CSHARP_ROOT");
var csharpInstallRoot = Environment.GetEnvironmentVariable("CODEBADGER_TEST_CSHARP_INSTALL_ROOT");
if (!string.IsNullOrEmpty(csharpInstallRoot))
{
    using var installTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var installer = new EditorCSharpLanguageTools(csharpInstallRoot);
    csharpServer = await installer.EnsureAsync(installTimeout.Token);
    if (csharpServer != await installer.EnsureAsync(installTimeout.Token)) throw new Exception("C# server was not reused");
    Console.WriteLine("Managed C# language-server installation passed.");
}
if (!string.IsNullOrEmpty(csharpServer) && !string.IsNullOrEmpty(csharpRoot))
{
    using var realTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    await using var actual = await EditorLanguageServerSession.StartAsync(
        EditorLanguageServerConnection.Start(csharpServer, [], csharpRoot), csharpRoot, Path.Combine(csharpRoot, "Test.cs"), "csharp",
        realTimeout.Token, immutableSnapshot: true, pullDiagnostics: false);
    var failure = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    actual.Diagnostics += (_, items) => { if (items.Any(item => item.Message.Contains("Cannot implicitly convert", StringComparison.Ordinal))) failure.TrySetResult(true); };
    await actual.UpdateAsync("class Test { int x = \"broken\"; }", realTimeout.Token);
    await failure.Task.WaitAsync(realTimeout.Token);
    Console.WriteLine("Real C# language-server diagnostics passed.");
}
var tsPath = Environment.GetEnvironmentVariable("CODEBADGER_TEST_TSSERVER_PATH");
if (!string.IsNullOrEmpty(tsServer) && !string.IsNullOrEmpty(tsPath))
{
    using var realTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await using var actual = await EditorLanguageServerSession.StartAsync(
        EditorLanguageServerConnection.Start(tsServer, ["--stdio"], Environment.CurrentDirectory), Environment.CurrentDirectory,
        Path.Combine(Environment.CurrentDirectory, "codebadger-unsaved-probe.ts"), "typescript", realTimeout.Token,
        new { tsserver = new { path = tsPath } }, immutableSnapshot: true);
    var actualError = new TaskCompletionSource<IReadOnlyList<EditorLanguageServerDiagnostic>>(TaskCreationOptions.RunContinuationsAsynchronously);
    actual.Diagnostics += (_, items) =>
    {
        if (items.Any(item => item.Message.Contains("not assignable", StringComparison.OrdinalIgnoreCase))) actualError.TrySetResult(items);
    };
    await actual.UpdateAsync("const n: number = \"wrong\";", realTimeout.Token);
    var errors = await actualError.Task.WaitAsync(realTimeout.Token);
    if (!errors.Any(item => item.Line == 1 && item.Start == 6 && item.Severity == "error"))
        throw new Exception("Real TypeScript server did not map its diagnostic correctly");
    Console.WriteLine("Real TypeScript language-server snapshot test passed.");
}
var htmlServer = Environment.GetEnvironmentVariable("CODEBADGER_TEST_HTML_SERVER");
if (!string.IsNullOrEmpty(htmlServer))
{
    using var realTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var htmlConnection = EditorLanguageServerConnection.Start(htmlServer, ["--stdio"], Environment.CurrentDirectory,
        configuration: new Dictionary<string, object> { ["css"] = new { lint = new { } }, ["html"] = new { }, ["javascript"] = new { }, ["js/ts"] = new { } });
    await using var actual = await EditorLanguageServerSession.StartAsync(
        htmlConnection, Environment.CurrentDirectory,
        Path.Combine(Environment.CurrentDirectory, "codebadger-unsaved-probe.html"), "html", realTimeout.Token,
        immutableSnapshot: true, pullDiagnostics: false);
    var actualError = new TaskCompletionSource<IReadOnlyList<EditorLanguageServerDiagnostic>>(TaskCreationOptions.RunContinuationsAsynchronously);
    actual.Diagnostics += (_, items) =>
    {
        if (items.Any(item => item.Message.Contains("property value expected", StringComparison.OrdinalIgnoreCase))) actualError.TrySetResult(items);
    };
    await actual.UpdateAsync("<style>.a { color: #zzzz; }</style>", realTimeout.Token);
    var errors = await actualError.Task.WaitAsync(realTimeout.Token);
    if (!errors.Any(item => item.Line == 1 && item.Severity == "error")) throw new Exception("HTML diagnostic was not mapped");
    Console.WriteLine("Real HTML language-server snapshot test passed.");
}
var installRoot = Environment.GetEnvironmentVariable("CODEBADGER_TEST_INSTALL_ROOT");
if (!string.IsNullOrEmpty(installRoot))
{
    var installer = new EditorWebLanguageTools(installRoot, name => Task.FromResult<Stream>(File.OpenRead(Path.Combine(Environment.CurrentDirectory, "Resources", "Raw", name))));
    using var installTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    var installed = await installer.EnsureAsync(installTimeout.Token);
    var reused = await installer.EnsureAsync(installTimeout.Token);
    if (installed != reused || !File.Exists(installed.Node) || !File.Exists(installed.TypeScriptServer) || !File.Exists(installed.HtmlServer)) throw new Exception("Editor tools installation failed");
    await using var actual = await EditorLanguageServerSession.StartAsync(
        EditorLanguageServerConnection.Start(installed.Node, [installed.TypeScriptServer, "--stdio"], Environment.CurrentDirectory), Environment.CurrentDirectory,
        Path.Combine(Environment.CurrentDirectory, "codebadger-unsaved-probe.ts"), "typescript", installTimeout.Token,
        new { tsserver = new { path = installed.TypeScript } }, immutableSnapshot: true);
    var failure = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    actual.Diagnostics += (_, items) => { if (items.Any(x => x.Message.Contains("not assignable", StringComparison.OrdinalIgnoreCase))) failure.TrySetResult(true); };
    await actual.UpdateAsync("const n: number = \"wrong\";", installTimeout.Token);
    await failure.Task.WaitAsync(installTimeout.Token);
    var htmlConnection = EditorLanguageServerConnection.Start(installed.Node, [installed.HtmlServer, "--stdio"], Environment.CurrentDirectory,
        configuration: new Dictionary<string, object> { ["css"] = new { lint = new { } }, ["html"] = new { }, ["javascript"] = new { }, ["js/ts"] = new { } });
    await using var managedHtml = await EditorLanguageServerSession.StartAsync(htmlConnection, Environment.CurrentDirectory,
        Path.Combine(Environment.CurrentDirectory, "codebadger-unsaved-probe.html"), "html", installTimeout.Token,
        immutableSnapshot: true, pullDiagnostics: false);
    var htmlFailure = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    managedHtml.Diagnostics += (_, items) => { if (items.Any(x => x.Severity == "error")) htmlFailure.TrySetResult(true); };
    await managedHtml.UpdateAsync("<style>.a { color: #zzzz; }</style>", installTimeout.Token);
    await htmlFailure.Task.WaitAsync(installTimeout.Token);
    Console.WriteLine("Managed tools installation and TypeScript diagnostics passed.");
}
Console.WriteLine("Editor language-server transport tests passed.");
