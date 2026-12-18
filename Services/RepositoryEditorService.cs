using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodeBadger.Services;

public sealed class RepositoryEditorService
{
    private const int MaxFileSize = 2 * 1024 * 1024;
    private const int MaxTreeEntries = 20_000;
    private const int MaxSearchResults = 200;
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
    private static readonly JsonSerializerOptions SearchIndexJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly ConcurrentDictionary<string, RepositoryTextIndex> _searchIndexes = new(
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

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
        var root = GetRoot(repositoryPath);
        var index = _searchIndexes.GetOrAdd(root, CreateSearchIndex);
        return await Task.Run(() => index.SearchAsync(root, query, cancellationToken, excludedPaths, resultsFound), cancellationToken);
    }

    private static RepositoryTextIndex CreateSearchIndex(string root)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)));
        var directory = Path.Combine(FileSystem.AppDataDirectory, "SearchIndex");
        return new RepositoryTextIndex(Path.Combine(directory, digest + ".trigram-v1.json.gz"));
    }

    private sealed class RepositoryTextIndex(string cachePath)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly ConcurrentDictionary<string, byte> _indexedPaths = new(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly SemaphoreSlim _saveGate = new(1, 1);
        private readonly ConcurrentDictionary<string, byte> _changedPaths = new(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly Dictionary<string, SearchDocument> _documents = new(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly Dictionary<long, HashSet<string>> _postings = new();
        private FileSystemWatcher? _watcher;
        private bool _loaded;
        private volatile bool _needsFullScan = true;
        private bool _dirty;
        private int _watcherGeneration;

        public async Task<IReadOnlyList<RepositoryEditorSearchResult>> SearchAsync(string root, string query,
            CancellationToken cancellationToken, IReadOnlySet<string>? excludedPaths,
            Func<IReadOnlyList<RepositoryEditorSearchResult>, Task>? resultsFound)
        {
            var results = new List<RepositoryEditorSearchResult>();
            if (string.IsNullOrWhiteSpace(query)) return results;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                await LoadAsync(cancellationToken);
                var resultsByFile = new Dictionary<string, IReadOnlyList<RepositoryEditorSearchResult>>(_documents.Comparer);
                var cachedResultsByFile = new HashSet<string>(_documents.Comparer);
                // The scan below can call this once per matching file, which can be thousands of
                // times during the initial index build. Each call dispatches to the UI thread, so
                // without throttling it floods the UI message queue and the app appears to hang.
                var lastUiPublishUtcTicks = 0L;
                async Task PublishToCallerAsync(bool force = false)
                {
                    if (resultsFound is null) return;
                    var nowUtcTicks = DateTime.UtcNow.Ticks;
                    if (!force && lastUiPublishUtcTicks != 0 &&
                        nowUtcTicks - lastUiPublishUtcTicks < TimeSpan.FromMilliseconds(200).Ticks)
                        return;
                    lastUiPublishUtcTicks = nowUtcTicks;
                    await resultsFound(results.ToArray());
                }
                void PublishResults()
                {
                    results.Clear();
                    foreach (var pair in resultsByFile)
                    {
                        var remaining = MaxSearchResults - results.Count;
                        if (remaining <= 0) break;
                        results.AddRange(pair.Value.Take(remaining));
                    }
                }

                foreach (var document in FindCandidates(query))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (excludedPaths?.Contains(document.RelativePath) == true) continue;
                    var cachedMatches = await SearchIndexedDocumentAsync(root, document, query, cancellationToken);
                    document.Content = null;
                    if (cachedMatches.Count == 0)
                    {
                        cachedResultsByFile.Remove(document.RelativePath);
                        continue;
                    }
                    if (!resultsByFile.ContainsKey(document.RelativePath))
                        resultsByFile[document.RelativePath] = cachedMatches;
                    cachedResultsByFile.Add(document.RelativePath);
                    PublishResults();
                    await PublishToCallerAsync();
                    if (results.Count >= MaxSearchResults) break;
                }

                EnsureWatcher(root);
                if (_needsFullScan)
                {
                    var scanGeneration = Volatile.Read(ref _watcherGeneration);
                    var scannedPaths = new HashSet<string>(_documents.Comparer);
                    var seen = new HashSet<string>(_documents.Comparer);
                    var pendingCachedDocuments = _documents.Values
                        .Where(document => cachedResultsByFile.Contains(document.RelativePath))
                        .ToDictionary(document => document.RelativePath, document => document, _documents.Comparer);
                    var lastStaleCheckUtcTicks = DateTime.UtcNow.Ticks;
                    foreach (var entry in EnumerateSearchFiles(root, cancellationToken))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        seen.Add(entry.RelativePath);
                        _indexedPaths[entry.RelativePath] = 0;
                        scannedPaths.Add(entry.RelativePath);
                        pendingCachedDocuments.Remove(entry.RelativePath);
                        if (DateTime.UtcNow.Ticks - lastStaleCheckUtcTicks >= TimeSpan.FromSeconds(2).Ticks)
                        {
                            foreach (var stalePath in _indexedPaths.Keys.Where(path => !seen.Contains(path)).ToArray())
                            {
                                _indexedPaths.TryRemove(stalePath, out _);
                                var hadResults = resultsByFile.Remove(stalePath);
                                RemoveDocument(stalePath);
                                if (!hadResults) continue;
                                PublishResults();
                                await PublishToCallerAsync();
                            }
                            lastStaleCheckUtcTicks = DateTime.UtcNow.Ticks;
                        }
                        var changed = await RefreshDocumentAsync(root, entry.RelativePath, cancellationToken);
                        if (!changed)
                        {
                            if (pendingCachedDocuments.TryGetValue(entry.RelativePath, out var cachedDocument))
                            {
                                var matches = await SearchIndexedDocumentAsync(root, cachedDocument, query, cancellationToken);
                                cachedDocument.Content = null;
                                if (matches.Count > 0) resultsByFile[entry.RelativePath] = matches;
                                else resultsByFile.Remove(entry.RelativePath);
                            }
                            if (pendingCachedDocuments.Count == 0 && results.Count >= MaxSearchResults)
                                break;
                            continue;
                        }
                        cachedResultsByFile.Remove(entry.RelativePath);
                        resultsByFile.Remove(entry.RelativePath);
                        if (excludedPaths?.Contains(entry.RelativePath) == true || !_documents.TryGetValue(entry.RelativePath, out var indexedDocument))
                            continue;
                        var content = indexedDocument.Content ?? string.Empty;
                        var fileMatches = SearchText(entry.RelativePath, content, query, MaxSearchResults);
                        if (fileMatches.Count == 0) continue;
                        resultsByFile[entry.RelativePath] = fileMatches;
                        PublishResults();
                        await PublishToCallerAsync();
                        if (pendingCachedDocuments.Count == 0 && results.Count >= MaxSearchResults)
                            break;
                    }

                    foreach (var stalePath in _indexedPaths.Keys.Where(path => !seen.Contains(path)).ToArray())
                    {
                        _indexedPaths.TryRemove(stalePath, out _);
                        cachedResultsByFile.Remove(stalePath);
                        var hadResults = resultsByFile.Remove(stalePath);
                        RemoveDocument(stalePath);
                        if (!hadResults) continue;
                        PublishResults();
                        await PublishToCallerAsync();
                    }
                    _needsFullScan = scanGeneration != Volatile.Read(ref _watcherGeneration);
                    foreach (var changedPath in _changedPaths.Keys.ToArray())
                    {
                        if (scannedPaths.Contains(changedPath) || !_changedPaths.TryRemove(changedPath, out _)) continue;
                        var changed = await RefreshDocumentAsync(root, changedPath, cancellationToken, forceRefresh: true);
                        if (!changed) continue;
                        var resultsChanged = await RefreshResultAsync(root, changedPath, query, excludedPaths, resultsByFile, cancellationToken);
                        if (!resultsChanged) continue;
                        PublishResults();
                        await PublishToCallerAsync();
                    }
                    PublishResults();
                    await PublishToCallerAsync(force: true);
                }
                else
                {
                    foreach (var path in _changedPaths.Keys.ToArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!_changedPaths.TryRemove(path, out _)) continue;
                        var changed = await RefreshDocumentAsync(root, path, cancellationToken, forceRefresh: true);
                        var resultsChanged = false;
                        if (changed)
                            resultsChanged = await RefreshResultAsync(root, path, query, excludedPaths, resultsByFile, cancellationToken);
                        else if (_documents.TryGetValue(path, out var cachedDocument) && resultsByFile.ContainsKey(path))
                        {
                            var matches = await SearchIndexedDocumentAsync(root, cachedDocument, query, cancellationToken);
                            cachedDocument.Content = null;
                            if (matches.Count > 0) resultsByFile[path] = matches;
                            else resultsByFile.Remove(path);
                            resultsChanged = true;
                        }
                        else
                            resultsChanged = resultsByFile.Remove(path);
                        if (!changed && !resultsChanged) continue;
                        PublishResults();
                        await PublishToCallerAsync();
                    }
                    PublishResults();
                    await PublishToCallerAsync(force: true);
                }

                if (_dirty) await SaveAsync(cancellationToken);
                return results;
            }
            finally
            {
                if (_dirty) await SaveAsync(CancellationToken.None);
                _gate.Release();
            }
        }

        private async Task LoadAsync(CancellationToken cancellationToken)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(cachePath)) return;
                await using var fileStream = File.OpenRead(cachePath);
                await using var stream = new System.IO.Compression.GZipStream(fileStream,
                    System.IO.Compression.CompressionMode.Decompress);
                var cached = await JsonSerializer.DeserializeAsync<List<SearchDocument>>(stream, SearchIndexJsonOptions, cancellationToken);
                if (cached is null) return;
                foreach (var document in cached)
                {
                    if (string.IsNullOrEmpty(document.RelativePath)) continue;
                    document.Trigrams ??= [];
                    document.Content = null;
                    _documents[document.RelativePath] = document;
                    _indexedPaths[document.RelativePath] = 0;
                    AddDocument(document);
                }
            }
            catch (JsonException) { _documents.Clear(); _postings.Clear(); _indexedPaths.Clear(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void EnsureWatcher(string root)
        {
            if (_watcher is not null || !Directory.Exists(root)) return;
            try
            {
                _watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                _watcher.Changed += (_, args) => QueueChangedPath(root, args.FullPath);
                _watcher.Created += (_, args) => QueueChangedPath(root, args.FullPath);
                _watcher.Deleted += (_, args) => QueueDeletedPath(root, args.FullPath);
                _watcher.Renamed += (_, args) =>
                {
                    if (Directory.Exists(args.FullPath) || Directory.Exists(args.OldFullPath))
                    {
                        InvalidateIndex();
                        return;
                    }
                    QueueChangedPath(root, args.OldFullPath);
                    QueueChangedPath(root, args.FullPath);
                };
                _watcher.Error += (_, _) => InvalidateIndex();
            }
            catch (IOException) { InvalidateIndex(); }
            catch (UnauthorizedAccessException) { InvalidateIndex(); }
        }

        private void InvalidateIndex()
        {
            Interlocked.Increment(ref _watcherGeneration);
            _needsFullScan = true;
        }

        private void QueueChangedPath(string root, string fullPath)
        {
            var relativePath = Path.GetRelativePath(root, fullPath);
            if (relativePath == "." || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return;
            if (relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => IgnoredDirectories.Contains(segment))) return;
            try
            {
                if (Directory.Exists(fullPath))
                {
                    InvalidateIndex();
                    return;
                }
            }
            catch (IOException) { InvalidateIndex(); return; }
            _changedPaths[relativePath.Replace(Path.DirectorySeparatorChar, '/')] = 0;
            Interlocked.Increment(ref _watcherGeneration);
        }

        private void QueueDeletedPath(string root, string fullPath)
        {
            var relativePath = Path.GetRelativePath(root, fullPath);
            if (relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => IgnoredDirectories.Contains(segment))) return;
            if (_indexedPaths.Keys.Any(path => path.StartsWith(relativePath.Replace(Path.DirectorySeparatorChar, '/') + "/", StringComparison.OrdinalIgnoreCase)))
            {
                InvalidateIndex();
                return;
            }
            _changedPaths[relativePath.Replace(Path.DirectorySeparatorChar, '/')] = 0;
            _indexedPaths.TryRemove(relativePath.Replace(Path.DirectorySeparatorChar, '/'), out _);
            Interlocked.Increment(ref _watcherGeneration);
        }

        private async Task<bool> RefreshDocumentAsync(string root, string path, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            var absolutePath = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                var info = new FileInfo(absolutePath);
                if (!info.Exists || info.Length > MaxFileSize)
                {
                    var wasIndexed = _documents.ContainsKey(path);
                    RemoveDocument(path);
                    if (wasIndexed) _indexedPaths.TryRemove(path, out _);
                    return wasIndexed;
                }
                if (!forceRefresh && _documents.TryGetValue(path, out var existing) &&
                    existing.Length == info.Length && existing.LastWriteUtcTicks == info.LastWriteTimeUtc.Ticks)
                {
                    existing.Content = null;
                    return false;
                }
                var content = await File.ReadAllTextAsync(absolutePath, cancellationToken);
                RemoveDocument(path);
                var document = new SearchDocument
                {
                    RelativePath = path,
                    Length = info.Length,
                    LastWriteUtcTicks = info.LastWriteTimeUtc.Ticks,
                    Content = content,
                    Trigrams = GetTrigrams(content).Distinct().ToArray()
                };
                _documents[path] = document;
                AddDocument(document);
                _indexedPaths[path] = 0;
                _dirty = true;
                return true;
            }
            catch (FileNotFoundException) { var wasIndexed = _documents.ContainsKey(path); RemoveDocument(path); _indexedPaths.TryRemove(path, out _); return wasIndexed; }
            catch (DirectoryNotFoundException) { var wasIndexed = _documents.ContainsKey(path); RemoveDocument(path); _indexedPaths.TryRemove(path, out _); return wasIndexed; }
            catch (InvalidOperationException) { var wasIndexed = _documents.ContainsKey(path); RemoveDocument(path); _indexedPaths.TryRemove(path, out _); return wasIndexed; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private async Task<bool> RefreshResultAsync(string root, string path, string query, IReadOnlySet<string>? excludedPaths,
            Dictionary<string, IReadOnlyList<RepositoryEditorSearchResult>> resultsByFile, CancellationToken cancellationToken)
        {
            var hadResults = resultsByFile.Remove(path);
            if (excludedPaths?.Contains(path) == true || !_documents.TryGetValue(path, out var document)) return hadResults;
            var content = await ReadDocumentContentAsync(root, document, cancellationToken);
            var matches = SearchText(path, content, query, MaxSearchResults);
            if (matches.Count > 0) resultsByFile[path] = matches;
            document.Content = null;
            return hadResults || matches.Count > 0;
        }

        private static async Task<string> ReadDocumentContentAsync(string root, SearchDocument document, CancellationToken cancellationToken)
        {
            if (document.Content is not null) return document.Content;
            var absolutePath = Path.Combine(root, document.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            return await File.ReadAllTextAsync(absolutePath, cancellationToken);
        }

        private static async Task<IReadOnlyList<RepositoryEditorSearchResult>> SearchIndexedDocumentAsync(string root,
            SearchDocument document, string query, CancellationToken cancellationToken)
        {
            try
            {
                var content = await ReadDocumentContentAsync(root, document, cancellationToken);
                return SearchText(document.RelativePath, content, query, MaxSearchResults);
            }
            catch (FileNotFoundException) { return []; }
            catch (DirectoryNotFoundException) { return []; }
            catch (IOException) { return []; }
            catch (UnauthorizedAccessException) { return []; }
        }

        private async Task SaveAsync(CancellationToken cancellationToken)
        {
            await _saveGate.WaitAsync(cancellationToken);
            try
            {
                var directory = Path.GetDirectoryName(cachePath)!;
                Directory.CreateDirectory(directory);
                var temporaryPath = cachePath + ".tmp";
                await using (var fileStream = File.Create(temporaryPath))
                await using (var stream = new System.IO.Compression.GZipStream(fileStream,
                                 System.IO.Compression.CompressionLevel.Optimal))
                    await JsonSerializer.SerializeAsync(stream, _documents.Values, SearchIndexJsonOptions, cancellationToken);
                File.Move(temporaryPath, cachePath, overwrite: true);
                _dirty = false;
            }
            catch (OperationCanceledException) { throw; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally { _saveGate.Release(); }
        }

        private void AddDocument(SearchDocument document)
        {
            foreach (var gram in document.Trigrams)
            {
                if (!_postings.TryGetValue(gram, out var paths))
                    _postings[gram] = paths = new HashSet<string>(_documents.Comparer);
                paths.Add(document.RelativePath);
            }
        }

        private void RemoveDocument(string path)
        {
            if (!_documents.Remove(path, out var oldDocument)) return;
            _dirty = true;
            foreach (var gram in oldDocument.Trigrams)
            {
                if (!_postings.TryGetValue(gram, out var paths)) continue;
                paths.Remove(path);
                if (paths.Count == 0) _postings.Remove(gram);
            }
        }

        private IEnumerable<SearchDocument> FindCandidates(string query)
        {
            var grams = GetTrigrams(query).Distinct().ToArray();
            if (grams.Length == 0) return _documents.Values;
            HashSet<string>? candidates = null;
            foreach (var gram in grams)
            {
                if (!_postings.TryGetValue(gram, out var paths)) return [];
                if (candidates is null || paths.Count < candidates.Count)
                    candidates = new HashSet<string>(paths, _documents.Comparer);
                else
                    candidates.IntersectWith(paths);
                if (candidates.Count == 0) return [];
            }
            return candidates.Select(path => _documents[path]).OrderBy(document => document.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static IEnumerable<long> GetTrigrams(string text)
        {
            if (text.Length < 3) yield break;
            for (var i = 0; i <= text.Length - 3; i++)
            {
                var first = char.ToUpperInvariant(text[i]);
                var second = char.ToUpperInvariant(text[i + 1]);
                var third = char.ToUpperInvariant(text[i + 2]);
                yield return ((long)first << 32) | ((long)second << 16) | third;
            }
        }

        private sealed class SearchDocument
        {
            public string RelativePath { get; set; } = string.Empty;
            public long Length { get; set; }
            public long LastWriteUtcTicks { get; set; }
            [System.Text.Json.Serialization.JsonIgnore]
            public string? Content { get; set; }
            public long[] Trigrams { get; set; } = [];
        }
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
