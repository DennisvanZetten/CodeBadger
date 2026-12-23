namespace CodeBadger.Models;

public sealed class GlobalAutomation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string WebsiteUrl { get; set; } = string.Empty;
    public string DiskPath { get; set; } = string.Empty;
    public double MinimumFreeGb { get; set; } = 5;
    public string Kind { get; set; } = "Checklist";
    public bool Enabled { get; set; } = true;
    public string Policy { get; set; } = "ReportOnly";
    public string Schedule { get; set; } = "Daily";
    public int IntervalMinutes { get; set; } = 60;
    public DateTimeOffset ScheduledAt { get; set; } = DateTimeOffset.Now.AddDays(1);
    public DateTimeOffset? NextRunAt { get; set; }
    public string FolderPath { get; set; } = string.Empty;
    public string FolderFingerprint { get; set; } = string.Empty;
    public string FolderAction { get; set; } = "Report";
    public string RoutineType { get; set; } = "Command";
    public string Command { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string BuiltInAction { get; set; } = "RepositoryReport";
    public Guid? RepositoryId { get; set; }
    public List<GlobalAutomationChecklistItem> ChecklistItems { get; set; } = [];
    public List<GlobalAutomationRun> Runs { get; set; } = [];
}

public sealed class GlobalAutomationChecklistItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Text { get; set; } = string.Empty;
    public bool IsComplete { get; set; }
}

public sealed class GlobalAutomationRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public string Status { get; set; } = "Running";
    public string Result { get; set; } = string.Empty;
    public List<string> PendingPaths { get; set; } = [];
    public GlobalAutomationApproval? Approval { get; set; }
    public int ProgressCompleted { get; set; }
    public int ProgressTotal { get; set; }
    public string ProgressMessage { get; set; } = string.Empty;
    public List<AutomationRepositoryReport> RepositoryReports { get; set; } = [];
}

public sealed class AutomationRepositoryReport
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string Head { get; set; } = string.Empty;
    public int Changed { get; set; }
    public int Staged { get; set; }
    public int Unstaged { get; set; }
    public int Ahead { get; set; }
    public int Behind { get; set; }
    public int Conflicts { get; set; }
    public string Error { get; set; } = string.Empty;
    public List<AutomationReportCommit> RecentCommits { get; set; } = [];
    public List<string> ChangedFiles { get; set; } = [];
}

public sealed class AutomationReportCommit
{
    public string Hash { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Date { get; set; } = string.Empty;
}

public sealed class GlobalAutomationApproval
{
    public string Action { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string RoutineType { get; set; } = string.Empty;
    public string BuiltInAction { get; set; } = string.Empty;
    public Guid? RepositoryId { get; set; }
    public List<GlobalAutomationMove> Moves { get; set; } = [];
}

public sealed class GlobalAutomationMove
{
    public string Source { get; set; } = string.Empty;
    public string Destination { get; set; } = string.Empty;
    public long Length { get; set; }
    public long LastWriteUtcTicks { get; set; }
    public string ContentHash { get; set; } = string.Empty;
}
