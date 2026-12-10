using CodeBadger.Services;

namespace CodeBadger.Models
{
    public sealed class RepositoryBuildCommand
    {
        public string Name { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string ProjectType { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
    }
}

namespace ProjectDetection
{
    internal static class Program
    {
        private static void Main()
        {
            var parent = Environment.GetEnvironmentVariable("CODEBADGER_TEST_TEMP") ?? Path.GetTempPath();
            var root = Path.Combine(parent, "codebadger-project-detection-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Add(root, "src/App/App.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
                Add(root, "tests/Unit Tests/Unit.csproj", "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
                Add(root, "tests/Runner/Runner.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
                Add(root, "tests/Sdk/Sdk.csproj", "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
                Add(root, "node_modules/ignored/Bad.csproj", "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
                Add(root, "src/Other/NotTest.csproj", "<Project><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
                Add(root, "src/SmokeTest/SmokeTest.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
                var actions = new RepositoryProjectDetectionService().Detect(root);
                Expect(actions, $"dotnet test \"{Path.Combine("tests", "Unit Tests", "Unit.csproj")}\"");
                Expect(actions, $"dotnet test \"{Path.Combine("tests", "Sdk", "Sdk.csproj")}\"");
                Expect(actions, $"dotnet run --project \"{Path.Combine("tests", "Runner", "Runner.csproj")}\"");
                ExpectCategory(actions, $"dotnet test \"{Path.Combine("tests", "Unit Tests", "Unit.csproj")}\"", CodeBadger.Models.RepositoryBuildCommandCategories.UnitTests);
                ExpectCategory(actions, $"dotnet run --project \"{Path.Combine("tests", "Runner", "Runner.csproj")}\"", CodeBadger.Models.RepositoryBuildCommandCategories.TestPrograms);
                var legacy = new CodeBadger.Models.RepositoryBuildCommand { Name = "Build .NET", Command = "dotnet build" };
                if (CodeBadger.Models.RepositoryBuildCommandCategories.Resolve(legacy) != CodeBadger.Models.RepositoryBuildCommandCategories.Build)
                    throw new InvalidOperationException("Legacy build action was not categorized.");
                legacy.Category = CodeBadger.Models.RepositoryBuildCommandCategories.Custom;
                if (CodeBadger.Models.RepositoryBuildCommandCategories.Resolve(legacy) != CodeBadger.Models.RepositoryBuildCommandCategories.Custom)
                    throw new InvalidOperationException("Explicit category was not preserved.");
                var renamed = new CodeBadger.Models.RepositoryBuildCommand { Name = "My tests", Category = CodeBadger.Models.RepositoryBuildCommandCategories.UnitTests };
                if (CodeBadger.Models.RepositoryBuildCommandCategories.Resolve(renamed) != CodeBadger.Models.RepositoryBuildCommandCategories.UnitTests)
                    throw new InvalidOperationException("Renamed action lost its category.");
                if (actions.Any(action => action.Command.StartsWith("dotnet test", StringComparison.Ordinal) && action.Command.Contains("NotTest.csproj", StringComparison.Ordinal)) ||
                    actions.Any(action => action.Command.StartsWith("dotnet run", StringComparison.Ordinal) && action.Command.Contains("SmokeTest.csproj", StringComparison.Ordinal)) ||
                    actions.Any(action => action.Command.Contains("node_modules", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Incorrect project classified as a test.");

                Add(root, "App.sln", "");
                actions = new RepositoryProjectDetectionService().Detect(root);
                Expect(actions, "dotnet build \"App.sln\"");
                Expect(actions, $"dotnet run --project \"{Path.Combine("tests", "Runner", "Runner.csproj")}\"");

                var repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
                actions = new RepositoryProjectDetectionService().Detect(repo);
                Expect(actions, $"dotnet run --project \"{Path.Combine("tests", "GitBranchCheckout", "GitBranchCheckout.csproj")}\"");
                Expect(actions, $"dotnet run --project \"{Path.Combine("tests", "GitSubmoduleUrls", "GitSubmoduleUrls.csproj")}\"");
                Expect(actions, $"dotnet run --project \"{Path.Combine("tests", "MacSandboxHelper", "MacSandboxHelper.csproj")}\"");
                Console.WriteLine("PASS: project detection finds standard and standalone tests without misclassifying applications.");
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        private static void Add(string root, string relative, string contents)
        {
            var path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
        }

        private static void Expect(IReadOnlyList<CodeBadger.Models.RepositoryBuildCommand> actions, string command)
        {
            if (!actions.Any(action => action.Command == command))
                throw new InvalidOperationException($"Expected action not found: {command}");
        }

        private static void ExpectCategory(IReadOnlyList<CodeBadger.Models.RepositoryBuildCommand> actions, string command, string category)
        {
            var action = actions.First(candidate => candidate.Command == command);
            if (action.Category != category)
                throw new InvalidOperationException($"Unexpected category for {command}: {action.Category}");
        }
    }
}
