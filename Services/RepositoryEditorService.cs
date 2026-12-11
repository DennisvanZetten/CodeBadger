namespace CodeBadger.Services;

public sealed class RepositoryEditorService
{
    private const int MaxFileSize = 2 * 1024 * 1024;
    private const int MaxTreeEntries = 2_000;
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea"
    };

    public IReadOnlyList<RepositoryEditorEntry> GetTree(string repositoryPath)
    {
        var root = GetRoot(repositoryPath);
        var count = 0;
        return ReadDirectory(root, root, ref count);
    }

    public async Task<string> ReadFileAsync(string repositoryPath, string relativePath, CancellationToken cancellationToken = default)
    {
        var path = ResolveFile(repositoryPath, relativePath);
        var info = new FileInfo(path);
        if (info.Length > MaxFileSize)
            throw new InvalidOperationException("This file is larger than the 2 MB editor limit.");

        var content = await File.ReadAllTextAsync(path, cancellationToken);
        if (content.Contains('\0'))
            throw new InvalidOperationException("Binary files cannot be opened in the editor.");
        return content;
    }

    public async Task SaveFileAsync(string repositoryPath, string relativePath, string expectedContent, string content,
        CancellationToken cancellationToken = default)
    {
        var path = ResolveFile(repositoryPath, relativePath);
        if (content.Length > MaxFileSize)
            throw new InvalidOperationException("This file is larger than the 2 MB editor limit.");

        var current = await File.ReadAllTextAsync(path, cancellationToken);
        if (!string.Equals(current, expectedContent, StringComparison.Ordinal))
            throw new InvalidOperationException("The file changed on disk since it was opened. Reload it before saving.");

        await File.WriteAllTextAsync(path, content, new System.Text.UTF8Encoding(false), cancellationToken);
    }

    public async Task<IReadOnlyList<RepositoryEditorSearchResult>> SearchAsync(string repositoryPath, string query,
        CancellationToken cancellationToken = default)
    {
        var results = new List<RepositoryEditorSearchResult>();
        var root = GetRoot(repositoryPath);
        var tree = GetTree(root);
        foreach (var file in FlattenFiles(tree))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(Path.Combine(root, file.RelativePath.Replace('/', Path.DirectorySeparatorChar))).Length > MaxFileSize)
                    continue;
                var content = await ReadFileAsync(root, file.RelativePath, cancellationToken);
                results.AddRange(SearchText(file.RelativePath, content, query, 200 - results.Count));
                if (results.Count >= 200)
                    break;
            }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return results;
    }

    public static IReadOnlyList<RepositoryEditorSearchResult> SearchText(string relativePath, string content, string query,
        int maxResults = 200)
    {
        if (string.IsNullOrWhiteSpace(query) || maxResults <= 0)
            return [];

        var results = new List<RepositoryEditorSearchResult>();
        var index = 0;
        var scannedIndex = 0;
        var line = 1;
        var lineStart = 0;
        while (results.Count < maxResults && (index = content.IndexOf(query, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            while (scannedIndex < index)
            {
                if (content[scannedIndex] == '\n')
                {
                    line++;
                    lineStart = scannedIndex + 1;
                }
                scannedIndex++;
            }
            var lineEnd = content.IndexOf('\n', index);
            if (lineEnd < 0) lineEnd = content.Length;
            var snippet = content[lineStart..lineEnd].TrimEnd('\r');
            results.Add(new RepositoryEditorSearchResult(relativePath, line, index, snippet, index - lineStart));
            index += Math.Max(1, query.Length);
        }

        return results;
    }

    private static IEnumerable<RepositoryEditorEntry> FlattenFiles(IEnumerable<RepositoryEditorEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.IsDirectory)
            {
                foreach (var child in FlattenFiles(entry.Children))
                    yield return child;
            }
            else
            {
                yield return entry;
            }
        }
    }

    private static IReadOnlyList<RepositoryEditorEntry> ReadDirectory(string root, string directory, ref int count)
    {
        var entries = new List<RepositoryEditorEntry>();
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory)
                         .OrderBy(path => Directory.Exists(path) ? 0 : 1)
                         .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
            {
                if (++count > MaxTreeEntries)
                    break;

                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                var name = Path.GetFileName(path);
                var relativePath = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (IgnoredDirectories.Contains(name))
                        continue;
                    entries.Add(new RepositoryEditorEntry(name, relativePath, true,
                        ReadDirectory(root, path, ref count)));
                }
                else
                {
                    entries.Add(new RepositoryEditorEntry(name, relativePath, false, []));
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return entries;
    }

    private static string GetRoot(string repositoryPath)
    {
        var root = Path.GetFullPath(repositoryPath);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("The repository directory does not exist.");
        return Path.TrimEndingDirectorySeparator(root);
    }

    private static string ResolveFile(string repositoryPath, string relativePath)
    {
        var root = GetRoot(repositoryPath);
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidOperationException("Select a file inside the repository.");

        var path = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var relative = Path.GetRelativePath(root, path);
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("The selected file is outside the repository.");

        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Files reached through symbolic links cannot be edited.");
        }

        if (!File.Exists(path))
            throw new FileNotFoundException("The selected file no longer exists.", path);
        return path;
    }
}

public sealed record RepositoryEditorEntry(string Name, string RelativePath, bool IsDirectory,
    IReadOnlyList<RepositoryEditorEntry> Children);

public sealed record RepositoryEditorSearchResult(string RelativePath, int Line, int Index, string Snippet, int Column = 0);
