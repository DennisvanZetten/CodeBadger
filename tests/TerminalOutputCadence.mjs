import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

const source = await readFile(new URL("../Components/Pages/RepositoryTerminal.razor", import.meta.url), "utf8");
const pump = source.slice(source.indexOf("private async Task ForwardPendingOutputAsync()"),
    source.indexOf("public async Task FlushOutputAsync()"));
assert(pump.includes("await Task.Delay(33).ConfigureAwait(false);"), "Output bursts must yield before dispatching UI work");
assert(pump.indexOf("await Task.Delay") < pump.indexOf("_pendingOutput.TryDequeue"), "Delay before draining lets small chunks coalesce");
assert(pump.includes("batch.Length < 65_536"), "Keep individual output batches bounded");
assert(pump.includes("_disposed || _pendingOutput.IsEmpty"), "Disposed terminals must stop their output pump");
assert(pump.includes("batch.Append(chunk)"), "Do not drop output while coalescing");
assert(source.includes("if (!_outputPumpRunning && _pendingOutput.IsEmpty) break;"), "Flush must still wait for queued output");
console.log("Terminal output cadence checks passed.");
