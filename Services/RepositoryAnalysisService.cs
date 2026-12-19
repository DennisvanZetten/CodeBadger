using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using CodeBadger.Models;
using Microsoft.Maui.Storage;

namespace CodeBadger.Services;

public sealed class RepositoryAnalysisService
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", ".codebadger", "bin", "obj", "node_modules", "packages", "vendor", "dist", "build", "coverage"
    };
    private static readonly HashSet<string> IncludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".razor", ".cshtml", ".js", ".jsx", ".ts", ".tsx", ".py", ".java", ".kt", ".go", ".rs",
        ".php", ".rb", ".swift", ".m", ".mm", ".html", ".css", ".scss", ".sql", ".json", ".xml", ".yaml",
        ".yml", ".toml", ".md", ".csproj", ".sln", ".props", ".targets", ".sh", ".ps1"
    };
    private static readonly HashSet<string> ExcludedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", ".env.local", "secrets.json", "secrets.yaml", "secrets.yml", "id_rsa", "id_ed25519",
        "credentials.json", "service-account.json", "appsettings.secrets.json"
    };
    private readonly string _directory = Path.Combine(FileSystem.AppDataDirectory, "repository-analysis");

    public async Task<IReadOnlyList<RepositoryAnalysisRun>> LoadAsync(Guid repositoryId, CancellationToken cancellationToken = default)
    {
        var gate = Gates.GetOrAdd(repositoryId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var path = GetPath(repositoryId);
            if (!File.Exists(path)) return [];
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<List<RepositoryAnalysisRun>>(stream, cancellationToken: cancellationToken) ?? [];
        }
        catch (JsonException) { return []; }
        finally { gate.Release(); }
    }

    public async Task SaveAsync(Guid repositoryId, RepositoryAnalysisRun run, CancellationToken cancellationToken = default)
    {
        var gate = Gates.GetOrAdd(repositoryId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_directory);
            var path = GetPath(repositoryId);
            var runs = new List<RepositoryAnalysisRun>();
            if (File.Exists(path))
            {
                try
                {
                    await using var input = File.OpenRead(path);
                    runs = await JsonSerializer.DeserializeAsync<List<RepositoryAnalysisRun>>(input, cancellationToken: cancellationToken) ?? [];
                }
                catch (JsonException) { }
            }
            runs.RemoveAll(candidate => candidate.Id == run.Id);
            runs.Insert(0, run);
            if (runs.Count > 100) runs.RemoveRange(100, runs.Count - 100);
            var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(output, runs, cancellationToken: cancellationToken);
                File.Move(temporaryPath, path, true);
            }
            finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
        }
        finally { gate.Release(); }
    }

    public async Task<(string Context, int FilesRead)> ReadRepositoryContextAsync(string repositoryPath,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default, int maxCharacters = 180_000)
    {
        var root = Path.GetFullPath(repositoryPath);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Repository path does not exist: {repositoryPath}");
        var output = new StringBuilder();
        var filesRead = 0;
        const int maxFiles = 160;
        maxCharacters = Math.Clamp(maxCharacters, 0, 180_000);
        progress?.Report("Collecting repository files…");
        foreach (var file in EnumerateFiles(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ExcludedFileNames.Contains(Path.GetFileName(file))) continue;
            if (!IncludedExtensions.Contains(Path.GetExtension(file))) continue;
            if (filesRead >= maxFiles || output.Length >= maxCharacters) break;
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 256_000) continue;
                var content = await File.ReadAllTextAsync(file, cancellationToken);
                if (content.Contains('\0')) continue;
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                var remaining = maxCharacters - output.Length;
                output.Append("\n--- FILE: ").Append(relative).AppendLine(" ---\n");
                output.Append(content.AsSpan(0, Math.Min(content.Length, Math.Max(0, remaining))));
                output.AppendLine();
                filesRead++;
                if (filesRead % 10 == 0) progress?.Report($"Collected {filesRead} files…");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        progress?.Report($"Collected {filesRead} source files.");
        return (output.ToString(), filesRead);
    }

    public static IReadOnlyList<RepositoryAnalysisRecommendation> ParseRecommendations(string response)
    {
        var json = response.Trim();
        if (json.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = json.IndexOf('\n');
            var endFence = json.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewLine >= 0 && endFence > firstNewLine)
                json = json[(firstNewLine + 1)..endFence].Trim();
        }
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var items = root.ValueKind == JsonValueKind.Array ? root :
                root.TryGetProperty("recommendations", out var list) ? list : default;
            if (items.ValueKind == JsonValueKind.Array)
            {
                var parsed = items.EnumerateArray().Select(item => new RepositoryAnalysisRecommendation
                {
                    Title = GetString(item, "title"),
                    Description = GetString(item, "description", "recommendation", "details"),
                    Priority = GetString(item, "priority", "severity"),
                    Category = GetString(item, "category", "area"),
                    Files = GetFiles(item)
                }).Where(item => !string.IsNullOrWhiteSpace(item.Title) || !string.IsNullOrWhiteSpace(item.Description)).ToList();
                return parsed;
            }
        }
        catch (JsonException) { }
        var fallback = response.Trim();
        return string.IsNullOrWhiteSpace(fallback) ? [] : [new RepositoryAnalysisRecommendation
        {
            Title = "Analysis results", Description = fallback, Priority = "Normal", Category = "General"
        }];
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<string> directories;
            try { directories = Directory.EnumerateDirectories(directory).ToArray(); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var child in directories)
            {
                if (!ExcludedDirectories.Contains(Path.GetFileName(child))) pending.Push(child);
            }
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(directory).ToArray(); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var file in files) yield return file;
        }
    }

    private static string GetString(JsonElement item, params string[] keys)
    {
        foreach (var key in keys)
            if (item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static List<string> GetFiles(JsonElement item)
    {
        if (!item.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return [];
        return files.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString() ?? string.Empty).Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
    }

    private string GetPath(Guid repositoryId) => Path.Combine(_directory, repositoryId.ToString("N") + ".json");
}

public sealed class RepositoryAnalysisRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public List<string> Areas { get; set; } = [];
    public string Summary { get; set; } = string.Empty;
    public string Status { get; set; } = "Completed";
    public List<RepositoryAnalysisRecommendation> Recommendations { get; set; } = [];
}

public sealed class RepositoryAnalysisRecommendation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Priority { get; set; } = "Normal";
    public string Category { get; set; } = string.Empty;
    public List<string> Files { get; set; } = [];
    public string TicketNumber { get; set; } = string.Empty;
    public string TicketUrl { get; set; } = string.Empty;
}
