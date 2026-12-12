using System.Xml.Linq;

namespace CodeBadger.Services;

public sealed class DotNetTestRunnerService
{
    private const int MaximumOutputLength = 300_000;

    public async Task<DotNetTestRunResult> RunAsync(WindowsTerminalSessionService terminalService, Guid terminalId, string command,
        CancellationToken cancellationToken = default)
    {
        var arguments = ParseCommand(command);
        var resultsDirectory = Path.Combine(Path.GetTempPath(), "codebadger-test-results-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(resultsDirectory);
        try
        {
            var runSettingsSeparator = arguments.IndexOf("--");
            if (runSettingsSeparator < 0)
                runSettingsSeparator = arguments.Count;
            arguments.InsertRange(runSettingsSeparator, ["--logger", "trx", "--results-directory", resultsDirectory]);

            if (!terminalService.IsRunning(terminalId))
                throw new InvalidOperationException("The build terminal is not running.");
            var outputPath = Path.Combine(resultsDirectory, "output.log");
            var dotnetCommand = "dotnet " + string.Join(' ', arguments.Select(QuoteArgument));
            var shellCommand = OperatingSystem.IsWindows()
                ? $"{dotnetCommand} *> {QuotePowerShellArgument(outputPath)}; $code = $LASTEXITCODE; if ($null -eq $code) {{ $code = 0 }}; Get-Content -Path {QuotePowerShellArgument(outputPath)}"
                : $"{dotnetCommand} > {QuoteArgument(outputPath)} 2>&1; __codebadger_test_status=$?; cat {QuoteArgument(outputPath)}; test $__codebadger_test_status -eq 0";
            var execution = await terminalService.RunCommandAndWaitAsync(terminalId, shellCommand, cancellationToken);

            var testCases = new List<DotNetTestCaseResult>();
            foreach (var trxPath in Directory.EnumerateFiles(resultsDirectory, "*.trx", SearchOption.AllDirectories))
                testCases.AddRange(ReadTestCases(trxPath));

            var outputText = File.Exists(outputPath) ? await File.ReadAllTextAsync(outputPath, cancellationToken) : execution.Output;
            if (outputText.Length > MaximumOutputLength)
                outputText = outputText[^MaximumOutputLength..];
            var failed = testCases.Any(test => test.Outcome == DotNetTestOutcome.Failed) || execution.ExitCode != 0;
            var reason = execution.ExitCode != 0 && !testCases.Any(test => test.Outcome == DotNetTestOutcome.Failed)
                ? FindUsefulOutput(outputText) ?? $"dotnet test exited with code {execution.ExitCode}."
                : null;
            return new DotNetTestRunResult(command, execution.ExitCode, testCases, outputText, failed, reason);
        }
        finally
        {
            try { Directory.Delete(resultsDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static List<string> ParseCommand(string command)
    {
        var tokens = new List<string>();
        var token = new System.Text.StringBuilder();
        var inQuotes = false;
        var started = false;
        foreach (var character in command.Trim())
        {
            if (character == '"')
            {
                inQuotes = !inQuotes;
                started = true;
            }
            else if (char.IsWhiteSpace(character) && !inQuotes)
            {
                if (started)
                {
                    tokens.Add(token.ToString());
                    token.Clear();
                    started = false;
                }
            }
            else
            {
                token.Append(character);
                started = true;
            }
        }
        if (inQuotes)
            throw new ArgumentException("The .NET test command has an unmatched double quote.", nameof(command));
        if (started)
            tokens.Add(token.ToString());
        if (tokens.Count < 2 || !tokens[0].Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
            !tokens[1].Equals("test", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only dotnet test commands can be shown in the test results list.", nameof(command));
        if (tokens.Any(argument => argument is "--logger" or "-l" or "--results-directory" ||
                                   argument.StartsWith("--logger=", StringComparison.OrdinalIgnoreCase) ||
                                   argument.StartsWith("--results-directory=", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Remove the existing logger and results-directory options to use the test results list.", nameof(command));
        return tokens.Skip(1).ToList();
    }

    private static string QuoteArgument(string argument) => OperatingSystem.IsWindows()
        ? QuotePowerShellArgument(argument)
        : "'" + argument.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static string QuotePowerShellArgument(string argument) => "'" + argument.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static IEnumerable<DotNetTestCaseResult> ReadTestCases(string trxPath)
    {
        var document = XDocument.Load(trxPath);
        return document.Descendants().Where(element => element.Name.LocalName == "UnitTestResult")
            .Select(element =>
            {
                var outcomeText = (string?)element.Attribute("outcome") ?? "";
                var outcome = outcomeText.Equals("Passed", StringComparison.OrdinalIgnoreCase)
                    ? DotNetTestOutcome.Passed
                    : outcomeText.Equals("Failed", StringComparison.OrdinalIgnoreCase)
                        ? DotNetTestOutcome.Failed
                        : DotNetTestOutcome.Skipped;
                var errorInfo = element.Elements().FirstOrDefault(child => child.Name.LocalName == "Output")?
                    .Elements().FirstOrDefault(child => child.Name.LocalName == "ErrorInfo");
                var message = errorInfo?.Elements().FirstOrDefault(child => child.Name.LocalName == "Message")?.Value.Trim();
                var stackTrace = errorInfo?.Elements().FirstOrDefault(child => child.Name.LocalName == "StackTrace")?.Value.Trim();
                var reason = string.Join(Environment.NewLine, new[] { message, stackTrace }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
                return new DotNetTestCaseResult(
                    (string?)element.Attribute("testName") ?? "(unnamed test)",
                    outcome,
                    string.IsNullOrWhiteSpace(reason) ? null : reason,
                    (string?)element.Attribute("duration"));
            }).ToArray();
    }

    private static string? FindUsefulOutput(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return lines.LastOrDefault(line => line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                                           line.Contains("failed", StringComparison.OrdinalIgnoreCase));
    }

}

public enum DotNetTestOutcome { Passed, Failed, Skipped }

public sealed record DotNetTestCaseResult(string Name, DotNetTestOutcome Outcome, string? Error, string? Duration);

public sealed record DotNetTestRunResult(string Command, int ExitCode, IReadOnlyList<DotNetTestCaseResult> Tests,
    string Output, bool Failed, string? Error);
