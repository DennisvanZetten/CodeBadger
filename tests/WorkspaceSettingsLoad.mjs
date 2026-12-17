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
