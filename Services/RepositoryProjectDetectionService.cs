using System.Text.Json;
using CodeBadger.Models;

namespace CodeBadger.Services;

public sealed class RepositoryProjectDetectionService
{
    private const int MaximumDepth = 12;
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", "dist", "build", "coverage", ".next"
    };

    public IReadOnlyList<RepositoryBuildCommand> Detect(string repositoryPath)
    {
        if (!Directory.Exists(repositoryPath))
            return [];

        var files = EnumerateFiles(repositoryPath).ToArray();
        var results = new List<RepositoryBuildCommand>();
        var solutions = files.Where(path => path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                                             path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)).ToArray();
        var csproj = files.Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (solutions.Length > 0)
        {
            foreach (var solution in solutions)
            {
                var relative = Path.GetRelativePath(repositoryPath, solution);
                var name = solutions.Length == 1 ? ".NET" : $".NET ({Path.GetDirectoryName(relative)})";
                var targetArgument = $" \"{relative}\"";
                results.Add(new RepositoryBuildCommand { Name = $"Build {name}", Command = "dotnet build" + targetArgument, ProjectType = ".NET" });
                results.Add(new RepositoryBuildCommand { Name = $"Test {name}", Command = "dotnet test" + targetArgument, ProjectType = ".NET" });
            }
        }
        else
        {
            foreach (var project in csproj)
            {
                var relative = Path.GetRelativePath(repositoryPath, project);
                var name = csproj.Length == 1 ? ".NET" : $".NET ({Path.GetDirectoryName(relative)})";
                var targetArgument = $" \"{relative}\"";
                results.Add(new RepositoryBuildCommand { Name = $"Build {name}", Command = "dotnet build" + targetArgument, ProjectType = ".NET" });
                results.Add(new RepositoryBuildCommand { Name = $"Test {name}", Command = "dotnet test" + targetArgument, ProjectType = ".NET" });
            }
        }

        foreach (var packagePath in files.Where(path => Path.GetFileName(path).Equals("package.json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(packagePath));
                if (!document.RootElement.TryGetProperty("scripts", out var scripts) || scripts.ValueKind != JsonValueKind.Object ||
                    !HasReactDependency(document.RootElement))
                    continue;
                var packageDirectory = Path.GetDirectoryName(packagePath)!;
                var relativeDirectory = Path.GetRelativePath(repositoryPath, packageDirectory);
                var manager = SelectPackageManager(repositoryPath, packageDirectory);
                var directoryArgument = relativeDirectory == "." ? string.Empty : manager switch
                {
                    "npm" => $"--prefix \"{relativeDirectory}\" ",
                    "pnpm" => $"--dir \"{relativeDirectory}\" ",
                    "yarn" => $"--cwd \"{relativeDirectory}\" ",
                    _ => $"--cwd \"{relativeDirectory}\" "
                };
                var packageName = Path.GetRelativePath(repositoryPath, packageDirectory) == "."
                    ? "React frontend" : $"React frontend ({Path.GetRelativePath(repositoryPath, packageDirectory)})";
                if (HasScript(scripts, "build"))
                    results.Add(new RepositoryBuildCommand { Name = $"Build {packageName}", Command = $"{manager} {directoryArgument}run build", ProjectType = "React" });
                if (HasScript(scripts, "test"))
                    results.Add(new RepositoryBuildCommand { Name = $"Test {packageName}", Command = $"{manager} {directoryArgument}run test", ProjectType = "React" });
                if (HasScript(scripts, "test:ci"))
                    results.Add(new RepositoryBuildCommand { Name = $"Test {packageName} (CI)", Command = $"{manager} {directoryArgument}run test:ci", ProjectType = "React" });
            }
            catch (JsonException) { }
            catch (IOException) { }
        }

        return results;
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var pending = new Stack<(string Directory, int Depth)>();
        pending.Push((root, 0));
        while (pending.TryPop(out var item))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(item.Directory).ToArray(); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var file in files)
                yield return file;
            if (item.Depth >= MaximumDepth)
                continue;
            IEnumerable<string> directories;
            try { directories = Directory.EnumerateDirectories(item.Directory).ToArray(); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var directory in directories)
                if (!IgnoredDirectories.Contains(Path.GetFileName(directory)))
                    pending.Push((directory, item.Depth + 1));
        }
    }

    private static bool HasScript(JsonElement scripts, string name) => scripts.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString());

    private static bool HasReactDependency(JsonElement package)
    {
        foreach (var propertyName in new[] { "dependencies", "devDependencies" })
            if (package.TryGetProperty(propertyName, out var dependencies) && dependencies.ValueKind == JsonValueKind.Object &&
                dependencies.TryGetProperty("react", out _))
                return true;
        return false;
    }

    private static string SelectPackageManager(string repositoryPath, string packageDirectory)
    {
        if (File.Exists(Path.Combine(repositoryPath, "pnpm-lock.yaml")) || File.Exists(Path.Combine(packageDirectory, "pnpm-lock.yaml")))
            return "pnpm";
        if (File.Exists(Path.Combine(repositoryPath, "yarn.lock")) || File.Exists(Path.Combine(packageDirectory, "yarn.lock")))
            return "yarn";
        if (File.Exists(Path.Combine(repositoryPath, "bun.lockb")) || File.Exists(Path.Combine(repositoryPath, "bun.lock")) ||
            File.Exists(Path.Combine(packageDirectory, "bun.lockb")) || File.Exists(Path.Combine(packageDirectory, "bun.lock")))
            return "bun";
        return "npm";
    }
}
