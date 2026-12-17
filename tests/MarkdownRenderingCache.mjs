// Generate/build in the approved temp directory, never inside the MAUI source tree.
import assert from "node:assert/strict";
import { mkdtemp, readFile, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { spawnSync } from "node:child_process";

const directory = await mkdtemp("/private/var/folders/fd/4l5nrg3n0kz6nktvcxm_jxk80000gp/T/opencode/codebadger-markdown-cache-");
await writeFile(join(directory, "MarkdownContent.razor"), await readFile(new URL("../Components/Shared/MarkdownContent.razor", import.meta.url), "utf8"));
await writeFile(join(directory, "LocalizationService.cs"), await readFile(new URL("../Services/LocalizationService.cs", import.meta.url), "utf8"));
await writeFile(join(directory, "_Imports.razor"), "@using Microsoft.AspNetCore.Components\n");
await writeFile(join(directory, "Cache.csproj"), `<Project Sdk="Microsoft.NET.Sdk.Razor"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /><PackageReference Include="Markdig" Version="0.40.0" /></ItemGroup></Project>`);
await writeFile(join(directory, "Program.cs"), `
using System.Reflection;
using CodeBadger.Services;
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
var type = Assembly.GetExecutingAssembly().GetTypes().Single(t => t.Name == "MarkdownContent");
var component = Activator.CreateInstance(type)!;
const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
var language = new LocalizationService();
type.GetProperty("L", flags)!.SetValue(component, language);
void Set(string name, object? value) => type.GetProperty(name)!.SetValue(component, value);
string Html() => (string)type.GetProperty("RenderedHtml", flags)!.GetValue(component)!;
Set("Content", "# Answer\\n\\n");
var initial = Html();
for (var i = 0; i < 1000; i++) Check(ReferenceEquals(initial, Html()), "Unchanged content must reuse HTML");
Set("Content", "Updated answer");
Check(Html().Contains("Updated answer"), "Streaming changes must refresh HTML");
Set("Compact", true);
Set("Content", "");
Check(Html().Length == 0, "Empty messages must invalidate the cache");
Set("Content", "Example code");
var compact = Html();
Set("RepositoryPath", "/changed-repository");
Check(!ReferenceEquals(compact, Html()), "Repository changes must invalidate HTML");
var previousLanguage = Html();
language.SetLanguage("nl");
Check(!ReferenceEquals(previousLanguage, Html()), "Language changes must invalidate HTML");
Set("Compact", false);
Check(!ReferenceEquals(previousLanguage, Html()), "Presentation changes must invalidate HTML");
Console.WriteLine("Markdown cache regression checks passed.");
`);
const result = spawnSync("dotnet", ["run", "--project", join(directory, "Cache.csproj")], { encoding: "utf8" });
process.stdout.write(result.stdout ?? "");
process.stderr.write(result.stderr ?? "");
assert.equal(result.status, 0, `Markdown tests failed; artifacts: ${directory}`);
