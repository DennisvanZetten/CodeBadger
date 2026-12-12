using CodeBadger.Services;
using System.Diagnostics;
using System.Text.RegularExpressions;

foreach (var windows in new[] { false, true })
{
    var marker = new TerminalCommandMarker();
    var command = marker.Wrap("echo test", windows);
    var parts = Regex.Match(command, @"'(__CODEBADGER_EXIT_)'\s*(?:\+\s*)?'([0-9a-f]{32}__)'");
    if (!parts.Success)
        throw new Exception("Marker must be split in the echoed command.");
    var token = parts.Groups[1].Value + parts.Groups[2].Value;
    if (command.Contains(token, StringComparison.Ordinal) || marker.TryReadExitCode(command + "\r\n0\r\n", out _))
        throw new Exception("The echoed command was mistaken for completion.");
    if (marker.TryReadExitCode($"{token}\\n%s\\n\x1b[0m\r\n12\r\n", out _))
        throw new Exception("An echoed marker with a later numeric line was mistaken for completion.");
    if (marker.TryReadExitCode($"\r\n{token}\r\n1", out _))
        throw new Exception("An incomplete exit code was accepted.");
    if (!marker.TryReadExitCode($"output\r\n{token}\r\n17\r\n", out var code) || code != 17)
        throw new Exception("The complete exit marker was not recognized.");
    if (!marker.TryReadExitCode($"output\n{token}\n-1\n", out code) || code != -1)
        throw new Exception("The LF-only exit marker was not recognized.");
}

if (!OperatingSystem.IsWindows())
{
    var marker = new TerminalCommandMarker();
    var start = new ProcessStartInfo("/bin/zsh") { RedirectStandardOutput = true, UseShellExecute = false };
    start.ArgumentList.Add("-c");
    start.ArgumentList.Add(marker.Wrap("sleep 1; printf 'finished\\n'; (exit 7)", windows: false));
    var watch = Stopwatch.StartNew();
    using var process = Process.Start(start) ?? throw new Exception("Could not start zsh.");
    var output = await process.StandardOutput.ReadToEndAsync();
    await process.WaitForExitAsync();
    if (watch.Elapsed < TimeSpan.FromMilliseconds(900) || !output.Contains("finished", StringComparison.Ordinal) ||
        !marker.TryReadExitCode(output, out var exitCode) || exitCode != 7)
        throw new Exception("Shell command did not finish with the expected exit code.");

    foreach (var expectedCode in new[] { 0, 7 })
    {
        var outputPath = Path.Combine(Path.GetTempPath(), "codebadger-output-" + Guid.NewGuid().ToString("N") + "'test.log");
        try
        {
            marker = new TerminalCommandMarker();
            var live = DotNetTestShellCommand.Create($"(printf 'starting\\n'; sleep 2; printf 'finished\\n'; exit {expectedCode})", outputPath, false);
            start = new ProcessStartInfo("/bin/zsh") { RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(marker.Wrap(live, windows: false));
            watch.Restart();
            using var liveProcess = Process.Start(start) ?? throw new Exception("Could not start zsh.");
            var firstLine = await liveProcess.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(1));
            if (firstLine != "starting" || liveProcess.HasExited)
                throw new Exception("Test output was not streamed before the command finished.");
            var remainder = await liveProcess.StandardOutput.ReadToEndAsync();
            await liveProcess.WaitForExitAsync();
            if (!marker.TryReadExitCode(firstLine + "\n" + remainder, out exitCode) || exitCode != expectedCode ||
                !(await File.ReadAllTextAsync(outputPath)).Contains("finished", StringComparison.Ordinal))
                throw new Exception("Streaming lost output or the command exit code.");
        }
        finally { if (File.Exists(outputPath)) File.Delete(outputPath); }
    }
}
Console.WriteLine("PASS: terminal completion ignores command echoes and waits for the actual exit marker.");
