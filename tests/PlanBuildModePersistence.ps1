# Verify Plan & Build keeps the user's selected mode after a planner-only turn.
$ErrorActionPreference = 'Stop'
$source = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..\Components\Shared\RepositoryWorkspace.razor')

$modeReset = [regex]::Match($source, '(?s)if \(forcedRole is null && CodeBadgerOrchestrationModes\.Normalize\(Repository\.CodeBadgerOrchestrationMode\) == CodeBadgerOrchestrationModes\.Full\)\s*\{\s*session\.State\.Mode = "Build";\s*session\.Mode = TerminalMode\.Build;\s*\}')
if (-not $modeReset.Success) {
    throw 'The final mode reset should apply only to Full orchestration.'
}

$planBuildFlow = [regex]::Match($source, '(?s)case CodeBadgerOrchestrationModes\.PlanBuild:.*?case CodeBadgerOrchestrationModes\.Full:')
if (-not $planBuildFlow.Success) { throw 'Plan & Build orchestration flow was not found.' }
$flow = $planBuildFlow.Value
if (-not $flow.Contains('if (requestedMode == TerminalMode.Plan)') -or
    -not $flow.Contains('await RunRoleAsync(session, CodeBadgerRoles.Worker,') -or
    -not $flow.Contains('session.Mode = TerminalMode.Build;')) {
    throw 'Plan-only turns must remain in Plan, while turns that run the Worker switch to Build.'
}

Write-Output 'CodeBadger plan/build mode persistence tests passed.'
