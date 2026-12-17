import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

const source = await readFile(new URL("../Components/Shared/RepositoryWorkspace.razor", import.meta.url), "utf8");
const submit = source.slice(source.indexOf("public async Task SubmitTerminalInputAsync("),
    source.indexOf("private static bool IsGenericTerminalSessionTitle"));
const guard = submit.indexOf("if (session.IsBusy || session.IsSubmitting || session.IsRotatingAgentRole)");
assert(guard >= 0 && guard < submit.indexOf("session.Input = inputText;"),
    "Duplicate callbacks must be rejected before they can restore submitted input");
const handoff = submit.slice(submit.lastIndexOf("session.IsSubmitting = true;"));
assert(handoff.indexOf("await PersistTerminalStateAsync();") < handoff.indexOf("_ = RunPromptAsync("));
assert(handoff.indexOf("_ = RunPromptAsync(") < handoff.indexOf("session.IsSubmitting = false;"),
    "The submit guard must remain held until RunPromptAsync takes ownership");
assert(handoff.includes("finally"), "Errors must release the submission guard");
const run = source.slice(source.indexOf("private async Task RunPromptAsync("));
assert(run.indexOf("session.IsBusy = true;") < run.indexOf("await "),
    "RunPromptAsync must acquire the busy guard before yielding");
assert(source.includes('@bind="session.Input" @bind:event="oninput"'),
    "This fix must not change the existing input binding");
console.log("Terminal submission guard checks passed.");
