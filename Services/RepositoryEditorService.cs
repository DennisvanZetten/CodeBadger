namespace CodeBadger.Services;

public sealed class RepositoryEditorService
{
    private const int MaxFileSize = 2 * 1024 * 1024;
    private const int MaxTreeEntries = 20_000;
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea"
    };

    public IReadOnlyList<RepositoryEditorEntry> GetTree(string repositoryPath)
    {
        var root = GetRoot(repositoryPath);
        var count = 0;
        var entries = ReadDirectoryEntries(root, root);
        count += entries.Count;
        var pending = new Queue<(RepositoryEditorEntryBuilder Entry, string Path)>();
        foreach (var entry in entries)
            if (entry.IsDirectory)
                pending.Enqueue((entry, Path.Combine(root, entry.Name)));

        // Walk breadth-first so a large or generated subtree cannot consume the
        // entry budget before sibling project folders have been added.
        while (pending.Count > 0 && count < MaxTreeEntries)
        {
            var (parent, directory) = pending.Dequeue();
            foreach (var child in ReadDirectoryEntries(root, directory))
            {
                if (count >= MaxTreeEntries)
                    break;
                parent.Children.Add(child);
                count++;
                if (child.IsDirectory)
                    pending.Enqueue((child, Path.Combine(directory, child.Name)));
            }
        }

        return entries.Select(entry => entry.ToEntry()).ToArray();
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

    private static IReadOnlyList<RepositoryEditorEntryBuilder> ReadDirectoryEntries(string root, string directory)
    {
        var entries = new List<RepositoryEditorEntryBuilder>();
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory)
                         .OrderBy(path => Directory.Exists(path) ? 0 : 1)
                         .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                var name = Path.GetFileName(path);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (IgnoredDirectories.Contains(name))
                        continue;
                    entries.Add(new RepositoryEditorEntryBuilder(name,
                        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), true));
                }
                else
                {
                    entries.Add(new RepositoryEditorEntryBuilder(name,
                        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), false));
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return entries;
    }

    private sealed class RepositoryEditorEntryBuilder(string name, string relativePath, bool isDirectory)
    {
        public string Name { get; } = name;
        public string RelativePath { get; } = relativePath;
        public bool IsDirectory { get; } = isDirectory;
        public List<RepositoryEditorEntryBuilder> Children { get; } = [];

        public RepositoryEditorEntry ToEntry() => new(Name, RelativePath, IsDirectory,
            Children.Select(child => child.ToEntry()).ToArray());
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
