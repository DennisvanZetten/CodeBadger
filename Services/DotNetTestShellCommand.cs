namespace CodeBadger.Services;

internal static class DotNetTestShellCommand
{
    public static string Create(string dotnetCommand, string outputPath, bool windows) => windows
        ? $"{dotnetCommand} 2>&1 | Tee-Object -FilePath {Quote(outputPath, true)}; $code = $LASTEXITCODE; if ($null -eq $code) {{ $code = 0 }}"
        : $"{dotnetCommand} 2>&1 | tee {Quote(outputPath, false)}; __codebadger_test_status=${{pipestatus[1]}}; (exit $__codebadger_test_status)";

    private static string Quote(string value, bool windows) => "'" + value.Replace("'", windows ? "''" : "'\"'\"'", StringComparison.Ordinal) + "'";
}
