using System.Collections.Concurrent;
using MudBlazor;

namespace CodeBadger.Services;

public sealed class GitActivityService
{
    public sealed record GitActivity(Guid Id, string RepositoryPath, string Message, Severity Severity, DateTimeOffset Timestamp, string? GitCommand);

    private sealed class CommandCapture(string repositoryPath, CommandCapture? parent, bool logOnDispose, string? activityMessage)
    {
        public string RepositoryPath { get; } = repositoryPath;
        public CommandCapture? Parent { get; } = parent;
        public bool LogOnDispose { get; } = logOnDispose;
        public string? ActivityMessage { get; } = activityMessage;
        public List<string> Commands { get; } = [];
        public bool ActivityReported { get; set; }
        public Guid? ActivityId { get; set; }
    }

    private sealed class CommandCaptureScope(GitActivityService service, CommandCapture capture) : IDisposable
    {
        public string? Commands => capture.Commands.Count == 0 ? null : string.Join(Environment.NewLine, capture.Commands);

        public void Dispose()
        {
            service.FinalizeCapture(capture);
        }
    }

    private const int MaxActivitiesPerRepository = 100;
    private readonly ConcurrentDictionary<string, List<GitActivity>> _activities = new(StringComparer.OrdinalIgnoreCase);
    private readonly AsyncLocal<CommandCapture?> _commandCapture = new();

    public event Action<string>? ActivitiesChanged;

    public IDisposable CaptureCommands(string repositoryPath, bool logOnDispose = true, string? activityMessage = null)
    {
        var key = NormalizePath(repositoryPath);
        var capture = new CommandCapture(key ?? string.Empty, _commandCapture.Value, logOnDispose, activityMessage);
        _commandCapture.Value = capture;
        return new CommandCaptureScope(this, capture);
    }

    public bool RecordCommand(string repositoryPath, string command)
    {
        var key = NormalizePath(repositoryPath);
        var capture = _commandCapture.Value;
        if (key is not null && capture is not null && !capture.ActivityReported &&
            string.Equals(capture.RepositoryPath, key, StringComparison.OrdinalIgnoreCase))
        {
            capture.Commands.Add(command);
            return true;
        }
        return false;
    }

    public void RecordStandaloneCommand(string repositoryPath, string command, IReadOnlyList<string> arguments, bool success)
    {
        var key = NormalizePath(repositoryPath);
        if (key is null)
            return;

        var operation = DescribeOperation(arguments);
        Add(key, success ? $"Git {operation} completed." : $"Git {operation} failed.",
            success ? Severity.Info : Severity.Error, command);
    }

    private static string DescribeOperation(IReadOnlyList<string> arguments)
    {
        var index = 0;
        while (index < arguments.Count)
        {
            var argument = arguments[index];
            if (argument is "-C" or "-c" or "--git-dir" or "--work-tree" or "--namespace" or "--exec-path")
            {
                index += Math.Min(2, arguments.Count - index);
                continue;
            }
            if (argument.StartsWith("--", StringComparison.Ordinal) || argument == "--no-pager")
            {
                index++;
                continue;
            }
            break;
        }

        if (index >= arguments.Count)
            return "operation";

        var command = arguments[index];
        if (command is "stash" or "submodule" or "remote" or "branch" && index + 1 < arguments.Count)
            command += " " + arguments[index + 1];
        return command;
    }

    public IReadOnlyList<GitActivity> GetActivities(string repositoryPath)
    {
        var key = NormalizePath(repositoryPath);
        if (key is null || !_activities.TryGetValue(key, out var items))
            return [];

        lock (items)
            return items.ToArray();
    }

    public void Add(string repositoryPath, string message, Severity severity, string? gitCommand = null)
    {
        var key = NormalizePath(repositoryPath);
        if (key is null || string.IsNullOrWhiteSpace(message))
            return;

        var capture = _commandCapture.Value;
        if (capture is not null && string.Equals(capture.RepositoryPath, key, StringComparison.OrdinalIgnoreCase))
        {
            if (!capture.ActivityReported && capture.Commands.Count > 0)
                gitCommand = string.Join(Environment.NewLine, capture.Commands);
        }

        var items = _activities.GetOrAdd(key, _ => []);
        lock (items)
        {
            var activity = new GitActivity(Guid.NewGuid(), key, message, severity, DateTimeOffset.Now, gitCommand);
            items.Add(activity);
            if (capture is not null && string.Equals(capture.RepositoryPath, key, StringComparison.OrdinalIgnoreCase) && capture.ActivityId is null)
            {
                capture.ActivityId = activity.Id;
                capture.ActivityReported = true;
            }
            if (items.Count > MaxActivitiesPerRepository)
                items.RemoveRange(0, items.Count - MaxActivitiesPerRepository);
        }

        ActivitiesChanged?.Invoke(key);
    }

    private void FinalizeCapture(CommandCapture capture)
    {
        if (ReferenceEquals(_commandCapture.Value, capture))
            _commandCapture.Value = capture.Parent;

        if (capture.Commands.Count == 0)
            return;

        if (!capture.LogOnDispose)
            return;

        if (!capture.ActivityReported || capture.ActivityId is null)
        {
            var operation = string.Join(", ", capture.Commands
                .Select(command => DescribeOperation(command.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray()))
                .Distinct(StringComparer.OrdinalIgnoreCase));
            Add(capture.RepositoryPath, capture.ActivityMessage ?? $"Git {operation} completed.", Severity.Info,
                string.Join(Environment.NewLine, capture.Commands));
            return;
        }

        if (!_activities.TryGetValue(capture.RepositoryPath, out var items))
            return;

        lock (items)
        {
            var index = items.FindIndex(activity => activity.Id == capture.ActivityId);
            if (index >= 0)
                items[index] = items[index] with { GitCommand = string.Join(Environment.NewLine, capture.Commands) };
        }
        ActivitiesChanged?.Invoke(capture.RepositoryPath);
    }

    public void Clear(string repositoryPath)
    {
        var key = NormalizePath(repositoryPath);
        if (key is null || !_activities.TryGetValue(key, out var items))
            return;

        lock (items)
            items.Clear();
        ActivitiesChanged?.Invoke(key);
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
