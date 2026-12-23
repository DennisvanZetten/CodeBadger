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
    ILogger<GlobalAutomationService> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _started;

    public event Action? AutomationsChanged;
    public event Action<Guid>? ChecklistDue;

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
        if (enabled && (automation.Kind is "Checklist" or "Reminder" or "Routine") && automation.NextRunAt is null)
            automation.NextRunAt = automation.ScheduledAt > DateTimeOffset.Now ? automation.ScheduledAt :
                AutomationSchedule.NextAfter(automation.Schedule, automation.ScheduledAt, automation.IntervalMinutes, DateTimeOffset.Now) ?? DateTimeOffset.Now.AddMinutes(1);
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
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await CheckFolderTriggersAsync(cancellationToken);
                if (!await _gate.WaitAsync(0, cancellationToken)) continue;
                try
                {
                    var settings = await settingsService.LoadAsync();
                    var due = settings.GlobalAutomations.Where(item => item.Enabled &&
                        (item.Kind is "Checklist" or "Reminder" or "Routine") && AutomationSchedule.IsSupported(item.Schedule) &&
                        item.NextRunAt is { } next && next <= DateTimeOffset.Now).Select(item => item.Id).ToArray();
                    foreach (var id in due) await RunOneAsync(id, manual: false, cancellationToken);
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { logger.LogError(exception, "Global automation scheduler failed."); }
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
                result.PendingPaths = await GetFolderPathsAsync(automation.FolderPath, cancellationToken);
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

        if (!manual && (automation.Kind is "Checklist" or "Reminder" or "Routine"))
        {
            automation.NextRunAt = AutomationSchedule.NextAfter(automation.Schedule, automation.ScheduledAt, automation.IntervalMinutes, DateTimeOffset.Now);
            if (automation.NextRunAt is null) automation.Enabled = false;
        }

        var run = new GlobalAutomationRun();
        automation.Runs.Insert(0, run);
        TrimRuns(automation.Runs);
        await settingsService.SaveAsync(settings);
        AutomationsChanged?.Invoke();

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
            else if (automation.Kind == "Routine")
                await RunRoutineAsync(automation, run, settings, cancellationToken);
            else if (automation.Kind == "FolderWatch")
            {
                if (automation.FolderAction == "Organize" && automation.Policy == "AskBeforeRun")
                {
                    run.Status = "Awaiting approval";
                    run.Result = "Folder changes detected. Approve organization before any files are moved.";
                    run.PendingPaths = await GetFolderPathsAsync(automation.FolderPath, cancellationToken);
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
                await settingsService.SaveAsync(settings);
            }
        }
        AutomationsChanged?.Invoke();
        if (!manual && (automation?.Kind is "Checklist" or "Reminder") && run.Status == "Completed")
            ChecklistDue?.Invoke(automation.Id);
    }

    private async Task RunRoutineAsync(GlobalAutomation automation, GlobalAutomationRun run, LauncherSettings settings,
        CancellationToken cancellationToken, bool approved = false)
    {
        if (automation.Policy == "AskBeforeRun" && !approved)
        {
            run.Status = "Awaiting approval";
            run.Result = "Routine is ready. Approve it from the automation run before it starts.";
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

        if (automation.Policy != "Automatic")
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
            if (automation.Kind == "FolderWatch" && automation.FolderAction == "Organize")
            {
                var moved = await OrganizeFolderAsync(automation.FolderPath, cancellationToken);
                run.Status = "Completed";
                run.Result = moved.Count == 0 ? "No files needed organization." :
                    "Moved files into extension-named folders:" + Environment.NewLine + string.Join(Environment.NewLine, moved);
            }
            else if (automation.Kind == "Routine")
            {
                await RunRoutineAsync(automation, run, settings, cancellationToken, approved: true);
            }
            else
            {
                run.Status = "Completed";
                run.Result += Environment.NewLine + "Approved; no write operation was required.";
            }
            await settingsService.SaveAsync(settings);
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
        if (automation.Kind is not ("Checklist" or "Reminder" or "FolderWatch" or "Routine")) throw new InvalidOperationException("Choose a supported automation type.");
        if (automation.Kind == "Reminder" && string.IsNullOrWhiteSpace(automation.Message)) throw new InvalidOperationException("Enter a reminder message.");
        if (automation.Policy is not ("ReportOnly" or "AskBeforeRun" or "Automatic")) throw new InvalidOperationException("Choose a supported execution policy.");
        if (automation.Kind == "FolderWatch" && string.IsNullOrWhiteSpace(automation.FolderPath)) throw new InvalidOperationException("Choose a folder to watch.");
        if (automation.Kind == "Routine" && automation.RoutineType == "Command" && string.IsNullOrWhiteSpace(automation.Command)) throw new InvalidOperationException("Enter a routine command or script path.");
        if (automation.Kind == "Routine" && automation.RoutineType == "BuiltIn" && string.IsNullOrWhiteSpace(automation.Command)) throw new InvalidOperationException("Enter instructions for the built-in automation.");
        if ((automation.Kind is "Checklist" or "Reminder" or "Routine") && !AutomationSchedule.IsSupported(automation.Schedule))
            throw new InvalidOperationException("Choose a supported schedule.");
        if (automation.Schedule == "Interval" && (automation.IntervalMinutes < 1 || automation.IntervalMinutes > 10080))
            throw new InvalidOperationException("Interval must be between 1 and 10080 minutes.");
        if ((automation.Kind is "Checklist" or "Reminder" or "Routine") && automation.ScheduledAt <= DateTimeOffset.Now)
            throw new InvalidOperationException("Choose a future first run time.");
        if (automation.Kind == "FolderWatch" && !Path.IsPathFullyQualified(automation.FolderPath))
            throw new InvalidOperationException("Choose an absolute local folder path.");
        if (automation.Kind == "FolderWatch" && automation.FolderAction == "Organize" && automation.Policy == "ReportOnly")
            throw new InvalidOperationException("Choose approval or automatic execution to organize files.");
        if (automation.Kind == "Routine" && automation.RoutineType == "Command" && automation.Policy == "ReportOnly") throw new InvalidOperationException("A command routine requires approval or automatic execution.");
    }

    private static void TrimRuns(List<GlobalAutomationRun> runs)
    {
        if (runs.Count > 50) runs.RemoveRange(50, runs.Count - 50);
    }
}
