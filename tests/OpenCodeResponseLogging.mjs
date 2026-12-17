import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

const source = await readFile(new URL("../Services/OpenCodeActivityService.cs", import.meta.url), "utf8");
const request = source.slice(source.indexOf("private async Task<JsonDocument?> RequestAsync("),
    source.indexOf("private static string ExtractPromptExcerpt"));
assert(!request.includes("response body:"), "Background polling must not repeatedly log full conversation payloads");
assert(!request.includes("responseExcerpt"), "Avoid allocating payload excerpts for every poll");
assert(request.includes("Response content omitted."), "Keep bounded response metadata for diagnostics");
assert(request.includes("return JsonDocument.Parse"), "Response parsing must remain unchanged");
assert(source.includes("TerminalTiming"), "Keep request diagnostics intact");
console.log("OpenCode response logging checks passed.");
