import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

const source = await readFile(new URL("../Components/Shared/RepositoryWorkspace.razor", import.meta.url), "utf8");
const parameters = source.slice(source.indexOf("protected override async Task OnParametersSetAsync()"),
    source.indexOf("private void SynchronizeGroupGitMode()"));
assert(parameters.includes("if (!_workspaceSettingsLoaded)"), "Parent updates must not reload initialized settings");
assert(parameters.includes("_initialWorkspaceSettings ??= SettingsService.LoadAsync();"),
    "Reentrant initialization must share one pending settings load");
assert(parameters.includes("_settings = await _initialWorkspaceSettings;"));
assert(!parameters.includes("_settings = await SettingsService.LoadAsync();"));
const saved = source.slice(source.indexOf("private void HandleSettingsSaved()"),
    source.indexOf("private async Task PrepareSqlShareWithAgentAsync"));
assert(saved.includes("_settings = await SettingsService.LoadAsync();"),
    "Explicit settings saves must still refresh workspace preferences");
assert(source.includes('@bind="session.Input" @bind:event="oninput"'), "Input binding must remain unchanged");
console.log("Workspace settings initialization checks passed.");
assert(source.includes("return _terminalStateLoad;"), "Reentrant terminal initialization must share its pending task");
assert(source.includes("_terminalStateLoadOwnerId == ownerId"), "A changed terminal owner needs a new load");
assert(source.includes("!_terminalStateLoad.IsFaulted && !_terminalStateLoad.IsCanceled"), "Failed loads must remain retryable");
assert(source.includes("if (_isDisposed || TerminalOwnerId != ownerId) return;"), "Stale loads must not replace the current terminal");
assert(source.includes("var state = await TerminalStateService.LoadAsync(ownerId);"), "Load using the captured owner ID");
console.log("Terminal initialization single-flight checks passed.");
