using System.Diagnostics;

namespace CodeBadger.Services;

/// <summary>Creates a child process with a working directory on Catalyst as well as desktop .NET.</summary>
public static class EditorProcessStart
{
    public static ProcessStartInfo Create(string executable, string workingDirectory, IEnumerable<string> arguments, bool? useCatalystWorkaround = null, bool redirectInput = true)
    {
        var catalyst = useCatalystWorkaround ?? OperatingSystem.IsMacCatalyst();
        var info = new ProcessStartInfo(catalyst ? "/bin/sh" : executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (catalyst)
        {
            // The script is constant; all paths and arguments are passed as positional
            // parameters, so repository names can never become shell commands.
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("cd -- \"$1\" || exit 1; shift; exec \"$@\"");
            info.ArgumentList.Add("codebadger-editor");
            info.ArgumentList.Add(workingDirectory);
            info.ArgumentList.Add(executable);
        }
        else info.WorkingDirectory = workingDirectory;
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }
}
