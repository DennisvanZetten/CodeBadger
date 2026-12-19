using CodeBadger.Services;

var selected = new[] { "Functional", "Problems" };
var prompt = RepositoryAnalysisService.BuildPrompt(selected, "Repository sample", "Demo");
Assert(prompt.Contains("Functional: improvements to the application's own user-facing capabilities"), "Functional analysis must describe user-facing capabilities.");
Assert(prompt.Contains("Do not report implementation details, crashes, exceptions"), "Functional analysis must exclude technical defects.");
Assert(prompt.Contains("Problems: concrete suspected defects"), "Problems must include suspected defects.");
Assert(prompt.Contains("Technical: substantial application-wide or cross-cutting"), "Technical analysis must request broad architectural improvements.");
Assert(prompt.Contains("Functional, Problems"), "Selected categories must appear in the prompt.");

const string response = """
{"recommendations":[
  {"title":"User workflow", "category":"functional", "description":"Improve the workflow."},
  {"title":"Crash", "category":"Problems", "description":"A suspected crash."},
  {"title":"Architecture", "category":"Technical", "description":"Improve the architecture."},
  {"title":"Unspecified", "category":"", "description":"Missing category."}
]}
""";
var recommendations = RepositoryAnalysisService.ParseRecommendations(response, selected);
Assert(recommendations.Count == 2, "Only recommendations in selected categories should be retained.");
Assert(recommendations[0].Category == "Functional" && recommendations[1].Category == "Problems", "Categories should be normalized.");
Assert(RepositoryAnalysisService.ParseRecommendations("{\"recommendations\":[]}", selected).Count == 0, "An empty result must remain empty.");

var root = Path.Combine(Path.GetTempPath(), "codebadger-analysis-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(root, "feature-a"));
Directory.CreateDirectory(Path.Combine(root, "feature-b"));
try
{
    await File.WriteAllTextAsync(Path.Combine(root, "README.md"), "Overview " + new string('x', 10000));
    await File.WriteAllTextAsync(Path.Combine(root, "feature-a", "first.cs"), "class First { }");
    await File.WriteAllTextAsync(Path.Combine(root, "feature-b", "second.cs"), "class Second { }");
    var service = new RepositoryAnalysisService();
    var (context, count) = await service.ReadRepositoryContextAsync(root, maxCharacters: 8000);
    Assert(count == 3 && context.Contains("feature-a/first.cs") && context.Contains("feature-b/second.cs"), "Context should cover multiple areas of the repository.");
    Assert(context.Length <= 8000, "Context must respect the input budget.");
    Assert(!context.Contains(new string('x', 6001)), "A single file must not consume the entire context.");
    Assert(context.Contains("[Middle excerpt]") && context.Contains("[End excerpt]"), "Large files must include more than their header.");
    await File.WriteAllTextAsync(Path.Combine(root, "feature-a", "first.csproj"), "<Project />");
    var scoped = await service.ReadRepositoryContextAsync(root, projectPath: "feature-a/first.csproj");
    Assert(scoped.Context.Contains("feature-a/first.cs") && !scoped.Context.Contains("feature-b/second.cs"), "Project selection must exclude other project directories.");
    var repositoryId = Guid.NewGuid();
    var firstRun = new RepositoryAnalysisRun();
    var secondRun = new RepositoryAnalysisRun();
    await service.SaveAsync(repositoryId, firstRun);
    await service.SaveAsync(repositoryId, secondRun);
    await service.RemoveAsync(repositoryId, firstRun.Id);
    var remaining = await service.LoadAsync(repositoryId);
    Assert(remaining.Count == 1 && remaining[0].Id == secondRun.Id, "Deleting a run must preserve other runs.");
    await service.RemoveAsync(repositoryId, null);
    Assert((await service.LoadAsync(repositoryId)).Count == 0, "Clear all must remove history.");
}
finally { Directory.Delete(root, true); }

var prompts = new List<string>();
var stages = new List<string>();
var result = await RepositoryAnalysisService.AnalyzeAsync(["Functional"], new string('a', 35000), "Demo", 48000,
    (request, token) =>
    {
        prompts.Add(request);
        Assert(request.Length <= 48000, "Each AI request must respect its input limit.");
        if (request.Contains("independent quality reviewer"))
            return Task.FromResult("{\"recommendations\":[{\"title\":\"End-to-end workflow\",\"description\":\"Product improvement\",\"category\":\"Functional\",\"priority\":\"Critical\"}]}");
        if (request.StartsWith("Act as a repository researcher") || request.StartsWith("Synthesize"))
            return Task.FromResult("The application supports an existing workflow. Evidence: README.md.");
        return Task.FromResult(response);
    }, message => { stages.Add(message); return Task.CompletedTask; }, language: "nl");
Assert(result.ContextBatches == 2 && result.AiCalls >= 6, "Analysis must research, synthesize, analyze and review instead of making one call.");
Assert(result.Recommendations.Count == 1 && result.Recommendations[0].Title == "End-to-end workflow", "Only quality-reviewed recommendations may be returned.");
Assert(result.Recommendations[0].Priority == "Critical", "Recommendations should retain priority for ordering.");
Assert(stages.Any(stage => stage.Contains("Quality review")), "Progress must report quality review.");
Assert(stages.Any(stage => stage.Contains("completed in")) && stages.Any(stage => stage.Contains("draft recommendations")), "Progress must report completed AI calls and intermediate results.");
Assert(prompts.All(request => request.Contains("Dutch (Nederlands)")), "Every analysis stage must receive the user's selected language.");

var openFinding = result.Recommendations[0];
var resolvedFinding = new RepositoryAnalysisRecommendation { Id = Guid.NewGuid(), Title = "Old crash", Category = "Problems", Description = "Can crash" };
var rescanRequests = 0;
var checkedCount = await RepositoryAnalysisService.RescanAsync([openFinding, resolvedFinding], "current source", "Demo", "nl", 48000,
    (request, token) =>
    {
        rescanRequests++;
        Assert(request.Contains("Dutch (Nederlands)"), "Rescan must use the user's language.");
        return Task.FromResult($"{{\"results\":[{{\"id\":\"{openFinding.Id}\",\"status\":\"Open\",\"evidence\":\"Source still contains this pattern.\"}},{{\"id\":\"{resolvedFinding.Id}\",\"status\":\"Resolved\",\"evidence\":\"Current implementation validates the value.\"}}]}}");
    }, _ => Task.CompletedTask);
Assert(checkedCount == 2 && rescanRequests == 1, "A rescan should check each saved finding in one request.");
Assert(openFinding.RescanStatus == "Open" && resolvedFinding.RescanStatus == "Resolved", "Rescan statuses should be stored on each finding.");
var packageAuditJson = """
    {"projects":[{"frameworks":[{"transitivePackages":[{"id":"Snappier","resolvedVersion":"1.0.0","vulnerabilities":[{"severity":"High","advisoryurl":"https://example.test/GHSA"}]}]}]}]}
    """;
var audited = RepositoryAnalysisService.ParseNuGetAuditOutput(packageAuditJson, "CodeBadger.csproj");
Assert(audited.Count == 1 && audited[0].Package == "Snappier" && audited[0].Severity == "High", "NuGet CLI audit JSON should parse transitive package vulnerabilities.");
var noisyAudit = RepositoryAnalysisService.ParseNuGetAuditOutput("SDK warning: package audit\n" + packageAuditJson + "\nFinished.", "CodeBadger.csproj");
Assert(noisyAudit.Count == 1 && noisyAudit[0].Package == "Snappier", "Warnings surrounding NuGet JSON must not break the audit.");
try
{
    RepositoryAnalysisService.ParseNuGetAuditOutput("{\"projects\":[],\"errors\":[\"Feed unavailable\"]}", "CodeBadger.csproj");
    throw new InvalidOperationException("Failed audit must not be accepted as a clean report.");
}
catch (System.Text.Json.JsonException) { }
var priorityOrder = RepositoryAnalysisService.OrderByPriority([
    new RepositoryAnalysisRecommendation { Title = "Low", Priority = "Low" },
    new RepositoryAnalysisRecommendation { Title = "Critical", Priority = "Critical" },
    new RepositoryAnalysisRecommendation { Title = "Unknown", Priority = "Other" },
    new RepositoryAnalysisRecommendation { Title = "High", Priority = "High" }
]).Select(item => item.Title).ToArray();
Assert(priorityOrder.SequenceEqual(["Critical", "High", "Low", "Unknown"]), "Findings should sort by descending priority with unknown values last.");
var auditRecommendations = RepositoryAnalysisService.BuildNuGetVulnerabilityRecommendations([
    new RepositoryPackageVulnerability("CodeBadger.csproj", "Snappier", "1.0.0", "High", ["https://example.test/GHSA"]),
    new RepositoryPackageVulnerability("CodeBadger.csproj", "SharpCompress", "0.30.1", "Moderate", ["https://example.test/GHSA-M"])
]);
Assert(auditRecommendations.Count == 2 && auditRecommendations[0].Priority == "High" &&
       auditRecommendations[0].Description.Contains("https://example.test/GHSA"),
    "Known package advisories should remain actionable findings with their severity and links.");

Assert(RepositoryAnalysisService.ParseRecommendations("Here is the analysis:\n```json\n" + response + "\n```\nEnd.", selected).Count == 2,
    "JSON surrounded by prose and fences must be accepted.");
Assert(RepositoryAnalysisService.ParseRecommendations("{\"recommendations\":[],}", selected).Count == 0,
    "Trailing commas must be accepted.");
try
{
    RepositoryAnalysisService.ParseRecommendations("{\"recommendations\":[", selected);
    throw new InvalidOperationException("Truncated JSON must not be accepted.");
}
catch (FormatException) { }
var repairs = 0;
var recovered = await RepositoryAnalysisService.AnalyzeAsync(["Problems"], "Source", "Demo", 48000,
    (request, token) =>
    {
        if (request.Contains("Act as a repository researcher") || request.Contains("Synthesize")) return Task.FromResult("Overview");
        if (request.Contains("Convert the following")) { repairs++; return Task.FromResult("{\"recommendations\":[{\"title\":\"Possible crash\",\"description\":\"Potential null failure\",\"category\":\"Problems\"}]}"); }
        return Task.FromResult("An unformatted analysis response.");
    }, _ => Task.CompletedTask);
Assert(repairs == 2 && recovered.Recommendations.Count == 1 && recovered.Recommendations[0].Category == "Problems",
    "Draft and review formatting failures must each recover once without bypassing category validation.");
Console.WriteLine("Repository analysis classification, formatting recovery and context checks passed.");

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

namespace Microsoft.Maui.Storage
{
    public static class FileSystem
    {
        public static string AppDataDirectory => Path.GetTempPath();
    }
}

namespace CodeBadger.Models
{
    public static class TicketSystems { }
    public class RepositoryEntry { }
}
