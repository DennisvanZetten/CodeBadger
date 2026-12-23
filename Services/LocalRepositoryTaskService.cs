using System.Text.Json;
using System.Diagnostics;
using CodeBadger.Models;
using Microsoft.Maui.Storage;
using Microsoft.Extensions.Logging;

namespace CodeBadger.Services;

public sealed class LocalRepositoryTaskService(
    LauncherSettingsService settingsService,
    RepositoryAnalysisService repositoryAnalysis,
    AiCommitMessageService ai,
    ILogger<LocalRepositoryTaskService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _directory = Path.Combine(FileSystem.AppDataDirectory, "repository-tasks");
    private readonly SemaphoreSlim _schedulerGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _started;

    public event Action<Guid>? TasksChanged;

    public async Task<IReadOnlyList<RepositoryScheduledTask>> LoadAsync(Guid repositoryId, CancellationToken cancellationToken = default)
    {
        var path = GetPath(repositoryId);
        if (!File.Exists(path)) return [];
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<List<RepositoryScheduledTask>>(stream, JsonOptions, cancellationToken) ?? [];
        }
        catch (JsonException) { return []; }
    }

    public async Task<RepositoryScheduledTask> CreateAsync(Guid repositoryId, string name, string instructions,
        string trigger, string schedule, DateTimeOffset scheduledAt, string actionType = "Report",
        string command = "", string executionPolicy = "AskBeforeRun", int intervalMinutes = 60, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Enter a task name.");
        if (actionType is not ("Report" or "Build" or "Test")) throw new InvalidOperationException("Choose a supported automation action.");
        if (actionType == "Report" && string.IsNullOrWhiteSpace(instructions)) throw new InvalidOperationException("Enter task instructions.");
        if ((actionType is "Build" or "Test") && string.IsNullOrWhiteSpace(command)) throw new InvalidOperationException("Enter a build or test command.");
        if ((actionType is "Build" or "Test") && executionPolicy is not ("AskBeforeRun" or "Automatic")) throw new InvalidOperationException("Choose an execution policy.");
        if (instructions.Length > 4000) throw new InvalidOperationException("Task instructions must be 4,000 characters or fewer.");
        if (trigger is not ("Schedule" or "GitCommit" or "WorkingTree" or "GitPush"))
            throw new InvalidOperationException("Choose a supported trigger.");
        if (trigger == "Schedule" && scheduledAt <= DateTimeOffset.Now)
            throw new InvalidOperationException("Choose a future start time.");
        if (trigger == "Schedule" && !AutomationSchedule.IsSupported(schedule))
            throw new InvalidOperationException("Choose a supported schedule.");
        if (trigger == "Schedule" && schedule == "Interval" && (intervalMinutes < 1 || intervalMinutes > 10080))
            throw new InvalidOperationException("Interval must be between 1 and 10080 minutes.");

        var tasks = (await LoadAsync(repositoryId, cancellationToken)).ToList();
        var task = new RepositoryScheduledTask
        {
            Name = name.Trim(), Instructions = instructions.Trim(), Trigger = trigger, Schedule = schedule,
            ActionType = actionType, Command = command.Trim(), ExecutionPolicy = executionPolicy, IntervalMinutes = intervalMinutes,
            ScheduledAt = scheduledAt.ToLocalTime(), NextRunAt = trigger == "Schedule"
                ? (schedule == "Weekdays" && (scheduledAt.LocalDateTime.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                    ? AutomationSchedule.NextAfter(schedule, scheduledAt, intervalMinutes, scheduledAt) : scheduledAt.ToLocalTime()) : null
        };
        if (trigger is "GitCommit" or "WorkingTree" or "GitPush")
        {
            var settings = await settingsService.LoadAsync();
            var repository = settings.Repositories.FirstOrDefault(item => item.Id == repositoryId);
            if (repository is null) throw new InvalidOperationException("Repository not found.");
            task.LastTriggerFingerprint = await GetGitTriggerFingerprintAsync(repository, trigger, cancellationToken);
        }
        tasks.Insert(0, task);
        await SaveAsync(repositoryId, tasks, cancellationToken);
        TasksChanged?.Invoke(repositoryId);
        return task;
    }

    public async Task DeleteAsync(Guid repositoryId, Guid taskId, CancellationToken cancellationToken = default)
    {
        var tasks = (await LoadAsync(repositoryId, cancellationToken)).ToList();
        tasks.RemoveAll(task => task.Id == taskId);
        await SaveAsync(repositoryId, tasks, cancellationToken);
        TasksChanged?.Invoke(repositoryId);
    }

    public async Task SetPausedAsync(Guid repositoryId, Guid taskId, bool paused, CancellationToken cancellationToken = default)
    {
        var tasks = (await LoadAsync(repositoryId, cancellationToken)).ToList();
        var task = tasks.FirstOrDefault(item => item.Id == taskId);
        if (task is null) return;
        task.IsPaused = paused;
        if (!paused && task.Trigger == "Schedule")
        {
            task.NextRunAt = AutomationSchedule.NextOnResume(task.Schedule, task.ScheduledAt,
                task.IntervalMinutes, task.NextRunAt, DateTimeOffset.Now);
        }
        await SaveAsync(repositoryId, tasks, cancellationToken);
        TasksChanged?.Invoke(repositoryId);
    }

    public async Task RunNowAsync(RepositoryEntry repository, Guid taskId, CancellationToken cancellationToken = default)
    {
        await _schedulerGate.WaitAsync(cancellationToken);
        try { await ExecuteAsync(repository, taskId, scheduled: false, cancellationToken); }
        finally { _schedulerGate.Release(); }
    }

    public void StartScheduler()
    {
        if (_started) return;
        _started = true;
        _ = RunSchedulerAsync(_shutdown.Token);
    }

    private async Task RunSchedulerAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RecordMissedRunsAsync(DateTimeOffset.Now, startup: true, cancellationToken);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(cancellationToken))
                await RunDueTasksAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { logger.LogError(exception, "Local repository task scheduler stopped unexpectedly."); }
    }

    private async Task RecordMissedRunsAsync(DateTimeOffset now, bool startup, CancellationToken cancellationToken)
    {
        var settings = await settingsService.LoadAsync();
        foreach (var repository in settings.Repositories)
        {
            var tasks = (await LoadAsync(repository.Id, cancellationToken)).ToList();
            var changed = false;
            foreach (var task in tasks.Where(item => !item.IsPaused && item.Trigger == "Schedule" &&
                         item.NextRunAt is { } due && AutomationSchedule.IsMissed(due, now, startup)))
            {
                task.Runs.Insert(0, new RepositoryScheduledTaskRun
                {
                    StartedAt = task.NextRunAt!.Value, Status = "Missed",
                    Result = "The scheduled run was missed while CodeBadger or the computer was unavailable."
                });
                AdvanceSchedule(task, now);
                if (task.Trigger == "Schedule" && task.Schedule == "Once") task.IsPaused = true;
                changed = true;
            }
            if (!changed) continue;
            await SaveAsync(repository.Id, tasks, cancellationToken);
            TasksChanged?.Invoke(repository.Id);
        }
    }

    private async Task RunDueTasksAsync(CancellationToken cancellationToken)
    {
        if (!await _schedulerGate.WaitAsync(0, cancellationToken)) return;
        try
        {
            await RecordMissedRunsAsync(DateTimeOffset.Now, startup: false, cancellationToken);
            var settings = await settingsService.LoadAsync();
            foreach (var repository in settings.Repositories)
            {
                foreach (var task in await LoadAsync(repository.Id, cancellationToken))
                {
                    if (!task.IsPaused && task.Trigger != "Schedule")
                    {
                        var fingerprint = await GetGitTriggerFingerprintAsync(repository, task.Trigger, cancellationToken);
                        if (!string.IsNullOrEmpty(fingerprint) && fingerprint != task.LastTriggerFingerprint)
                        {
                            var previousFingerprint = task.LastTriggerFingerprint;
                            var shouldRun = task.Trigger == "GitPush"
                                ? fingerprint.StartsWith("synced:", StringComparison.Ordinal) &&
                                  (previousFingerprint.StartsWith("pending:", StringComparison.Ordinal) ||
                                   previousFingerprint.StartsWith("unpublished:", StringComparison.Ordinal))
                                : !string.IsNullOrEmpty(previousFingerprint);
                            task.LastTriggerFingerprint = fingerprint;
                            await UpdateTaskAsync(repository.Id, task, cancellationToken);
                            if (shouldRun)
                                await ExecuteAsync(repository, task.Id, scheduled: false, cancellationToken);
                        }
                        continue;
                    }
                    if (task.IsPaused || task.NextRunAt is not { } due || due > DateTimeOffset.Now) continue;
                    await ExecuteAsync(repository, task.Id, scheduled: true, cancellationToken);
                }
            }
        }
        finally { _schedulerGate.Release(); }
    }

    private async Task<string> GetGitTriggerFingerprintAsync(RepositoryEntry repository, string trigger,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(repository.Path)) return string.Empty;
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (trigger == "GitCommit")
                return await repositoryAnalysis.GetGitHeadFingerprintAsync(repository.Path, cancellationToken);
            if (trigger == "WorkingTree")
                return await repositoryAnalysis.GetGitWorkingTreeFingerprintAsync(repository.Path, cancellationToken);
            if (trigger == "GitPush")
                return await repositoryAnalysis.GetGitPushFingerprintAsync(repository.Path, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            logger.LogDebug(exception, "Could not evaluate {Trigger} for repository {RepositoryId}.", trigger, repository.Id);
        }
        return string.Empty;
    }

    private async Task UpdateTaskAsync(Guid repositoryId, RepositoryScheduledTask updated,
        CancellationToken cancellationToken)
    {
        var tasks = (await LoadAsync(repositoryId, cancellationToken)).ToList();
        var task = tasks.FirstOrDefault(item => item.Id == updated.Id);
        if (task is null) return;
        task.LastTriggerFingerprint = updated.LastTriggerFingerprint;
        await SaveAsync(repositoryId, tasks, cancellationToken);
    }

    private async Task ExecuteAsync(RepositoryEntry repository, Guid taskId, bool scheduled, CancellationToken cancellationToken)
    {
        var tasks = (await LoadAsync(repository.Id, cancellationToken)).ToList();
        var task = tasks.FirstOrDefault(item => item.Id == taskId);
            if (task is null || (scheduled && (task.IsPaused || task.NextRunAt is null || task.NextRunAt > DateTimeOffset.Now))) return;

        var run = new RepositoryScheduledTaskRun();
        task.Runs.Insert(0, run);
        if (scheduled)
        {
            AdvanceSchedule(task, DateTimeOffset.Now);
        }
        else if (task.Trigger == "Schedule" && task.Schedule == "Once" && task.NextRunAt <= DateTimeOffset.Now)
        {
            task.NextRunAt = null;
            task.IsPaused = true;
        }
        await SaveAsync(repository.Id, tasks, cancellationToken);
        TasksChanged?.Invoke(repository.Id);

        try
        {
            if (task.ActionType is "Build" or "Test")
            {
                run.PendingCommand = task.Command;
                if (task.ExecutionPolicy == "AskBeforeRun")
                {
                    run.Status = "Awaiting approval";
                    run.Result = task.Command;
                }
                else await ExecuteCommandAsync(repository.Path, run, cancellationToken);
            }
            else
            {
                var settings = await settingsService.LoadAsync();
                var inputLimit = Math.Clamp(settings.AiMaxInputTokens, 256, 200000) * 4;
                var (context, filesRead) = await repositoryAnalysis.ReadRepositoryContextAsync(repository.Path,
                    cancellationToken: cancellationToken, maxCharacters: Math.Max(0, inputLimit - task.Instructions.Length - 1200));
                if (filesRead == 0) throw new InvalidOperationException("No readable source files were found in this repository.");
                var prompt = $"You are performing a read-only scheduled task for repository '{repository.Name}'.\n" +
                             $"Task instructions:\n{task.Instructions}\n\n" +
                             "Use the repository context below as evidence. Do not claim to have changed files or run commands. " +
                             "Return a useful, concise result and mention uncertainty.\n\nRepository context:\n" + context;
                var result = await ai.GenerateLocalRepositoryTaskAsync(settings, prompt, cancellationToken);
                if (!result.Success) throw new InvalidOperationException(result.Error);
                run.Status = "Completed";
                run.Result = result.Title;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            run.Status = "Canceled";
            run.Result = "Task execution was canceled.";
        }
        catch (Exception exception)
        {
            run.Status = "Failed";
            run.Result = exception.Message;
            logger.LogWarning(exception, "Local task {TaskId} failed for repository {RepositoryId}.", taskId, repository.Id);
        }

        tasks = (await LoadAsync(repository.Id, cancellationToken)).ToList();
        task = tasks.FirstOrDefault(item => item.Id == taskId);
        if (task is not null)
        {
            task.Runs.RemoveAll(item => item.Id == run.Id);
            task.Runs.Insert(0, run);
            if (task.Runs.Count > 50) task.Runs.RemoveRange(50, task.Runs.Count - 50);
            await SaveAsync(repository.Id, tasks, cancellationToken);
        }
        TasksChanged?.Invoke(repository.Id);
    }

    public async Task ApproveRunAsync(RepositoryEntry repository, Guid taskId, Guid runId, CancellationToken cancellationToken = default)
    {
        await _schedulerGate.WaitAsync(cancellationToken);
        try
        {
            var tasks = (await LoadAsync(repository.Id, cancellationToken)).ToList();
            var run = tasks.FirstOrDefault(item => item.Id == taskId)?.Runs.FirstOrDefault(item => item.Id == runId);
            if (run is null || run.Status != "Awaiting approval" || string.IsNullOrWhiteSpace(run.PendingCommand)) return;
            run.Status = "Running";
            await SaveAsync(repository.Id, tasks, cancellationToken);
            TasksChanged?.Invoke(repository.Id);
            try { await ExecuteCommandAsync(repository.Path, run, cancellationToken); }
            catch (Exception exception) { run.Status = "Failed"; run.Result = exception.Message; }
            tasks = (await LoadAsync(repository.Id, cancellationToken)).ToList();
            var stored = tasks.FirstOrDefault(item => item.Id == taskId)?.Runs.FirstOrDefault(item => item.Id == runId);
            if (stored is not null)
            {
                stored.Status = run.Status;
                stored.Result = run.Result;
                await SaveAsync(repository.Id, tasks, cancellationToken);
            }
            TasksChanged?.Invoke(repository.Id);
        }
        finally { _schedulerGate.Release(); }
    }

    private static async Task ExecuteCommandAsync(string repositoryPath, RepositoryScheduledTaskRun run, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(repositoryPath)) throw new DirectoryNotFoundException("Repository path does not exist.");
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh")
        {
            WorkingDirectory = repositoryPath, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add(OperatingSystem.IsWindows() ? "/c" : "-lc");
        start.ArgumentList.Add(run.PendingCommand);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the command.");
        using var registration = cancellationToken.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch { } });
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;
        run.Status = process.ExitCode == 0 ? "Completed" : "Failed";
        var text = $"Exit code: {process.ExitCode}{Environment.NewLine}{output}{Environment.NewLine}{error}".Trim();
        run.Result = text.Length > 100_000 ? text[..100_000] : text;
    }

    private static void AdvanceSchedule(RepositoryScheduledTask task, DateTimeOffset now)
    {
        task.NextRunAt = AutomationSchedule.NextAfter(task.Schedule, task.ScheduledAt, task.IntervalMinutes, now);
    }

    private async Task SaveAsync(Guid repositoryId, IReadOnlyList<RepositoryScheduledTask> tasks,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_directory);
        var path = GetPath(repositoryId);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var output = File.Create(temporary))
                await JsonSerializer.SerializeAsync(output, tasks, JsonOptions, cancellationToken);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private string GetPath(Guid repositoryId) => Path.Combine(_directory, repositoryId.ToString("N") + ".json");
}
