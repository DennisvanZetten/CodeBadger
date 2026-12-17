// Builds outside the repository so generated assembly attributes cannot enter the MAUI build.
import assert from "node:assert/strict";
import { mkdtemp, readFile, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { spawnSync } from "node:child_process";

const directory = await mkdtemp("/private/var/folders/fd/4l5nrg3n0kz6nktvcxm_jxk80000gp/T/opencode/codebadger-session-storage-");
const models = await readFile(new URL("../Models/LauncherSettings.cs", import.meta.url), "utf8");
const start = models.indexOf("public sealed class CodeBadgerTerminalState\n");
const end = models.indexOf("public static class TicketSystems", start);
assert(start >= 0 && end > start);
await writeFile(join(directory, "Models.cs"), "namespace CodeBadger.Models;\n" + models.slice(start, end));
await writeFile(join(directory, "Service.cs"), await readFile(new URL("../Services/CodeBadgerTerminalStateService.cs", import.meta.url), "utf8"));
await writeFile(join(directory, "Storage.csproj"), `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup></Project>`);
await writeFile(join(directory, "Program.cs"), `
using System.Text.Json;
using CodeBadger.Models;
using CodeBadger.Services;
using Microsoft.Extensions.Logging.Abstractions;

static void Check(bool value, string message) { if (!value) throw new Exception(message); }
Directory.CreateDirectory(FileSystem.AppDataDirectory);
var repository = Guid.NewGuid();
var otherRepository = Guid.NewGuid();
var active = new CodeBadgerTerminalSessionState { Title = "Active", Messages = [new() { Text = "active content" }] };
var closed = new CodeBadgerTerminalSessionState { Title = "Closed", Messages = [new() { Text = "preserved archive" }] };
var other = new CodeBadgerTerminalSessionState { Title = "Other", Messages = [new() { Text = "other repository content" }] };
var original = JsonSerializer.Serialize(new[] {
    new CodeBadgerTerminalState { RepositoryId = repository, SelectedSessionId = active.Id, Sessions = [active], RecentlyClosedSessions = [closed] },
    new CodeBadgerTerminalState { RepositoryId = otherRepository, Sessions = [other] }
});
var legacyPath = Path.Combine(FileSystem.AppDataDirectory, "codebadger-terminal-sessions.json");
await File.WriteAllTextAsync(legacyPath, original);
var service = new CodeBadgerTerminalStateService(NullLogger<CodeBadgerTerminalStateService>.Instance);
var state = await service.LoadAsync(repository);
Check(state.Sessions.Single().Messages.Single().Text == "active content", "Migration preserves active history");
Check(state.SelectedSessionId == active.Id, "Migration preserves selected tab");
Check(state.RecentlyClosedSessions.Single().Title == "Closed", "Closed menu preserves titles");
Check(state.RecentlyClosedSessions.Single().Messages.Count == 0, "Normal load must not load closed history");
var folder = Path.Combine(FileSystem.AppDataDirectory, "terminal-sessions");
var otherPath = Path.Combine(folder, otherRepository.ToString("N"), other.Id.ToString("N") + ".json");
var closedPath = Path.Combine(folder, repository.ToString("N"), closed.Id.ToString("N") + ".json");
var otherBytes = await File.ReadAllBytesAsync(otherPath);
var closedBytes = await File.ReadAllBytesAsync(closedPath);
var otherTime = File.GetLastWriteTimeUtc(otherPath);
var closedTime = File.GetLastWriteTimeUtc(closedPath);
state.Sessions.Single().Messages.Add(new() { Text = "new content" });
await service.SaveAsync(state);
Check((await File.ReadAllBytesAsync(otherPath)).SequenceEqual(otherBytes), "Save must not rewrite other repositories");
Check(File.GetLastWriteTimeUtc(otherPath) == otherTime, "Other repository must not be touched");
Check((await File.ReadAllBytesAsync(closedPath)).SequenceEqual(closedBytes), "Summary save must not erase archived messages");
Check(File.GetLastWriteTimeUtc(closedPath) == closedTime, "Unchanged closed history must not be rewritten");
var activePath = Path.Combine(folder, repository.ToString("N"), active.Id.ToString("N") + ".json");
var activeTime = File.GetLastWriteTimeUtc(activePath);
await service.SaveAsync(state);
Check(File.GetLastWriteTimeUtc(activePath) == activeTime, "Unchanged sessions must not be rewritten");
var restored = await service.LoadSessionAsync(repository, closed.Id);
Check(restored!.Messages.Single().Text == "preserved archive", "Explicit restore must load complete history");
state.RecentlyClosedSessions.Clear();
await service.SaveAsync(state);
var all = await service.LoadAllAsync();
Check(all.Single(s => s.RepositoryId == repository).RecentlyClosedSessions.Single().Messages.Single().Text == "preserved archive", "Archives outside recent menu must remain searchable");
Check(await File.ReadAllTextAsync(legacyPath) == original, "Original file must remain an untouched recovery copy");
var restarted = new CodeBadgerTerminalStateService(NullLogger<CodeBadgerTerminalStateService>.Instance);
var reloaded = await restarted.LoadAsync(repository);
Check(reloaded.Sessions.Single().Messages.Count == 2, "Restart must not remigrate stale original data");
Check(reloaded.RecentlyClosedSessions.Count == 0, "Restart preserves the current recent menu");
await restarted.SaveAsync(reloaded);
Check(File.GetLastWriteTimeUtc(activePath) == activeTime, "Restart must also skip unchanged writes");
Console.WriteLine("Terminal session storage regression checks passed.");

public static class FileSystem {
    public static string AppDataDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "test-data");
}
`);
const result = spawnSync("dotnet", ["run", "--project", join(directory, "Storage.csproj")], { encoding: "utf8" });
process.stdout.write(result.stdout ?? "");
process.stderr.write(result.stderr ?? "");
assert.equal(result.status, 0, `Storage tests failed; artifacts: ${directory}`);
