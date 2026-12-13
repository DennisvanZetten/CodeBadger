using System.Diagnostics;

namespace CodeBadger.Services;

/// <summary>Installs the pinned C# language server into CodeBadger's private tools directory.</summary>
public sealed class EditorCSharpLanguageTools(string root, bool razor = false)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<string> EnsureAsync(CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(root);
            var version = razor ? "5.11.0-1.26379.6" : "0.29.0";
            var package = razor ? "roslyn-language-server" : "csharp-ls";
            var destination = Path.Combine(root, package + "-" + version);
            var name = package + (OperatingSystem.IsWindows() ? ".exe" : "");
            var executable = Path.Combine(destination, name);
            if (File.Exists(Path.Combine(destination, ".complete")) && File.Exists(executable)) return executable;
            if (Directory.Exists(destination)) destination += "-" + Guid.NewGuid().ToString("N");
            foreach (var candidate in Directory.EnumerateDirectories(root, package + "-" + version + "-*"))
                if (File.Exists(Path.Combine(candidate, ".complete")) && File.Exists(Path.Combine(candidate, name))) return Path.Combine(candidate, name);
            var stage = Path.Combine(root, ".csharp-install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                var dotnet = FindDotnet();
                var info = new ProcessStartInfo(dotnet) { WorkingDirectory = stage, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                info.Environment["PATH"] = Path.GetDirectoryName(dotnet) + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty);
                var config = Path.Combine(stage, "nuget.config");
                await File.WriteAllTextAsync(config, "<configuration><packageSources><clear/><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources></configuration>", cancellationToken);
                foreach (var arg in new[] { "tool", "install", package, "--version", version, "--tool-path", stage, "--configfile", config }) info.ArgumentList.Add(arg);
                using var process = Process.Start(info) ?? throw new IOException("Could not start .NET tool installation.");
                var output = DrainAsync(process.StandardOutput, cancellationToken);
                var error = DrainAsync(process.StandardError, cancellationToken);
                try { await process.WaitForExitAsync(cancellationToken); }
                catch { try { process.Kill(true); } catch (InvalidOperationException) { } throw; }
                var errors = await error; await output;
                if (process.ExitCode != 0 || !File.Exists(Path.Combine(stage, name)))
                    throw new IOException("C# language server installation failed: " + errors[..Math.Min(errors.Length, 1000)]);
                await File.WriteAllTextAsync(Path.Combine(stage, ".complete"), version, cancellationToken);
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

    public static string FindDotnet()
    {
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(directory => Path.Combine(directory.Trim('"'), executable)).ToList();
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot)) candidates.Insert(0, Path.Combine(dotnetRoot, executable));
        if (OperatingSystem.IsWindows()) candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", executable));
        else candidates.Add("/usr/local/share/dotnet/dotnet");
        return candidates.FirstOrDefault(File.Exists) ?? throw new FileNotFoundException("The .NET SDK could not be found.");
    }
}
