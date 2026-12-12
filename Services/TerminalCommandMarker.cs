using System.Text.RegularExpressions;

namespace CodeBadger.Services;

// The shell echoes input before executing it. Never put the complete marker in
// the input line, otherwise the echo can be mistaken for a completed command.
internal sealed class TerminalCommandMarker
{
    private const string Prefix = "__CODEBADGER_EXIT_";
    private readonly string _id = Guid.NewGuid().ToString("N");
    private string Marker => Prefix + _id + "__";

    public string Wrap(string command, bool windows, bool interruptOnCancel = true) => windows
        ? $"{command}; $code = $LASTEXITCODE; if ($null -eq $code) {{ $code = 0 }}; Write-Output ('{Prefix}' + '{_id}__'); Write-Output $code"
        : $"{command}; __codebadger_status=$?; printf '\\n%s%s\\n%s\\n' '{Prefix}' '{_id}__' \"$__codebadger_status\"";

    public bool TryReadExitCode(string output, out int exitCode)
    {
        exitCode = 0;
        var match = Regex.Match(output, @"(?:^|[\r\n])" + Regex.Escape(Marker) +
            @"\r?\n(-?\d+)\r?\n", RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Groups[1].Value, out exitCode);
    }
}
