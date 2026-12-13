using System.Diagnostics;

namespace CodeBadger.Services;

/// <summary>Installs the pinned C# language server into CodeBadger's private tools directory.</summary>
public sealed class EditorCSharpLanguageTools(string root)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private const string Version = "0.29.0";

    public async Task<string> EnsureAsync(CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(root);
            var destination = Path.Combine(root, "csharp-ls-" + Version);
            var name = OperatingSystem.IsWindows() ? "csharp-ls.exe" : "csharp-ls";
            var executable = Path.Combine(destination, name);
            if (File.Exists(Path.Combine(destination, ".complete")) && File.Exists(executable)) return executable;
            if (Directory.Exists(destination)) destination += "-" + Guid.NewGuid().ToString("N");
            foreach (var candidate in Directory.EnumerateDirectories(root, "csharp-ls-" + Version + "-*"))
                if (File.Exists(Path.Combine(candidate, ".complete")) && File.Exists(Path.Combine(candidate, name))) return Path.Combine(candidate, name);
            var stage = Path.Combine(root, ".csharp-install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                var info = new ProcessStartInfo("dotnet") { WorkingDirectory = stage, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                var config = Path.Combine(stage, "nuget.config");
                await File.WriteAllTextAsync(config, "<configuration><packageSources><clear/><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources></configuration>", cancellationToken);
                foreach (var arg in new[] { "tool", "install", "csharp-ls", "--version", Version, "--tool-path", stage, "--configfile", config }) info.ArgumentList.Add(arg);
                using var process = Process.Start(info) ?? throw new IOException("Could not start .NET tool installation.");
                var output = DrainAsync(process.StandardOutput, cancellationToken);
                var error = DrainAsync(process.StandardError, cancellationToken);
                try { await process.WaitForExitAsync(cancellationToken); }
                catch { try { process.Kill(true); } catch (InvalidOperationException) { } throw; }
                var errors = await error; await output;
                if (process.ExitCode != 0 || !File.Exists(Path.Combine(stage, name)))
                    throw new IOException("C# language server installation failed: " + errors[..Math.Min(errors.Length, 1000)]);
                await File.WriteAllTextAsync(Path.Combine(stage, ".complete"), Version, cancellationToken);
                Directory.Move(stage, destination);
                return Path.Combine(destination, name);
            }
            finally
            {
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally { Gate.Release(); }
    }

    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var result = new System.Text.StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer, cancellationToken)) > 0)
            if (result.Length < 4000) result.Append(buffer, 0, Math.Min(count, 4000 - result.Length));
        return result.ToString();
    }
}
