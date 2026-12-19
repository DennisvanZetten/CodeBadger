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
    await File.WriteAllTextAsync(Path.Combine(root, "README.md"), "Overview " + new string('x', 2000));
    await File.WriteAllTextAsync(Path.Combine(root, "feature-a", "first.cs"), "class First { }");
    await File.WriteAllTextAsync(Path.Combine(root, "feature-b", "second.cs"), "class Second { }");
    var service = new RepositoryAnalysisService();
    var (context, count) = await service.ReadRepositoryContextAsync(root, maxCharacters: 5000);
    Assert(count == 3 && context.Contains("feature-a/first.cs") && context.Contains("feature-b/second.cs"), "Context should cover multiple areas of the repository.");
    Assert(context.Length <= 5000, "Context must respect the input budget.");
    Assert(!context.Contains(new string('x', 1700)), "A single file must not consume the entire context.");
}
finally { Directory.Delete(root, true); }

Console.WriteLine("Repository analysis classification and context checks passed.");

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

namespace CodeBadger.Models { }
