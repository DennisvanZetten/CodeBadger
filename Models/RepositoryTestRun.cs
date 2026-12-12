using CodeBadger.Services;

namespace CodeBadger.Models;

public sealed record RepositoryTestRun(string Name, DotNetTestRunResult Result, bool IsRunning = false);
