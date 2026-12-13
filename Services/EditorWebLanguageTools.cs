using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CodeBadger.Services;

/// <summary>Installs pinned web language tools in an application-owned directory.</summary>
public sealed class EditorWebLanguageTools
{
    private const string Version = "node24.11.0-web1";
    private static readonly SemaphoreSlim InstallGate = new(1, 1);
    private readonly string _root;
    private readonly Func<string, Task<Stream>> _openAsset;
    private Installation? _ready;

    public EditorWebLanguageTools(string root, Func<string, Task<Stream>> openAsset)
    {
        _root = Path.GetFullPath(root);
        _openAsset = openAsset;
    }

    public sealed record Installation(string Node, string TypeScriptServer, string TypeScript, string HtmlServer);

    private Installation Paths(string path) => new(
        Path.Combine(path, "node", OperatingSystem.IsWindows() ? "node.exe" : "bin/node"),
        Path.Combine(path, "packages", "node_modules", "typescript-language-server", "lib", "cli.mjs"),
        Path.Combine(path, "packages", "node_modules", "typescript", "lib", "tsserver.js"),
        Path.Combine(path, "packages", "node_modules", "vscode-langservers-extracted", "bin", "vscode-html-language-server"));

    public async Task<Installation> EnsureAsync(CancellationToken cancellationToken = default)
    {
        await InstallGate.WaitAsync(cancellationToken);
        try
        {
            if (_ready is not null && RequiredExist(_ready)) return _ready;
            var destination = Path.Combine(_root, Version);
            var installed = Paths(destination);
            if (File.Exists(Path.Combine(destination, ".complete")) && RequiredExist(installed)) return _ready = installed;
            if (Directory.Exists(_root))
                foreach (var candidate in Directory.EnumerateDirectories(_root, Version + "-*"))
                {
                    var recovered = Paths(candidate);
                    if (File.Exists(Path.Combine(candidate, ".complete")) && RequiredExist(recovered)) return _ready = recovered;
                }
            // Never discard a previous installation, even if it is incomplete.
            // Install to a fresh, app-owned directory and leave repair to the user.
            if (Directory.Exists(destination)) destination += "-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(_root);
            var stage = Path.Combine(_root, ".install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                var (file, hash, windows) = PlatformArchive();
                var archive = Path.Combine(stage, "node.download");
                using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
                using (var response = await client.GetAsync("https://nodejs.org/dist/v24.11.0/" + file, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
                {
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength is > 120_000_000) throw new InvalidDataException("Node download is too large.");
                    await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                    await using var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                    var buffer = new byte[81920]; long total = 0; int read;
                    while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        total += read;
                        if (total > 120_000_000) throw new InvalidDataException("Node download is too large.");
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                }
                await using (var input = File.OpenRead(archive))
                {
                    var actual = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
                    if (!actual.Equals(hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Node download checksum mismatch.");
                }
                var nodeDir = Path.Combine(stage, "node");
                Directory.CreateDirectory(nodeDir);
                if (windows) ExtractZip(archive, nodeDir);
                else ExtractTar(archive, nodeDir);
                var packageDir = Path.Combine(stage, "packages");
                Directory.CreateDirectory(packageDir);
                await CopyAssetAsync("editor-language-package.json", Path.Combine(packageDir, "package.json"), cancellationToken);
                await CopyAssetAsync("editor-language-lock.json", Path.Combine(packageDir, "package-lock.json"), cancellationToken);
                var paths = Paths(stage);
                var npm = Path.Combine(nodeDir, windows ? "node_modules/npm/bin/npm-cli.js" : "lib/node_modules/npm/bin/npm-cli.js");
                var environmentPath = Path.GetDirectoryName(paths.Node) + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "");
                var start = new ProcessStartInfo(paths.Node) { WorkingDirectory = packageDir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                foreach (var arg in new[] { npm, "ci", "--ignore-scripts", "--no-audit", "--no-fund", "--registry=https://registry.npmjs.org/" }) start.ArgumentList.Add(arg);
                start.Environment["PATH"] = environmentPath;
                start.Environment["NPM_CONFIG_USERCONFIG"] = Path.Combine(stage, "empty-npmrc");
                start.Environment["NPM_CONFIG_GLOBALCONFIG"] = Path.Combine(stage, "empty-global-npmrc");
                start.Environment["NPM_CONFIG_CACHE"] = Path.Combine(stage, "npm-cache");
                start.Environment["NPM_CONFIG_IGNORE_SCRIPTS"] = "true";
                start.Environment.Remove("NODE_OPTIONS");
                start.Environment.Remove("NODE_PATH");
                foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("npm_config_", StringComparison.OrdinalIgnoreCase) &&
                    !key.Equals("NPM_CONFIG_USERCONFIG", StringComparison.OrdinalIgnoreCase) &&
                    !key.Equals("NPM_CONFIG_GLOBALCONFIG", StringComparison.OrdinalIgnoreCase) &&
                    !key.Equals("NPM_CONFIG_CACHE", StringComparison.OrdinalIgnoreCase) &&
                    !key.Equals("NPM_CONFIG_IGNORE_SCRIPTS", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(key);
                using var process = Process.Start(start) ?? throw new IOException("Could not start the editor tool installer.");
                var stdout = DrainAsync(process.StandardOutput, cancellationToken);
                var stderr = DrainAsync(process.StandardError, cancellationToken);
                try { await process.WaitForExitAsync(cancellationToken); }
                catch { try { process.Kill(true); } catch (InvalidOperationException) { } throw; }
                var error = await stderr; await stdout;
                if (process.ExitCode != 0) throw new IOException("Editor tool installation failed: " + error[..Math.Min(1000, error.Length)]);
                if (!RequiredExist(paths)) throw new IOException("Editor tools installation is incomplete.");
                await File.WriteAllTextAsync(Path.Combine(stage, ".complete"), Version, cancellationToken);
                Directory.Move(stage, destination);
                return _ready = Paths(destination);
            }
            finally
            {
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally { InstallGate.Release(); }
    }

    private static bool RequiredExist(Installation paths) => File.Exists(paths.Node) && File.Exists(paths.TypeScriptServer) && File.Exists(paths.TypeScript) && File.Exists(paths.HtmlServer);

    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var result = new System.Text.StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer, cancellationToken)) > 0)
            if (result.Length < 4000) result.Append(buffer, 0, Math.Min(count, 4000 - result.Length));
        return result.ToString();
    }

    private async Task CopyAssetAsync(string name, string destination, CancellationToken cancellationToken)
    {
        await using var input = await _openAsset(name);
        await using var output = File.Create(destination);
        await input.CopyToAsync(output, cancellationToken);
    }

    private static (string File, string Hash, bool Windows) PlatformArchive()
    {
        var arch = RuntimeInformation.ProcessArchitecture;
        if (OperatingSystem.IsWindows() && arch == Architecture.X64)
            return ("node-v24.11.0-win-x64.zip", "1054540bce22b54ec7e50ebc078ec5d090700a77657607a58f6a64df21f49fdd", true);
        if (OperatingSystem.IsWindows() && arch == Architecture.Arm64)
            return ("node-v24.11.0-win-arm64.zip", "12d3b1aa9696b7411e115a4fa2aef57f95560b5ee16bb62cd69843e535ec72be", true);
        if ((OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst()) && arch == Architecture.Arm64)
            return ("node-v24.11.0-darwin-arm64.tar.gz", "0be2ab2816a4fa02d1acff014a434f29f56d8d956f5af6a98b70ced6c5f4d201", false);
        if ((OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst()) && arch == Architecture.X64)
            return ("node-v24.11.0-darwin-x64.tar.gz", "3884671e87f46f773832d98a0a6cabcc5ec4f637084f0f3515b69e66ea27f2f1", false);
        throw new PlatformNotSupportedException("Editor language tools are not available on this platform.");
    }

    private static string? Target(string entry, string destination, bool windows)
    {
        var name = entry.Replace('\\', '/');
        var slash = name.IndexOf('/');
        if (slash < 0) return null;
        name = name[(slash + 1)..];
        if (!(windows ? name == "node.exe" || name.StartsWith("node_modules/npm/", StringComparison.Ordinal)
              : name == "bin/node" || name.StartsWith("lib/node_modules/npm/", StringComparison.Ordinal))) return null;
        var path = Path.GetFullPath(Path.Combine(destination, name));
        if (!path.StartsWith(Path.GetFullPath(destination) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Invalid path in Node archive.");
        return path;
    }

    private static void ExtractTar(string archive, string destination)
    {
        using var file = File.OpenRead(archive);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        long total = 0;
        while (reader.GetNextEntry() is { } entry)
        {
            var target = Target(entry.Name, destination, false);
            if (target is null || entry.EntryType == TarEntryType.Directory) continue;
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                throw new InvalidDataException($"Unexpected entry {entry.EntryType} in Node archive: {entry.Name}");
            total += entry.Length;
            if (total > 200_000_000) throw new InvalidDataException("Node archive is too large.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            entry.DataStream?.CopyTo(output);
            if (!OperatingSystem.IsWindows() && target.EndsWith("/bin/node", StringComparison.Ordinal)) File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void ExtractZip(string archive, string destination)
    {
        using var zip = ZipFile.OpenRead(archive);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            var target = Target(entry.FullName, destination, true);
            if (target is null || entry.FullName.EndsWith('/')) continue;
            total += entry.Length;
            if (total > 200_000_000) throw new InvalidDataException("Node archive is too large.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target);
        }
    }
}
