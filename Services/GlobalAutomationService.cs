using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CodeBadger.Models;
using Microsoft.Maui.Storage;
using Microsoft.Extensions.Logging;

namespace CodeBadger.Services;

public sealed class GlobalAutomationService(
    LauncherSettingsService settingsService,
    RepositoryAnalysisService repositoryAnalysis,
    AiCommitMessageService ai,
    GitBranchService git,
    ILogger<GlobalAutomationService> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _started;

    public event Action? AutomationsChanged;
    public event Action<Guid>? ChecklistDue;
    public event Action<string>? AutomationWarning;
    public event Action<AutomationProgress>? ProgressChanged;

    public async Task<IReadOnlyList<GlobalAutomation>> LoadAsync(CancellationToken cancellationToken = default) =>
        (await settingsService.LoadAsync()).GlobalAutomations ?? [];

    public async Task SaveAsync(GlobalAutomation automation, CancellationToken cancellationToken = default)
    {
        Validate(automation);
        var settings = await settingsService.LoadAsync();
        var current = settings.GlobalAutomations ??= [];
        var index = current.FindIndex(item => item.Id == automation.Id);
        if (index >= 0) current[index] = automation;
        else
        {
            automation.Id = automation.Id == Guid.Empty ? Guid.NewGuid() : automation.Id;
            current.Insert(0, automation);
        }
        await settingsService.SaveAsync(settings);
        AutomationsChanged?.Invoke();
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.LoadAsync();
        settings.GlobalAutomations.RemoveAll(item => item.Id == id);
        await settingsService.SaveAsync(settings);
        AutomationsChanged?.Invoke();
    }

    public async Task ToggleAsync(Guid id, bool enabled, CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.LoadAsync();
        var automation = settings.GlobalAutomations.FirstOrDefault(item => item.Id == id);
        if (automation is null) return;
        automation.Enabled = enabled;
        if (enabled && IsScheduledKind(automation.Kind))
            automation.NextRunAt = AutomationSchedule.NextOnResume(automation.Schedule, automation.ScheduledAt,
                automation.IntervalMinutes, automation.NextRunAt, DateTimeOffset.Now);
        await settingsService.SaveAsync(settings);
        AutomationsChanged?.Invoke();
    }

    public async Task SetChecklistItemAsync(Guid automationId, Guid itemId, bool completed, CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.LoadAsync();
        var automation = settings.GlobalAutomations.FirstOrDefault(item => item.Id == automationId);
        var checklistItem = automation?.ChecklistItems.FirstOrDefault(item => item.Id == itemId);
        if (checklistItem is null) return;
        checklistItem.IsComplete = completed;
        await settingsService.SaveAsync(settings);
        AutomationsChanged?.Invoke();
    }

    public async Task RunNowAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { await RunOneAsync(id, manual: true, cancellationToken); }
        finally { _gate.Release(); }
    }

    public void StartScheduler()
    {
        if (_started) return;
        _started = true;
        _ = SchedulerAsync(_shutdown.Token);
    }

    private async Task SchedulerAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RecordMissedRunsAsync(DateTimeOffset.Now, startup: true, cancellationToken);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await CheckFolderTriggersAsync(cancellationToken);
                if (!await _gate.WaitAsync(0, cancellationToken)) continue;
                try
                {
                    await RecordMissedRunsAsync(DateTimeOffset.Now, startup: false, cancellationToken);
                    var settings = await settingsService.LoadAsync();
                    var due = settings.GlobalAutomations.Where(item => item.Enabled &&
                        IsScheduledKind(item.Kind) && AutomationSchedule.IsSupported(item.Schedule) &&
                        item.NextRunAt is { } next && next <= DateTimeOffset.Now).Select(item => item.Id).ToArray();
                    foreach (var id in due) await RunOneAsync(id, manual: false, cancellationToken);
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { logger.LogError(exception, "Global automation scheduler failed."); }
    }

    private async Task RecordMissedRunsAsync(DateTimeOffset now, bool startup, CancellationToken cancellationToken)
    {
        var settings = await settingsService.LoadAsync();
        var changed = false;
        foreach (var automation in settings.GlobalAutomations.Where(item => item.Enabled &&
                     IsScheduledKind(item.Kind) && AutomationSchedule.IsSupported(item.Schedule) &&
                     item.NextRunAt is { } due && AutomationSchedule.IsMissed(due, now, startup)))
        {
            automation.Runs.Insert(0, new GlobalAutomationRun
            {
                StartedAt = automation.NextRunAt!.Value,
                Status = "Missed",
                Result = "The scheduled run was missed while CodeBadger or the computer was unavailable."
            });
            TrimRuns(automation.Runs);
            automation.NextRunAt = AutomationSchedule.NextAfter(automation.Schedule, automation.ScheduledAt, automation.IntervalMinutes, now);
            if (automation.NextRunAt is null) automation.Enabled = false;
            changed = true;
        }
        if (!changed) return;
        await settingsService.SaveAsync(settings);
        AutomationsChanged?.Invoke();
    }

    private async Task CheckFolderTriggersAsync(CancellationToken cancellationToken)
    {
        var settings = await settingsService.LoadAsync();
        foreach (var automation in settings.GlobalAutomations.Where(item => item.Enabled && item.Kind == "FolderWatch"))
        {
            if (!Directory.Exists(automation.FolderPath)) continue;
            var fingerprint = await GetFolderFingerprintAsync(automation.FolderPath, cancellationToken);
            if (string.IsNullOrEmpty(fingerprint) || fingerprint == automation.FolderFingerprint) continue;
            var previous = automation.FolderFingerprint;
            automation.FolderFingerprint = fingerprint;
            await settingsService.SaveAsync(settings);
            if (string.IsNullOrEmpty(previous)) continue;

            var result = new GlobalAutomationRun { StartedAt = DateTimeOffset.Now, Status = "Completed" };
            if (automation.Policy == "ReportOnly" || automation.FolderAction == "Report")
                result.Result = await DescribeFolderAsync(automation.FolderPath, cancellationToken);
            else if (automation.FolderAction == "Organize" && automation.Policy == "Automatic")
            {
                var moved = await OrganizeFolderAsync(automation.FolderPath, cancellationToken);
                result.Result = moved.Count == 0 ? "No files needed organization." :
                    "Moved files into extension-named folders:" + Environment.NewLine + string.Join(Environment.NewLine, moved);
            }
            else
            {
                result.Status = "Awaiting approval";
                result.Result = automation.FolderAction == "Organize"
                    ? "Folder changes detected. Approve organization in the automation run before any files are moved."
                    : "Folder changes detected. Review the new and changed files.";
                result.Approval = await PrepareFolderApprovalAsync(automation.FolderPath, cancellationToken);
                result.PendingPaths = result.Approval.Moves.Select(move => $"{move.Source} → {move.Destination}").ToList();
            }
            automation.Runs.Insert(0, result);
            TrimRuns(automation.Runs);
            await settingsService.SaveAsync(settings);
            AutomationsChanged?.Invoke();
        }
    }

    private async Task RunOneAsync(Guid id, bool manual, CancellationToken cancellationToken)
    {
        var settings = await settingsService.LoadAsync();
        var automation = settings.GlobalAutomations.FirstOrDefault(item => item.Id == id);
        if (automation is null || (!manual && !automation.Enabled)) return;

        if (!manual && IsScheduledKind(automation.Kind))
        {
            automation.NextRunAt = AutomationSchedule.NextAfter(automation.Schedule, automation.ScheduledAt, automation.IntervalMinutes, DateTimeOffset.Now);
            if (automation.NextRunAt is null) automation.Enabled = false;
        }

        var run = new GlobalAutomationRun();
        if (automation.Kind == "RepositoriesReport")
        {
            run.ProgressTotal = settings.Repositories.Count(item => item.IsActive);
        }
        automation.Runs.Insert(0, run);
        TrimRuns(automation.Runs);
        await settingsService.SaveAsync(settings);
        AutomationsChanged?.Invoke();
        if (automation.Kind == "RepositoriesReport")
            ProgressChanged?.Invoke(new AutomationProgress(automation.Id, run.Id, 0, run.ProgressTotal, string.Empty, true));

        try
        {
            if (automation.Kind == "Checklist")
            {
                run.Status = "Completed";
                run.Result = string.Join(Environment.NewLine, automation.ChecklistItems.Select(item =>
                    $"[{(item.IsComplete ? "x" : " ")}] {item.Text}"));
            }
            else if (automation.Kind == "Reminder")
            {
                run.Status = "Completed";
                run.Result = automation.Message;
            }
            else if (automation.Kind == "WebsiteCheck")
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                using var response = await client.GetAsync(automation.WebsiteUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                run.Status = response.IsSuccessStatusCode ? "Completed" : "Failed";
                run.Result = $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}";
            }
            else if (automation.Kind == "DiskCheck")
            {
                var path = Path.GetFullPath(automation.DiskPath);
                var drive = new DriveInfo(Path.GetPathRoot(path)!);
                var availableGb = drive.AvailableFreeSpace / 1_073_741_824d;
                run.Status = availableGb >= automation.MinimumFreeGb ? "Completed" : "Failed";
                run.Result = $"{drive.Name}: {availableGb:F2} GB free (minimum {automation.MinimumFreeGb:F2} GB)";
            }
            else if (automation.Kind == "RepositoriesReport")
            {
                var repositories = settings.Repositories.Where(item => item.IsActive).ToArray();
                run.ProgressTotal = repositories.Length;
                for (var i = 0; i < repositories.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var repository = repositories[i];
                    var report = new AutomationRepositoryReport { Name = repository.Name, Path = repository.Path };
                    run.ProgressCompleted = i;
                    run.ProgressMessage = string.IsNullOrWhiteSpace(repository.Name) ? repository.Path : repository.Name;
                    ProgressChanged?.Invoke(new AutomationProgress(automation.Id, run.Id, i, repositories.Length, run.ProgressMessage, true));
                    try
                    {
                        var snapshot = await git.GetRepositorySnapshotAsync(repository.Path, fetch: false, cancellationToken: cancellationToken);
                        if (!snapshot.IsValid) throw new InvalidOperationException(snapshot.Error ?? "Git status unavailable.");
                        var head = await git.GetHeadCommitAsync(repository.Path);
                        var files = await git.GetFileChangesAsync(repository.Path);
                        report.Branch = snapshot.Branch ?? string.Empty;
                        report.Head = head ?? string.Empty;
                        report.Changed = snapshot.ChangedFiles;
                        report.Staged = snapshot.StagedFiles;
                        report.Unstaged = snapshot.UnstagedFiles;
                        report.Ahead = snapshot.Ahead;
                        report.Behind = snapshot.Behind;
                        report.Conflicts = snapshot.Conflicts.Count;
                        report.ChangedFiles = files.Take(20).Select(file => $"{file.Status} {file.Path}").ToList();
                        report.RecentCommits = snapshot.Commits.Take(5).Select(commit => new AutomationReportCommit
                        { Hash = commit.ShortHash, Subject = commit.Subject, Author = commit.Author, Date = commit.Date }).ToList();
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    { report.Error = exception.Message; }
                    run.RepositoryReports.Add(report);
                    run.ProgressCompleted = i + 1;
                    ProgressChanged?.Invoke(new AutomationProgress(automation.Id, run.Id, i + 1, repositories.Length, run.ProgressMessage, true));
                }
                run.Status = "Completed";
                run.Status = run.RepositoryReports.Any(item => !string.IsNullOrWhiteSpace(item.Error)) ? "Failed" : "Completed";
                run.ProgressMessage = string.Empty;
                run.Result = repositories.Length == 0 ? "No active repositories." : string.Empty;
            }
            else if (automation.Kind == "Routine")
                await RunRoutineAsync(automation, run, settings, cancellationToken);
            else if (automation.Kind == "FolderWatch")
            {
                if (automation.FolderAction == "Organize" && automation.Policy == "AskBeforeRun")
                {
                    run.Status = "Awaiting approval";
                    run.Result = "Folder changes detected. Approve organization before any files are moved.";
                    run.Approval = await PrepareFolderApprovalAsync(automation.FolderPath, cancellationToken);
                    run.PendingPaths = run.Approval.Moves.Select(move => $"{move.Source} → {move.Destination}").ToList();
                }
                else if (automation.FolderAction == "Report" || automation.Policy == "ReportOnly")
                {
                    run.Status = "Completed";
                    run.Result = await DescribeFolderAsync(automation.FolderPath, cancellationToken);
                }
                else if (automation.Policy == "Automatic")
                {
                    var moved = await OrganizeFolderAsync(automation.FolderPath, cancellationToken);
                    run.Status = "Completed";
                    run.Result = moved.Count == 0 ? "No files needed organization." :
                        "Moved files into extension-named folders:" + Environment.NewLine + string.Join(Environment.NewLine, moved);
                }
            }
            else throw new InvalidOperationException("Unsupported automation type.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            run.Status = "Canceled";
            run.Result = "Automation was canceled.";
        }
        catch (Exception exception)
        {
            run.Status = "Failed";
            run.Result = exception.Message;
            logger.LogWarning(exception, "Global automation {AutomationId} failed.", id);
        }

        settings = await settingsService.LoadAsync();
        automation = settings.GlobalAutomations.FirstOrDefault(item => item.Id == id);
        if (automation is not null)
        {
            var existing = automation.Runs.FirstOrDefault(item => item.Id == run.Id);
            if (existing is not null)
            {
                existing.Status = run.Status;
                existing.Result = run.Result;
                existing.PendingPaths = run.PendingPaths;
                existing.Approval = run.Approval;
                existing.ProgressCompleted = run.ProgressCompleted;
                existing.ProgressTotal = run.ProgressTotal;
                existing.ProgressMessage = run.ProgressMessage;
                existing.RepositoryReports = run.RepositoryReports;
                await settingsService.SaveAsync(settings);
            }
        }
        AutomationsChanged?.Invoke();
        if (automation?.Kind == "RepositoriesReport")
            ProgressChanged?.Invoke(new AutomationProgress(automation.Id, run.Id, run.ProgressCompleted, run.ProgressTotal, string.Empty, false));
        if (!manual && (automation?.Kind is "Checklist" or "Reminder") && run.Status == "Completed")
            ChecklistDue?.Invoke(automation.Id);
        if (!manual && (automation?.Kind is "WebsiteCheck" or "DiskCheck") && run.Status == "Failed")
            AutomationWarning?.Invoke(automation.Name);
    }

    private async Task RunRoutineAsync(GlobalAutomation automation, GlobalAutomationRun run, LauncherSettings settings,
        CancellationToken cancellationToken, bool approved = false)
    {
        if (automation.Policy == "AskBeforeRun" && !approved)
        {
            run.Status = "Awaiting approval";
            run.Approval = new GlobalAutomationApproval
            {
                Action = "Routine", Command = automation.Command, RoutineType = automation.RoutineType,
                BuiltInAction = automation.BuiltInAction, RepositoryId = automation.RepositoryId,
                WorkingDirectory = string.IsNullOrWhiteSpace(automation.WorkingDirectory)
                    ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                    : Path.GetFullPath(automation.WorkingDirectory)
            };
            if (automation.RoutineType == "BuiltIn")
            {
                var repository = settings.Repositories.FirstOrDefault(item => item.Id == automation.RepositoryId)
                    ?? throw new InvalidOperationException("Select a configured repository for this routine.");
                run.Approval.WorkingDirectory = Path.GetFullPath(repository.Path);
            }
            run.Result = automation.RoutineType == "Command"
                ? $"{run.Approval.WorkingDirectory}{Environment.NewLine}{run.Approval.Command}"
                : $"{automation.BuiltInAction}{Environment.NewLine}{automation.Command}";
            return;
        }
        if (automation.RoutineType == "BuiltIn")
        {
            if (automation.BuiltInAction == "RepositoryReport")
            {
                var repository = settings.Repositories.FirstOrDefault(item => item.Id == automation.RepositoryId)
                    ?? throw new InvalidOperationException("Select a configured repository for this routine.");
                var (context, count) = await repositoryAnalysis.ReadRepositoryContextAsync(repository.Path,
                    cancellationToken: cancellationToken,
                    maxCharacters: Math.Clamp(settings.AiMaxInputTokens, 256, 200000) * 4 - Math.Min(4000, automation.Command.Length) - 1200);
                if (count == 0) throw new InvalidOperationException("No readable source files were found in the selected repository.");
                var result = await ai.GenerateLocalRepositoryTaskAsync(settings,
                    $"Perform this scheduled read-only repository automation: {automation.Command}\n\nRepository context:\n{context}", cancellationToken);
                if (!result.Success) throw new InvalidOperationException(result.Error);
                run.Status = "Completed";
                run.Result = result.Title;
                return;
            }
            throw new InvalidOperationException("Select a supported built-in action.");
        }

        if (automation.Policy != "Automatic" && !approved)
        {
            run.Status = "Awaiting approval";
            run.Result = "Command is ready. Approve it from the automation run before it starts.";
            return;
        }

        var workingDirectory = string.IsNullOrWhiteSpace(automation.WorkingDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(automation.WorkingDirectory);
        if (!Directory.Exists(workingDirectory)) throw new DirectoryNotFoundException("The routine working directory does not exist.");
        var shell = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        var start = new ProcessStartInfo(shell) { WorkingDirectory = workingDirectory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        var command = automation.Command.Trim();
        if (OperatingSystem.IsWindows()) { start.ArgumentList.Add("/c"); start.ArgumentList.Add(command); }
        else if (command.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) && File.Exists(command))
        {
            start.FileName = "/bin/sh";
            start.ArgumentList.Add(Path.GetFullPath(command));
        }
        else { start.ArgumentList.Add("-lc"); start.ArgumentList.Add(command); }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the configured routine.");
        using var registration = cancellationToken.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch { } });
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await stdout;
        var error = await stderr;
        run.Status = process.ExitCode == 0 ? "Completed" : "Failed";
        run.Result = $"Exit code: {process.ExitCode}{Environment.NewLine}{output}{(string.IsNullOrWhiteSpace(error) ? string.Empty : Environment.NewLine + error)}".Trim();
    }

    public async Task ApproveRunAsync(Guid automationId, Guid runId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var settings = await settingsService.LoadAsync();
            var automation = settings.GlobalAutomations.FirstOrDefault(item => item.Id == automationId);
            var run = automation?.Runs.FirstOrDefault(item => item.Id == runId);
            if (automation is null || run?.Status != "Awaiting approval") return;
            var approval = run.Approval;
            if (approval is null) throw new InvalidOperationException("This older approval has no saved action. Run the automation again.");
            if (approval.Action is not ("Organize" or "Routine"))
                throw new InvalidOperationException("This approval contains an unsupported action.");
            if (approval.Action == "Routine" && approval.RoutineType is not ("Command" or "BuiltIn"))
                throw new InvalidOperationException("This approval contains an unsupported routine.");
            run.Status = "Running";
            await settingsService.SaveAsync(settings);
            AutomationsChanged?.Invoke();
            if (approval.Action == "Organize")
            {
                var moved = await ExecuteApprovedMovesAsync(approval, cancellationToken);
                run.Status = "Completed";
                run.Result = moved.Count == 0 ? "No files needed organization." :
                    "Moved files into extension-named folders:" + Environment.NewLine + string.Join(Environment.NewLine, moved);
            }
            else if (approval.Action == "Routine")
            {
                if (approval.RoutineType == "BuiltIn")
                {
                    var selected = settings.Repositories.FirstOrDefault(item => item.Id == approval.RepositoryId);
                    if (selected is null || !string.Equals(Path.GetFullPath(selected.Path), approval.WorkingDirectory,
                            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        throw new InvalidOperationException("The approved repository changed. Create a new run.");
                }
                var approvedAutomation = new GlobalAutomation
                {
                    Kind = "Routine", Policy = "AskBeforeRun", RoutineType = approval.RoutineType,
                    Command = approval.Command, WorkingDirectory = approval.WorkingDirectory,
                    BuiltInAction = approval.BuiltInAction, RepositoryId = approval.RepositoryId
                };
                await RunRoutineAsync(approvedAutomation, run, settings, cancellationToken, approved: true);
            }
            else
            {
                run.Status = "Completed";
                run.Result += Environment.NewLine + "Approved; no write operation was required.";
            }
            await settingsService.SaveAsync(settings);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var settings = await settingsService.LoadAsync();
            var run = settings.GlobalAutomations.FirstOrDefault(item => item.Id == automationId)?.Runs.FirstOrDefault(item => item.Id == runId);
            if (run is not null && run.Status == "Running")
            {
                run.Status = "Failed";
                run.Result = exception.Message;
                await settingsService.SaveAsync(settings);
                AutomationsChanged?.Invoke();
            }
            throw;
        }
        finally { _gate.Release(); }
        AutomationsChanged?.Invoke();
    }

    private async Task<string> DescribeFolderAsync(string folderPath, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folderPath)) throw new DirectoryNotFoundException("The watched folder does not exist.");
        var paths = await GetFolderPathsAsync(folderPath, cancellationToken);
        return paths.Count == 0 ? "No files found in the watched folder." :
            "Files currently in the watched folder:" + Environment.NewLine + string.Join(Environment.NewLine, paths.Take(100));
    }

    private static async Task<GlobalAutomationApproval> PrepareFolderApprovalAsync(string folderPath, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(folderPath);
        var approval = new GlobalAutomationApproval { Action = "Organize", WorkingDirectory = root };
        foreach (var source in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly).OrderBy(path => path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(source);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var extension = Path.GetExtension(source).TrimStart('.');
            var folder = string.IsNullOrWhiteSpace(extension) ? "No extension" : extension.ToUpperInvariant();
            var destination = Path.Combine(root, folder, info.Name);
            if (File.Exists(destination) || Directory.Exists(destination))
                destination = Path.Combine(root, folder, $"{Path.GetFileNameWithoutExtension(source)}-{Guid.NewGuid():N}{info.Extension}");
            await using var stream = File.OpenRead(source);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            approval.Moves.Add(new GlobalAutomationMove { Source = source, Destination = destination, Length = info.Length, LastWriteUtcTicks = info.LastWriteTimeUtc.Ticks, ContentHash = hash });
        }
        return approval;
    }

    private static async Task<List<string>> ExecuteApprovedMovesAsync(GlobalAutomationApproval approval, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(approval.WorkingDirectory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var move in approval.Moves)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = Path.GetFullPath(move.Source);
            var destination = Path.GetFullPath(move.Destination);
            var parent = Path.GetDirectoryName(destination);
            if (!string.Equals(Path.GetDirectoryName(source), root, comparison) || parent is null ||
                !string.Equals(Path.GetDirectoryName(parent), root, comparison) ||
                (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) ||
                File.Exists(destination) || Directory.Exists(destination))
                throw new InvalidOperationException("The approved file plan is no longer safe. Create a new run.");
            var info = new FileInfo(source);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length != move.Length || info.LastWriteTimeUtc.Ticks != move.LastWriteUtcTicks)
                throw new InvalidOperationException("An approved file changed. Create a new run.");
            await using var stream = File.OpenRead(source);
            if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)), move.ContentHash, StringComparison.Ordinal))
                throw new InvalidOperationException("An approved file changed. Create a new run.");
        }
        var moved = new List<string>();
        foreach (var move in approval.Moves)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(move.Destination)!);
            File.Move(move.Source, move.Destination, overwrite: false);
            moved.Add($"{move.Source} → {move.Destination}");
        }
        return moved;
    }

    private static async Task<List<string>> OrganizeFolderAsync(string folderPath, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(folderPath);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The watched folder does not exist.");
        var moved = new List<string>();
        var files = await GetFolderPathsAsync(root, cancellationToken);
        foreach (var relative in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = Path.GetFullPath(Path.Combine(root, relative));
            if (!source.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
            var parent = Path.GetDirectoryName(source);
            if (parent is null || !string.Equals(parent, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
            var extension = Path.GetExtension(source).TrimStart('.');
            var folderName = string.IsNullOrWhiteSpace(extension) ? "No extension" : extension.ToUpperInvariant();
            var targetDirectory = Path.Combine(root, folderName);
            if (string.Equals(parent, targetDirectory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
            Directory.CreateDirectory(targetDirectory);
            var target = Path.Combine(targetDirectory, Path.GetFileName(source));
            if (File.Exists(target)) target = Path.Combine(targetDirectory, $"{Path.GetFileNameWithoutExtension(source)}-{Guid.NewGuid():N}{Path.GetExtension(source)}");
            File.Move(source, target);
            moved.Add($"{relative} → {Path.GetRelativePath(root, target).Replace('\\', '/')}");
        }
        return moved;
    }

    private static Task<List<string>> GetFolderPathsAsync(string folderPath, CancellationToken cancellationToken) => Task.Run(() =>
    {
        var root = Path.GetFullPath(folderPath);
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is ".git" or "bin" or "obj" or "node_modules"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).Take(1000).ToList();
    }, cancellationToken);

    private async Task<string> GetFolderFingerprintAsync(string folderPath, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(folderPath);
        var values = await Task.Run(() => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is ".git" or "bin" or "obj" or "node_modules"))
            .Select(path =>
            {
                var info = new FileInfo(path);
                return $"{Path.GetRelativePath(root, path)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            })
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase), cancellationToken);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', values))));
    }

    private static void Validate(GlobalAutomation automation)
    {
        if (string.IsNullOrWhiteSpace(automation.Name)) throw new InvalidOperationException("Enter an automation name.");
        if (automation.Kind is not ("Checklist" or "Reminder" or "FolderWatch" or "Routine" or "WebsiteCheck" or "DiskCheck" or "RepositoriesReport")) throw new InvalidOperationException("Choose a supported automation type.");
        if (automation.Kind == "WebsiteCheck" && (!Uri.TryCreate(automation.WebsiteUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")))
            throw new InvalidOperationException("Enter a valid HTTP or HTTPS URL.");
        if (automation.Kind == "DiskCheck" && (!Path.IsPathFullyQualified(automation.DiskPath) || automation.MinimumFreeGb < 0 || double.IsNaN(automation.MinimumFreeGb) || double.IsInfinity(automation.MinimumFreeGb)))
            throw new InvalidOperationException("Enter an absolute disk path and a valid minimum free space.");
        if (automation.Kind == "Reminder" && string.IsNullOrWhiteSpace(automation.Message)) throw new InvalidOperationException("Enter a reminder message.");
        if (automation.Policy is not ("ReportOnly" or "AskBeforeRun" or "Automatic")) throw new InvalidOperationException("Choose a supported execution policy.");
        if (automation.Kind == "FolderWatch" && string.IsNullOrWhiteSpace(automation.FolderPath)) throw new InvalidOperationException("Choose a folder to watch.");
        if (automation.Kind == "Routine" && automation.RoutineType == "Command" && string.IsNullOrWhiteSpace(automation.Command)) throw new InvalidOperationException("Enter a routine command or script path.");
        if (automation.Kind == "Routine" && automation.RoutineType == "BuiltIn" && string.IsNullOrWhiteSpace(automation.Command)) throw new InvalidOperationException("Enter instructions for the built-in automation.");
        if (IsScheduledKind(automation.Kind) && !AutomationSchedule.IsSupported(automation.Schedule))
            throw new InvalidOperationException("Choose a supported schedule.");
        if (automation.Schedule == "Interval" && (automation.IntervalMinutes < 1 || automation.IntervalMinutes > 10080))
            throw new InvalidOperationException("Interval must be between 1 and 10080 minutes.");
        if (IsScheduledKind(automation.Kind) && automation.ScheduledAt <= DateTimeOffset.Now)
            throw new InvalidOperationException("Choose a future first run time.");
        if (automation.Kind == "FolderWatch" && !Path.IsPathFullyQualified(automation.FolderPath))
            throw new InvalidOperationException("Choose an absolute local folder path.");
        if (automation.Kind == "FolderWatch" && automation.FolderAction == "Organize" && automation.Policy == "ReportOnly")
            throw new InvalidOperationException("Choose approval or automatic execution to organize files.");
        if (automation.Kind == "Routine" && automation.RoutineType == "Command" && automation.Policy == "ReportOnly") throw new InvalidOperationException("A command routine requires approval or automatic execution.");
    }

    private static bool IsScheduledKind(string kind) => kind is "Checklist" or "Reminder" or "Routine" or "WebsiteCheck" or "DiskCheck" or "RepositoriesReport";

    private static void TrimRuns(List<GlobalAutomationRun> runs)
    {
        if (runs.Count > 50) runs.RemoveRange(50, runs.Count - 50);
    }
}

public sealed record AutomationProgress(Guid AutomationId, Guid RunId, int Completed, int Total, string CurrentRepository, bool IsRunning);
