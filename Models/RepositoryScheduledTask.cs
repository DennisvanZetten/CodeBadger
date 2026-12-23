namespace CodeBadger.Models;

public sealed class RepositoryScheduledTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Instructions { get; set; } = string.Empty;
    public string ActionType { get; set; } = "Report";
    public string Command { get; set; } = string.Empty;
    public string FilePattern { get; set; } = string.Empty;
    public string ExecutionPolicy { get; set; } = "AskBeforeRun";
    public bool SummarizeOutput { get; set; }
    public string Trigger { get; set; } = "Schedule";
    public string Schedule { get; set; } = "Once";
    public int IntervalMinutes { get; set; } = 60;
    public DateTimeOffset ScheduledAt { get; set; }
    public DateTimeOffset? NextRunAt { get; set; }
    public bool IsPaused { get; set; }
    public string LastTriggerFingerprint { get; set; } = string.Empty;
    public List<RepositoryScheduledTaskRun> Runs { get; set; } = [];
}

public sealed class RepositoryScheduledTaskRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public string Status { get; set; } = "Running";
    public string Result { get; set; } = string.Empty;
    public string PendingCommand { get; set; } = string.Empty;
    public bool SummarizeOutput { get; set; }
}
