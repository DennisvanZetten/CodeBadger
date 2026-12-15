using System.Text.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Text.RegularExpressions;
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
                                             path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        var csproj = files.Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        var projectKinds = csproj.ToDictionary(path => path, path => DetectTestProject(repositoryPath, path));
        if (solutions.Length > 0)
        {
            foreach (var solution in solutions)
            {
                var relative = Path.GetRelativePath(repositoryPath, solution);
                var name = solutions.Length == 1 ? ".NET" : $".NET ({relative})";
                var targetArgument = $" \"{relative}\"";
                results.Add(new RepositoryBuildCommand { Name = $"Build {name}", Command = "dotnet build" + targetArgument, ProjectType = ".NET", Category = RepositoryBuildCommandCategories.Build });
            }
        }
        else
        {
            var buildProjects = csproj.Where(project => projectKinds[project] == TestProjectKind.None).ToArray();
            foreach (var project in buildProjects)
            {
                var relative = Path.GetRelativePath(repositoryPath, project);
                var name = buildProjects.Length == 1 ? ".NET" : $".NET ({relative})";
                var targetArgument = $" \"{relative}\"";
                results.Add(new RepositoryBuildCommand { Name = $"Build {name}", Command = "dotnet build" + targetArgument, ProjectType = ".NET", Category = RepositoryBuildCommandCategories.Build });
            }
        }

        foreach (var project in csproj)
        {
            var kind = projectKinds[project];
            if (kind == TestProjectKind.None && IsRunnableProject(project))
            {
                var runRelative = Path.GetRelativePath(repositoryPath, project);
                var projectName = Path.GetFileNameWithoutExtension(project);
                results.Add(new RepositoryBuildCommand
                {
                    Name = $"{projectName}",
                    Command = $"dotnet run --project \"{runRelative}\"",
                    ProjectType = ".NET",
                    Category = RepositoryBuildCommandCategories.Run
                });
                foreach (var profile in DetectLaunchProfiles(project))
                {
                    var profileArgument = profile.CommandName switch
                    {
                        "Project" => $"--launch-profile \"{profile.Name}\"",
                        "MsixPackage" when OperatingSystem.IsWindows() => $"--launch-profile \"{profile.Name}\"",
                        "MsixPackage" when OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS() => "-f net11.0-maccatalyst",
                        "Docker" => "--launch-profile Docker",
                        _ => null
                    };
                    if (profileArgument is null)
                        continue;
                    var profileName = profile.CommandName == "MsixPackage" && (OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS())
                        ? "Mac Catalyst"
                        : profile.Name;
                    results.Add(new RepositoryBuildCommand
                    {
                        Name = $"{projectName}: {profileName}",
                        Command = $"dotnet run --project \"{runRelative}\" {profileArgument}",
                        ProjectType = ".NET",
                        Category = RepositoryBuildCommandCategories.Run
                    });
                }
            }
            if (kind == TestProjectKind.None)
                continue;
            var relative = Path.GetRelativePath(repositoryPath, project);
            var command = kind == TestProjectKind.Standard
                ? $"dotnet test \"{relative}\""
                : $"dotnet run --project \"{relative}\"";
            results.Add(new RepositoryBuildCommand
            {
                Name = kind == TestProjectKind.Standard ? $"Unit tests ({relative})" : $"Test program ({relative})",
                Command = command,
                ProjectType = ".NET",
                Category = kind == TestProjectKind.Standard ? RepositoryBuildCommandCategories.UnitTests : RepositoryBuildCommandCategories.TestPrograms
            });
        }

        var composeFiles = files.Where(IsDockerComposeFile).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var composeFile in composeFiles)
        {
            var relative = Path.GetRelativePath(repositoryPath, composeFile);
            var fileName = Path.GetFileName(relative);
            if (IsComposeOverride(fileName))
                continue;
            var composeDirectory = Path.GetDirectoryName(relative);
            AddComposeRunTargets(results, composeDirectory, [relative], $"Docker Compose ({relative})");

            var directoryAbsolute = Path.GetDirectoryName(composeFile)!;
            var siblingOverrides = composeFiles.Where(path =>
            {
                var candidateName = Path.GetFileName(path);
                return string.Equals(Path.GetDirectoryName(path), directoryAbsolute, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                           ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                       IsComposeOverride(candidateName) && IsComposeOverrideForBase(fileName, candidateName);
            });
            foreach (var overrideFile in siblingOverrides)
            {
                var relativeOverride = Path.GetRelativePath(repositoryPath, overrideFile);
                var profileName = GetComposeOverrideLabel(Path.GetFileName(overrideFile));
                AddComposeRunTargets(results, composeDirectory, [relative, relativeOverride],
                    $"Docker Compose {profileName} ({relative})");
            }
        }

        AddRepositoryDockerHelperTargets(repositoryPath, files, results);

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
                foreach (var script in scripts.EnumerateObject()
                             .Where(property => property.Name.StartsWith("build", StringComparison.OrdinalIgnoreCase) &&
                                                property.Value.ValueKind == JsonValueKind.String &&
                                                !string.IsNullOrWhiteSpace(property.Value.GetString()))
                             .OrderBy(property => property.Name, StringComparer.OrdinalIgnoreCase))
                {
                    results.Add(new RepositoryBuildCommand
                    {
                        Name = script.Name.Equals("build", StringComparison.OrdinalIgnoreCase)
                            ? $"Build {packageName}"
                            : $"Build {packageName} ({script.Name})",
                        Command = $"{manager} {directoryArgument}run {script.Name}",
                        ProjectType = "React",
                        Category = RepositoryBuildCommandCategories.Build
                    });
                }
                if (HasScript(scripts, "test"))
                    results.Add(new RepositoryBuildCommand { Name = $"Test {packageName}", Command = $"{manager} {directoryArgument}run test", ProjectType = "React", Category = RepositoryBuildCommandCategories.Tests });
                if (HasScript(scripts, "test:ci"))
                    results.Add(new RepositoryBuildCommand { Name = $"Test {packageName} (CI)", Command = $"{manager} {directoryArgument}run test:ci", ProjectType = "React", Category = RepositoryBuildCommandCategories.Tests });
            }
            catch (JsonException) { }
            catch (IOException) { }
        }

        return results;
    }

    public IReadOnlyList<string> DetectComposeServices(string repositoryPath)
    {
        if (!Directory.Exists(repositoryPath))
            return [];
        var services = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in EnumerateFiles(repositoryPath).Where(IsDockerComposeFile))
        {
            var fileName = Path.GetFileName(file);
            if (IsComposeOverride(fileName))
                continue;
            try
            {
                var lines = File.ReadAllLines(file);
                var inServices = false;
                foreach (var line in lines)
                {
                    if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
                    {
                        inServices = line.TrimEnd().Equals("services:", StringComparison.Ordinal);
                        continue;
                    }
                    if (!inServices)
                        continue;
                    var match = Regex.Match(line, @"^ {2}([A-Za-z0-9_.-]+):\s*(?:#.*)?$");
                    if (match.Success)
                        services.Add(match.Groups[1].Value);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
        return services.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public IReadOnlyList<RepositoryProjectTarget> DetectProjects(string repositoryPath)
    {
        if (!Directory.Exists(repositoryPath))
            return [];
        var files = EnumerateFiles(repositoryPath).ToArray();
        var projectPaths = files.Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToArray();
        var solutionProjects = new HashSet<string>(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var solution in files.Where(path => path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                                                      path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                if (solution.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (Match match in Regex.Matches(File.ReadAllText(solution), "\\\"([^\\\"]+\\.csproj)\\\"", RegexOptions.IgnoreCase))
                    {
                        var candidate = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(solution)!, match.Groups[1].Value));
                        if (File.Exists(candidate)) solutionProjects.Add(candidate);
                    }
                }
                else
                {
                    using var reader = XmlReader.Create(solution, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                    var document = XDocument.Load(reader);
                    foreach (var project in document.Descendants().Where(element => element.Name.LocalName == "Project"))
                    {
                        var relativePath = project.Attribute("Path")?.Value ?? project.Attribute("Include")?.Value;
                        if (string.IsNullOrWhiteSpace(relativePath)) continue;
                        var candidate = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(solution)!, relativePath));
                        if (File.Exists(candidate)) solutionProjects.Add(candidate);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
            {
            }
        }
        IEnumerable<string> includedProjects = solutionProjects.Count > 0 ? solutionProjects : projectPaths;
        return includedProjects
            .Select(path =>
            {
                var relative = Path.GetRelativePath(repositoryPath, path).Replace(Path.DirectorySeparatorChar, '/');
                var name = Path.GetFileNameWithoutExtension(path);
                var directory = Path.GetDirectoryName(relative)?.Replace(Path.DirectorySeparatorChar, '/');
                return new RepositoryProjectTarget(string.IsNullOrWhiteSpace(directory) ? name : $"{name} — {directory}", relative);
            })
            .OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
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

    private static IReadOnlyList<(string Name, string CommandName)> DetectLaunchProfiles(string projectPath)
    {
        var launchSettingsPath = Path.Combine(Path.GetDirectoryName(projectPath)!, "Properties", "launchSettings.json");
        if (!File.Exists(launchSettingsPath))
            return [];
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(launchSettingsPath));
            if (!document.RootElement.TryGetProperty("profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Object)
                return [];
            return profiles.EnumerateObject()
                .Where(profile => profile.Value.ValueKind == JsonValueKind.Object &&
                                  profile.Value.TryGetProperty("commandName", out var commandName) &&
                                  commandName.ValueKind == JsonValueKind.String &&
                                  commandName.GetString() is "Project" or "MsixPackage" or "Docker")
                .Select(profile => (profile.Name, profile.Value.GetProperty("commandName").GetString()!))
                .ToArray();
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsRunnableProject(string projectPath)
    {
        try
        {
            using var reader = XmlReader.Create(projectPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var project = XDocument.Load(reader);
            var sdk = project.Root?.Attribute("Sdk")?.Value ?? string.Empty;
            return sdk.Split(';', StringSplitOptions.RemoveEmptyEntries).Any(value =>
                       value.EndsWith(".Web", StringComparison.OrdinalIgnoreCase)) ||
                   project.Descendants().Any(element => element.Name.LocalName == "OutputType" &&
                       (element.Value.Trim().Equals("Exe", StringComparison.OrdinalIgnoreCase) ||
                        element.Value.Trim().Equals("WinExe", StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            return false;
        }
    }

    private static bool IsDockerComposeFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("compose.yml", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("compose.yaml", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("docker-compose.yml", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("docker-compose.yaml", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("docker-compose.", StringComparison.OrdinalIgnoreCase) &&
               (name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsComposeOverride(string fileName) =>
        fileName.Contains(".vs.", StringComparison.OrdinalIgnoreCase) ||
        fileName.Contains(".debug.", StringComparison.OrdinalIgnoreCase) ||
        fileName.Contains(".release.", StringComparison.OrdinalIgnoreCase);

    private static bool IsComposeOverrideForBase(string baseFileName, string overrideFileName)
    {
        var baseName = Path.GetFileNameWithoutExtension(baseFileName);
        return overrideFileName.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetComposeOverrideLabel(string fileName)
    {
        if (fileName.Contains(".vs.", StringComparison.OrdinalIgnoreCase))
            return "(Visual Studio Debug)";
        if (fileName.Contains(".debug.", StringComparison.OrdinalIgnoreCase))
            return "(Debug)";
        if (fileName.Contains(".release.", StringComparison.OrdinalIgnoreCase))
            return "(Release)";
        return "(Override)";
    }

    private static void AddComposeRunTargets(List<RepositoryBuildCommand> results, string? composeDirectory,
        IReadOnlyList<string> composeFiles, string name)
    {
        var args = new StringBuilder("docker compose");
        if (!string.IsNullOrEmpty(composeDirectory) && composeDirectory != ".")
            args.Append($" --project-directory \"{composeDirectory}\"");
        foreach (var composeFile in composeFiles)
            args.Append($" -f \"{composeFile}\"");
        args.Append(" up --build");
        var command = args.ToString();
        results.Add(new RepositoryBuildCommand
        {
            Name = name,
            Command = command,
            ProjectType = "Docker",
            Category = RepositoryBuildCommandCategories.Run
        });

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst())
        {
            results.Add(new RepositoryBuildCommand
            {
                Name = name.Replace("Docker Compose", "OrbStack Compose", StringComparison.Ordinal),
                Command = command.Replace("docker compose", "docker --context orbstack compose", StringComparison.Ordinal),
                ProjectType = "OrbStack",
                Category = RepositoryBuildCommandCategories.Run
            });
        }
    }

    private static void AddRepositoryDockerHelperTargets(string repositoryPath, IReadOnlyCollection<string> files,
        List<RepositoryBuildCommand> results)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsMacCatalyst())
            return;

        var helper = files.FirstOrDefault(path =>
            string.Equals(Path.GetRelativePath(repositoryPath, path).Replace(Path.DirectorySeparatorChar, '/'),
                "Docker/compose-build-up.sh", StringComparison.OrdinalIgnoreCase));
        if (helper is null)
            return;

        try
        {
            var contents = File.ReadAllText(helper);
            // This project helper obtains the Azure Artifacts token before builds and,
            // by default, pulls prebuilt images instead of rebuilding every service.
            if (!contents.Contains("VSS_NUGET_ACCESSTOKEN", StringComparison.Ordinal) ||
                !contents.Contains("--no-build", StringComparison.Ordinal))
                return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var repoName = Path.GetFileName(Path.TrimEndingDirectorySeparator(repositoryPath));
        var relativeHelper = Path.GetRelativePath(repositoryPath, helper).Replace(Path.DirectorySeparatorChar, '/');
        var scriptCommand = $"bash \"{relativeHelper}\"";
        results.Add(new RepositoryBuildCommand
        {
            Name = $"{repoName} (pull prebuilt containers)",
            Command = scriptCommand,
            ProjectType = "Docker",
            Category = RepositoryBuildCommandCategories.Run
        });
        results.Add(new RepositoryBuildCommand
        {
            Name = $"OrbStack ({repoName}, pull prebuilt containers)",
            Command = $"DOCKER_CONTEXT=orbstack {scriptCommand}",
            ProjectType = "OrbStack",
            Category = RepositoryBuildCommandCategories.Run
        });
    }

    private enum TestProjectKind { None, Standard, Executable }

    private static TestProjectKind DetectTestProject(string root, string projectPath)
    {
        try
        {
            using var reader = XmlReader.Create(projectPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var project = XDocument.Load(reader);
            var elements = project.Descendants().ToArray();
            var isExplicitlyNotTest = elements.Any(element => element.Name.LocalName == "IsTestProject" &&
                element.Value.Trim().Equals("false", StringComparison.OrdinalIgnoreCase));
            var isStandard = !isExplicitlyNotTest && (elements.Any(element => element.Name.LocalName == "IsTestProject" &&
                element.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) ||
                elements.Any(element => element.Name.LocalName == "PackageReference" &&
                    (element.Attribute("Include")?.Value ?? element.Attribute("Update")?.Value ?? "")
                        .Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase)));
            if (isStandard)
                return TestProjectKind.Standard;

            var executable = elements.Any(element => element.Name.LocalName == "OutputType" &&
                (element.Value.Trim().Equals("Exe", StringComparison.OrdinalIgnoreCase) ||
                 element.Value.Trim().Equals("WinExe", StringComparison.OrdinalIgnoreCase)));
            if (!executable)
                return TestProjectKind.None;

            var relative = Path.GetRelativePath(root, projectPath);
            var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var inTestDirectory = segments.Take(segments.Length - 1).Any(segment =>
                segment.Equals("test", StringComparison.OrdinalIgnoreCase) || segment.Equals("tests", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("unittests", StringComparison.OrdinalIgnoreCase) || segment.Equals("integrationtests", StringComparison.OrdinalIgnoreCase));
            // Executable projects under test folders are suggestions, not proof that
            // they are unit tests. They may require platform-specific setup or inputs.
            return inTestDirectory ? TestProjectKind.Executable : TestProjectKind.None;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            return TestProjectKind.None;
        }
    }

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
