using System.Diagnostics;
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
    public sealed record RepositoryProjectTarget(string Name, string RelativePath);
}

namespace ProjectDetection
{
    internal static class Program
    {
        private static async Task Main()
        {
            var parent = Environment.GetEnvironmentVariable("CODEBADGER_TEST_TEMP") ?? Path.GetTempPath();
            var root = Path.Combine(parent, "codebadger-project-detection-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Add(root, "src/App/App.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
                Add(root, "src/App/Properties/launchSettings.json", "{\"profiles\":{\"App\":{\"commandName\":\"Project\"},\"IIS Express\":{\"commandName\":\"IISExpress\"}}}");
                Add(root, "RootApp.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
                Add(root, "Properties/launchSettings.json", "{\"profiles\":{\"Windows Machine\":{\"commandName\":\"MsixPackage\"}}}");
                Add(root, "deploy/docker-compose.yml", "services:\n  api:\n    image: alpine");
                Add(root, "deploy/docker-compose.vs.debug.yml", "services:\n  test:\n    image: alpine");
                Add(root, "Docker/compose-build-up.sh", "export VSS_NUGET_ACCESSTOKEN=$(az keyvault secret show)\ndocker compose up --no-build");
                Add(root, "src/App/Dockerfile", "FROM scratch");
                Add(root, "tests/Unit Tests/Unit.csproj", "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
                Add(root, "tests/Runner/Runner.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
                Add(root, "tests/Sdk/Sdk.csproj", "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
                Add(root, "node_modules/ignored/Bad.csproj", "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
                Add(root, "src/Other/NotTest.csproj", "<Project><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
                Add(root, "src/SmokeTest/SmokeTest.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
                Add(root, "web/package.json", "{\"dependencies\":{\"react\":\"19.0.0\"},\"scripts\":{\"build\":\"next build\",\"build-local\":\"tsc --build --force && next build\",\"build:ci\":\"next build\",\"lint\":\"eslint .\"}}");
                var actions = new RepositoryProjectDetectionService().Detect(root);
                var detectedServices = new RepositoryProjectDetectionService().DetectComposeServices(root);
                Add(root, "App.sln", "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"App\", \"src/App/App.csproj\", \"{11111111-1111-1111-1111-111111111111}\"\nEndProject");
                var projectTargets = new RepositoryProjectDetectionService().DetectProjects(root);
                Expect(actions, $"dotnet test \"{Path.Combine("tests", "Unit Tests", "Unit.csproj")}\"");
                Expect(actions, $"dotnet test \"{Path.Combine("tests", "Sdk", "Sdk.csproj")}\"");
                Expect(actions, $"dotnet run --project \"{Path.Combine("tests", "Runner", "Runner.csproj")}\"");
                Expect(actions, $"dotnet run --project \"{Path.Combine("src", "App", "App.csproj")}\"");
                Expect(actions, $"dotnet run --project \"{Path.Combine("src", "App", "App.csproj")}\" --launch-profile \"App\"");
                if (OperatingSystem.IsMacOS())
                    Expect(actions, "dotnet run --project \"RootApp.csproj\" -f net11.0-maccatalyst");
                else if (OperatingSystem.IsWindows())
                    Expect(actions, "dotnet run --project \"RootApp.csproj\" --launch-profile \"Windows Machine\"");
                Expect(actions, "docker compose --project-directory \"deploy\" -f \"deploy/docker-compose.yml\" up --build");
                Expect(actions, "npm --prefix \"web\" run build");
                Expect(actions, "npm --prefix \"web\" run build-local");
                Expect(actions, "npm --prefix \"web\" run build:ci");
                if (!detectedServices.Contains("api", StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Compose services were not detected for the multi-service configuration picker.");
                if (!projectTargets.Any(project => project.RelativePath == "src/App/App.csproj") || projectTargets.Any(project => project.RelativePath == "RootApp.csproj"))
                    throw new InvalidOperationException("The solution project picker did not return only projects included in the solution.");
                Expect(actions, "docker compose --project-directory \"deploy\" -f \"deploy/docker-compose.yml\" -f \"deploy/docker-compose.vs.debug.yml\" up --build");
                if (OperatingSystem.IsMacOS())
                {
                    Expect(actions, "docker --context orbstack compose --project-directory \"deploy\" -f \"deploy/docker-compose.yml\" up --build");
                    Expect(actions, "bash \"Docker/compose-build-up.sh\"");
                    Expect(actions, "DOCKER_CONTEXT=orbstack bash \"Docker/compose-build-up.sh\"");
                }
                if (actions.Any(action => action.Name.Contains("docker-compose.vs.debug.yml", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Visual Studio override file was incorrectly offered as a standalone Compose target.");
                if (actions.Any(action => action.Name.Contains("Docker (src/App/Dockerfile)", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Individual Dockerfiles should not be listed as startup targets.");
                ExpectCategory(actions, $"dotnet run --project \"{Path.Combine("src", "App", "App.csproj")}\"", CodeBadger.Models.RepositoryBuildCommandCategories.Run);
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
                    actions.Any(action => CodeBadger.Models.RepositoryBuildCommandCategories.Resolve(action) == CodeBadger.Models.RepositoryBuildCommandCategories.TestPrograms && action.Command.Contains("SmokeTest.csproj", StringComparison.Ordinal)) ||
                    actions.Any(action => action.Command.Contains("node_modules", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Incorrect project classified as a test.");

                actions = new RepositoryProjectDetectionService().Detect(root);
                Expect(actions, "dotnet build \"App.sln\"");
                Expect(actions, $"dotnet run --project \"{Path.Combine("tests", "Runner", "Runner.csproj")}\"");

                var repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
                actions = new RepositoryProjectDetectionService().Detect(repo);
                Expect(actions, $"dotnet run --project \"{Path.Combine("tests", "GitBranchCheckout", "GitBranchCheckout.csproj")}\"");
                Expect(actions, $"dotnet run --project \"{Path.Combine("tests", "GitSubmoduleUrls", "GitSubmoduleUrls.csproj")}\"");
                Expect(actions, $"dotnet run --project \"{Path.Combine("tests", "MacSandboxHelper", "MacSandboxHelper.csproj")}\"");
                Console.WriteLine("PASS: project detection finds standard and standalone tests without misclassifying applications.");
                await RunDockerComposeIntegrationTestAsync(root);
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

        private static async Task RunDockerComposeIntegrationTestAsync(string root)
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("CODEBADGER_TEST_DOCKER"), "1", StringComparison.Ordinal))
            {
                Console.WriteLine("SKIP: Docker container integration test (set CODEBADGER_TEST_DOCKER=1 to enable).");
                return;
            }

            var dockerInfo = await RunProcessAsync("docker", ["info", "--format", "{{.ServerVersion}}"], root, TimeSpan.FromSeconds(20));
            if (dockerInfo.ExitCode != 0)
            {
                Console.WriteLine("SKIP: Docker daemon is unavailable; container integration test was not run.");
                return;
            }
            var composeVersion = await RunProcessAsync("docker", ["compose", "version"], root, TimeSpan.FromSeconds(20));
            if (composeVersion.ExitCode != 0)
            {
                Console.WriteLine("SKIP: Docker Compose is unavailable; container integration test was not run.");
                return;
            }

            var composeDirectory = Path.Combine(root, "docker-integration");
            Directory.CreateDirectory(composeDirectory);
            File.WriteAllText(Path.Combine(composeDirectory, "compose.yaml"), """
                services:
                  codebadger-detection-test:
                    image: alpine:3.21
                    command: ["sh", "-c", "sleep 120"]
                """);

            var composeArgs = new[] { "compose", "--project-directory", composeDirectory, "-f", "compose.yaml" };
            try
            {
                var up = await RunProcessAsync("docker", [.. composeArgs, "up", "-d"], composeDirectory, TimeSpan.FromMinutes(3));
                if (up.ExitCode != 0)
                    throw new InvalidOperationException($"Docker Compose could not start the test container: {up.Output}");

                var ps = await RunProcessAsync("docker", [.. composeArgs, "ps", "--status", "running", "--services"], composeDirectory, TimeSpan.FromSeconds(30));
                if (ps.ExitCode != 0 || !ps.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                        .Contains("codebadger-detection-test", StringComparer.Ordinal))
                    throw new InvalidOperationException($"The Docker Compose test container did not reach running state: {ps.Output}");

                Console.WriteLine("PASS: Docker Compose started and verified a temporary container.");
            }
            finally
            {
                var down = await RunProcessAsync("docker", [.. composeArgs, "down", "--volumes", "--remove-orphans"], composeDirectory, TimeSpan.FromMinutes(1));
                if (down.ExitCode != 0)
                    Console.Error.WriteLine($"WARNING: Docker integration test cleanup failed: {down.Output}");
            }
        }

        private static async Task<(int ExitCode, string Output)> RunProcessAsync(string fileName, IReadOnlyList<string> arguments,
            string workingDirectory, TimeSpan timeout)
        {
            var startInfo = new ProcessStartInfo(fileName)
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);

            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {fileName}.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var cancellation = new CancellationTokenSource(timeout);
            try { await process.WaitForExitAsync(cancellation.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                throw new TimeoutException($"{fileName} {string.Join(' ', arguments)} timed out after {timeout}.");
            }
            return (process.ExitCode, (await stdout) + (await stderr));
        }
    }
}
