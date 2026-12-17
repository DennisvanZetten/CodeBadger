namespace CodeBadger.Services;

public sealed class RepositoryEditorService
{
    private const int MaxFileSize = 2 * 1024 * 1024;
    private const int MaxTreeEntries = 20_000;
    private const int MaxDiagnosticFiles = 100;
    private const int MaxDiagnosticCharacters = 1024 * 1024;
    private static readonly HashSet<string> DiagnosticExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".razor", ".html", ".htm", ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".mts", ".cts"
    };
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

    public async Task<IReadOnlyList<RepositoryEditorDiagnosticSource>> ReadDiagnosticSourcesAsync(
        string repositoryPath, CancellationToken cancellationToken = default)
    {
        var sources = new List<RepositoryEditorDiagnosticSource>();
        var totalCharacters = 0;
        foreach (var entry in FlattenFiles(GetTree(repositoryPath)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!DiagnosticExtensions.Contains(Path.GetExtension(entry.RelativePath)))
                continue;
            if (sources.Count >= MaxDiagnosticFiles || totalCharacters >= MaxDiagnosticCharacters)
                break;
            try
            {
                var content = await ReadFileAsync(repositoryPath, entry.RelativePath, cancellationToken);
                if (content.Length > MaxDiagnosticCharacters - totalCharacters)
                    continue;
                totalCharacters += content.Length;
                sources.Add(new RepositoryEditorDiagnosticSource(entry.RelativePath, content));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Skip files that cannot be read as regular source text.
            }
        }
        return sources;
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

    public void CreateFile(string repositoryPath, string relativePath)
    {
        var path = ResolveNewPath(repositoryPath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (File.Create(path)) { }
    }

    public void CreateDirectory(string repositoryPath, string relativePath)
    {
        var path = ResolveNewPath(repositoryPath, relativePath);
        Directory.CreateDirectory(path);
    }

    public void Rename(string repositoryPath, string relativePath, string newName)
    {
        var path = ResolveFileSystemEntry(repositoryPath, relativePath);
        ValidateEntryName(newName);
        var target = Path.Combine(Path.GetDirectoryName(path)!, newName);
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException("An item with that name already exists.");
        if (Directory.Exists(path))
            Directory.Move(path, target);
        else
            File.Move(path, target);
    }

    public void Delete(string repositoryPath, string relativePath)
    {
        var path = ResolveFileSystemEntry(repositoryPath, relativePath);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else
            File.Delete(path);
    }

    public string Duplicate(string repositoryPath, string relativePath)
    {
        var source = ResolveFileSystemEntry(repositoryPath, relativePath);
        var parent = Path.GetDirectoryName(relativePath)?.Replace(Path.DirectorySeparatorChar, '/') ?? string.Empty;
        var name = Path.GetFileName(relativePath);
        var extension = Directory.Exists(source) ? string.Empty : Path.GetExtension(name);
        var stem = extension.Length == 0 ? name : Path.GetFileNameWithoutExtension(name);
        var suffix = 1;
        string newName;
        string target;
        do
        {
            newName = $"{stem} copy{(suffix == 1 ? string.Empty : $" {suffix}")}{extension}";
            target = string.IsNullOrEmpty(parent) ? newName : $"{parent}/{newName}";
            suffix++;
        } while (File.Exists(Path.Combine(GetRoot(repositoryPath), target.Replace('/', Path.DirectorySeparatorChar))) ||
                 Directory.Exists(Path.Combine(GetRoot(repositoryPath), target.Replace('/', Path.DirectorySeparatorChar))));

        CopyEntry(source, ResolveNewPath(repositoryPath, target));
        return target;
    }

    public void Copy(string repositoryPath, string sourceRelativePath, string targetRelativePath)
    {
        var source = ResolveFileSystemEntry(repositoryPath, sourceRelativePath);
        var target = ResolveNewPath(repositoryPath, targetRelativePath);
        if (Directory.Exists(source) && target.StartsWith(source + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("A folder cannot be copied into itself.");
        CopyEntry(source, target);
    }

    public void Move(string repositoryPath, string sourceRelativePath, string targetRelativePath)
    {
        var source = ResolveFileSystemEntry(repositoryPath, sourceRelativePath);
        var target = ResolveNewPath(repositoryPath, targetRelativePath);
        if (Directory.Exists(source) && target.StartsWith(source + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("A folder cannot be moved into itself.");
        if (Directory.Exists(source))
            Directory.Move(source, target);
        else
            File.Move(source, target);
    }

    private static void CopyEntry(string source, string target)
    {
        if (File.Exists(source))
        {
            File.Copy(source, target);
            return;
        }
        Directory.CreateDirectory(target);
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Folders containing symbolic links cannot be copied.");
            CopyEntry(path, Path.Combine(target, Path.GetFileName(path)));
        }
    }

    public async Task<IReadOnlyList<RepositoryEditorSearchResult>> SearchAsync(string repositoryPath, string query,
        CancellationToken cancellationToken = default, IReadOnlySet<string>? excludedPaths = null,
        Func<IReadOnlyList<RepositoryEditorSearchResult>, Task>? resultsFound = null)
    {
        var results = new List<RepositoryEditorSearchResult>();
        var root = GetRoot(repositoryPath);
        foreach (var file in EnumerateSearchFiles(root, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (excludedPaths?.Contains(file.RelativePath) == true)
                continue;
            try
            {
                if (new FileInfo(Path.Combine(root, file.RelativePath.Replace('/', Path.DirectorySeparatorChar))).Length > MaxFileSize)
                    continue;
                var content = await ReadFileAsync(root, file.RelativePath, cancellationToken);
                var fileResults = SearchText(file.RelativePath, content, query, 200 - results.Count);
                if (fileResults.Count > 0)
                {
                    results.AddRange(fileResults);
                    if (resultsFound is not null)
                        await resultsFound(fileResults);
                }
                if (results.Count >= 200)
                    break;
            }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return results;
    }

    private static IEnumerable<RepositoryEditorEntryBuilder> EnumerateSearchFiles(string root, CancellationToken cancellationToken)
    {
        var pending = new Queue<string>();
        pending.Enqueue(root);
        var entryCount = 0;
        while (pending.Count > 0 && entryCount < MaxTreeEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Dequeue();
            foreach (var entry in ReadDirectoryEntries(root, directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entryCount++ >= MaxTreeEntries) yield break;
                if (entry.IsDirectory)
                    pending.Enqueue(Path.Combine(directory, entry.Name));
                else
                    yield return entry;
            }
        }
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

    public async Task<int> ReplaceInFilesAsync(string repositoryPath, string query, string replacement,
        IReadOnlySet<string>? excludedPaths = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(query))
            return 0;

        var replaced = 0;
        var root = GetRoot(repositoryPath);
        foreach (var file in FlattenFiles(GetTree(root)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (excludedPaths?.Contains(file.RelativePath) == true)
                continue;

            string content;
            try { content = await ReadFileAsync(root, file.RelativePath, cancellationToken); }
            catch (InvalidOperationException) { continue; }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            var updated = content.Replace(query, replacement, StringComparison.OrdinalIgnoreCase);
            if (string.Equals(content, updated, StringComparison.Ordinal)) continue;

            await SaveFileAsync(root, file.RelativePath, content, updated, cancellationToken);
            var index = 0;
            while ((index = content.IndexOf(query, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                replaced++;
                index += query.Length;
            }
        }

        return replaced;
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

    private static string ResolveNewPath(string repositoryPath, string relativePath)
    {
        var root = GetRoot(repositoryPath);
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidOperationException("Select a location inside the repository.");
        var path = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        EnsureInsideRoot(root, path);
        var parent = Path.GetDirectoryName(path)!;
        var current = root;
        foreach (var segment in Path.GetRelativePath(root, parent).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("The selected location is not a regular directory inside the repository.");
        }
        ValidateEntryName(Path.GetFileName(path));
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("An item with that name already exists.");
        return path;
    }

    private static string ResolveFileSystemEntry(string repositoryPath, string relativePath)
    {
        var root = GetRoot(repositoryPath);
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidOperationException("Select an item inside the repository.");
        var path = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        EnsureInsideRoot(root, path);
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new FileNotFoundException("The selected item no longer exists.", path);

        var current = root;
        foreach (var segment in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Items reached through symbolic links cannot be modified.");
        }
        return path;
    }

    private static void EnsureInsideRoot(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("The selected item is outside the repository.");
    }

    private static void ValidateEntryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(Path.DirectorySeparatorChar) ||
            name.Contains(Path.AltDirectorySeparatorChar))
            throw new InvalidOperationException("Enter a valid file or folder name.");
    }
}

public sealed record RepositoryEditorEntry(string Name, string RelativePath, bool IsDirectory,
    IReadOnlyList<RepositoryEditorEntry> Children);

public sealed record RepositoryEditorSearchResult(string RelativePath, int Line, int Index, string Snippet, int Column = 0);


public sealed record RepositoryEditorDiagnosticSource(string FilePath, string Content);

public sealed record RepositoryEditorContextMenuRequest(string RelativePath, bool IsDirectory, double ClientX, double ClientY);
