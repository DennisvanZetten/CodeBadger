using System.Collections.Concurrent;
using MudBlazor;

namespace CodeBadger.Services;

public sealed class GitActivityService
{
    public sealed record GitActivity(Guid Id, string RepositoryPath, string Message, Severity Severity, DateTimeOffset Timestamp, string? GitCommand);

    private sealed class CommandCapture(string repositoryPath, CommandCapture? parent)
    {
        public string RepositoryPath { get; } = repositoryPath;
        public CommandCapture? Parent { get; } = parent;
        public List<string> Commands { get; } = [];
    }

    private sealed class CommandCaptureScope(GitActivityService service, CommandCapture capture) : IDisposable
    {
        public string? Commands => capture.Commands.Count == 0 ? null : string.Join(Environment.NewLine, capture.Commands);

        public void Dispose()
        {
            if (ReferenceEquals(service._commandCapture.Value, capture))
                service._commandCapture.Value = capture.Parent;
        }
    }

    private const int MaxActivitiesPerRepository = 100;
    private readonly ConcurrentDictionary<string, List<GitActivity>> _activities = new(StringComparer.OrdinalIgnoreCase);
    private readonly AsyncLocal<CommandCapture?> _commandCapture = new();

    public event Action<string>? ActivitiesChanged;

    public IDisposable CaptureCommands(string repositoryPath)
    {
        var key = NormalizePath(repositoryPath);
        var capture = new CommandCapture(key ?? string.Empty, _commandCapture.Value);
        _commandCapture.Value = capture;
        return new CommandCaptureScope(this, capture);
    }

    public void RecordCommand(string repositoryPath, string command)
    {
        var key = NormalizePath(repositoryPath);
        var capture = _commandCapture.Value;
        if (key is not null && capture is not null && string.Equals(capture.RepositoryPath, key, StringComparison.OrdinalIgnoreCase))
            capture.Commands.Add(command);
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
            gitCommand = capture.Commands.Count == 0 ? gitCommand : string.Join(Environment.NewLine, capture.Commands);

        var items = _activities.GetOrAdd(key, _ => []);
        lock (items)
        {
            items.Add(new GitActivity(Guid.NewGuid(), key, message, severity, DateTimeOffset.Now, gitCommand));
            if (items.Count > MaxActivitiesPerRepository)
                items.RemoveRange(0, items.Count - MaxActivitiesPerRepository);
        }

        ActivitiesChanged?.Invoke(key);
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
