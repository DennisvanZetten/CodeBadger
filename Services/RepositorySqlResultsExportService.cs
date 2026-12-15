using System.Text;
using System.Text.Json;
using CodeBadger.Models;

namespace CodeBadger.Services;

public sealed class RepositorySqlResultsExportService
{
    public async Task<ExportedDatabaseResults> ExportAsync(string repositoryPath, DatabaseQueryResult result,
        string format, CancellationToken cancellationToken = default)
    {
        if (result.IsError)
            throw new InvalidOperationException("Failed query results cannot be shared.");
        if (!string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only CSV and JSON exports are supported.", nameof(format));

        var root = Path.GetFullPath(repositoryPath);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("The repository folder does not exist.");

        var relativeDirectory = Path.Combine(".codebadger-temp", "database-shares");
        var directory = Path.GetFullPath(Path.Combine(root, relativeDirectory));
        EnsureInsideRepository(root, directory);
        var temporaryRoot = Path.GetDirectoryName(directory)!;
        if ((Directory.Exists(temporaryRoot) && (File.GetAttributes(temporaryRoot) & FileAttributes.ReparsePoint) != 0) ||
            (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0))
            throw new InvalidOperationException("The CodeBadger temporary export folder cannot be a symbolic link.");
        Directory.CreateDirectory(directory);
        EnsureGitIgnored(root, relativeDirectory);
        CleanupExpiredExports(directory);

        var extension = format.ToLowerInvariant();
        var fileName = $"query-results-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.{extension}";
        var filePath = Path.Combine(directory, fileName);
        try
        {
            await using var stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (extension == "csv") await WriteCsvAsync(stream, result, cancellationToken);
            else await WriteJsonAsync(stream, result, cancellationToken);
        }
        catch
        {
            if (File.Exists(filePath)) File.Delete(filePath);
            throw;
        }

        var relativePath = Path.GetRelativePath(root, filePath).Replace(Path.DirectorySeparatorChar, '/');
        return new ExportedDatabaseResults(filePath, relativePath, fileName, extension,
            result.Rows.Count > 0 ? result.Rows.Count : result.MongoDocuments.Count,
            result.Columns.Count > 0 ? result.Columns.Count : result.MongoDocuments.Count > 0 ? 1 : 0);
    }

    private static async Task WriteCsvAsync(Stream stream, DatabaseQueryResult result, CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            bufferSize: 64 * 1024, leaveOpen: true);
        if (result.MongoDocuments.Count > 0)
        {
            await WriteCsvRowAsync(writer, ["document"], cancellationToken);
            foreach (var document in result.MongoDocuments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WriteCsvRowAsync(writer, [document], cancellationToken);
            }
            await writer.FlushAsync(cancellationToken);
            return;
        }

        await WriteCsvRowAsync(writer, result.Columns, cancellationToken);
        foreach (var row in result.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await WriteCsvRowAsync(writer, Enumerable.Range(0, result.Columns.Count)
                .Select(index => index < row.Count ? row[index] : null), cancellationToken);
        }
        await writer.FlushAsync(cancellationToken);
    }

    private static async Task WriteCsvRowAsync(TextWriter writer, IEnumerable<string?> values, CancellationToken cancellationToken)
    {
        var first = true;
        foreach (var value in values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!first) await writer.WriteAsync(",".AsMemory(), cancellationToken);
            first = false;
            var text = value ?? string.Empty;
            if (text.IndexOfAny([',', '"', '\r', '\n']) >= 0)
                text = "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            await writer.WriteAsync(text.AsMemory(), cancellationToken);
        }
        await writer.WriteAsync("\r\n".AsMemory(), cancellationToken);
    }

    private static async Task WriteJsonAsync(Stream stream, DatabaseQueryResult result, CancellationToken cancellationToken)
    {
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        if (result.MongoDocuments.Count > 0)
        {
            writer.WriteStartArray("documents");
            foreach (var document in result.MongoDocuments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteStringValue(document);
            }
            writer.WriteEndArray();
        }
        else
        {
            writer.WriteStartArray("columns");
            foreach (var column in result.Columns) writer.WriteStringValue(column);
            writer.WriteEndArray();
            writer.WriteStartArray("rows");
            foreach (var row in result.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteStartArray();
                for (var index = 0; index < result.Columns.Count; index++)
                {
                    if (index < row.Count && row[index] is { } value) writer.WriteStringValue(value);
                    else writer.WriteNullValue();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
        await writer.FlushAsync(cancellationToken);
    }

    private static void EnsureGitIgnored(string repositoryRoot, string relativeDirectory)
    {
        var gitInfo = new DirectoryInfo(repositoryRoot);
        string? gitDirectory = null;
        while (gitInfo is not null)
        {
            var gitEntry = Path.Combine(gitInfo.FullName, ".git");
            if (Directory.Exists(gitEntry))
            {
                gitDirectory = gitEntry;
                break;
            }
            if (File.Exists(gitEntry))
            {
                var line = File.ReadLines(gitEntry).FirstOrDefault(value => value.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase));
                if (line is not null)
                {
                    var target = line["gitdir:".Length..].Trim();
                    gitDirectory = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(gitInfo.FullName, target));
                    break;
                }
            }
            gitInfo = gitInfo.Parent;
        }

        if (gitDirectory is null || !Directory.Exists(gitDirectory))
            return;
        var excludePath = Path.Combine(gitDirectory, "info", "exclude");
        Directory.CreateDirectory(Path.GetDirectoryName(excludePath)!);
        var pattern = "/" + relativeDirectory.Replace(Path.DirectorySeparatorChar, '/') + "/";
        var existing = File.Exists(excludePath) ? File.ReadAllText(excludePath) : string.Empty;
        if (existing.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Any(line => string.Equals(line.Trim(), pattern, StringComparison.Ordinal)))
            return;
        using var writer = new StreamWriter(excludePath, append: true, new UTF8Encoding(false));
        if (existing.Length > 0 && !existing.EndsWith('\n')) writer.WriteLine();
        writer.WriteLine(pattern);
    }

    private static void CleanupExpiredExports(string directory)
    {
        var cutoff = DateTime.UtcNow.AddDays(-7);
        foreach (var path in Directory.EnumerateFiles(directory, "query-results-*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (!System.Text.RegularExpressions.Regex.IsMatch(name,
                    @"^query-results-\d{8}-\d{6}-[a-fA-F0-9]{32}\.(csv|json)$",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                continue;
            try
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff)
                    File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void EnsureInsideRepository(string root, string path)
    {
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("The database export path must remain inside the repository.");
    }
}

public sealed record ExportedDatabaseResults(string FullPath, string RelativePath, string FileName,
    string Format, int RowCount, int ColumnCount);
