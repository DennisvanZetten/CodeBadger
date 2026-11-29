import fs from "node:fs";
import { brokerFetch, createProviderTransport } from "./provider-transport.mjs";
import { createSessionController, runSessionControl } from "./session-control.mjs";

// Fixed synthetic Linux runtime diagnostic, not a user session entry point.
if (process.platform !== "linux") throw new Error("SDK runtime smoke test requires Linux.");
const icu = process.env.ICU_DATA;
if (!icu || !icu.startsWith("/usr/share/icu/")) throw new Error("Verified ICU data directory required.");
const data = `${icu}/icudt${process.versions.icu.split(".")[0]}l.dat`;
const info = fs.lstatSync(data);
if (!info.isFile() || info.isSymbolicLink() || info.size < 1024 || info.size > 64 * 1024 * 1024)
  throw new Error("Required ICU runtime data is missing or invalid.");
// This call reproduced the native failure in the incomplete Alpine image.
if ("e\u0301".normalize("NFC") !== "é" || "é".normalize("NFD") !== "e\u0301")
  throw new Error("Unicode normalization failed.");

const home = "/codebadger/smoke-home", workspace = "/workspace";
for (const key of ["HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME"]) process.env[key] = home;
fs.mkdirSync(home, { recursive: true, mode: 0o700 });
fs.mkdirSync(workspace, { recursive: true, mode: 0o700 });
const configFile = `${home}/opencode.json`;
fs.writeFileSync(configFile, JSON.stringify({
  "$schema": "https://opencode.ai/config.json", model: "codebadger/fixture-model", snapshots: false,
  providers: { codebadger: {
    name: "Synthetic guest fixture", package: "@opencode/ai/providers/openai-compatible",
    settings: { baseURL: "https://codebadger.invalid/v1", apiKey: "not-a-provider-key" },
    models: { "fixture-model": { name: "fixture-model", limit: { context: 32000, output: 4096 } } },
  } },
  policies: [{ action: "provider.use", resource: "*", effect: "deny" }, { action: "provider.use", resource: "codebadger", effect: "allow" }],
}), { mode: 0o600 });
let requests = 0;
let editIssued = false;
const external = process.env.CODEBADGER_SDK_PROVIDER_CHECK === "1" ? createProviderTransport() : null;
const editing = process.env.CODEBADGER_SDK_WORKSPACE_CHECK === "1";
if (editing && (fs.readFileSync("/workspace/selected.txt", "utf8") !== "selected original\n" || fs.existsSync("/workspace/unselected.txt")))
  throw new Error("Selected-only workspace fixture failed.");
const { OpenCode } = await import("@opencode/sdk");
const host = await OpenCode.create({
  config: { directory: home, project: false, claude: false, file: configFile },
  models: { fetch: false }, fs: { filewatcher: false, fff: false },
  fetch: brokerFetch({ async complete(body) {
    if (body.model !== "fixture-model" || !Array.isArray(body.messages)) throw new Error("Invalid synthetic request.");
    requests++;
    if (external) return await external.complete(body);
    if (editing && !editIssued && body.tools?.some(tool => tool.function?.name === "edit")) {
      editIssued = true;
      return {
        id: "fixture-edit", object: "chat.completion", created: 1, model: "fixture-model",
        choices: [{ index: 0, message: { role: "assistant", content: null, tool_calls: [{
          id: "fixture-tool", type: "function", function: { name: "edit", arguments: JSON.stringify({
            path: "/workspace/selected.txt", oldString: "selected original", newString: "selected reviewed edit",
          }) },
        }] }, finish_reason: "tool_calls" }], usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 },
      };
    }
    return {
      id: "fixture", object: "chat.completion", created: 1, model: "fixture-model",
      choices: [{ index: 0, message: { role: "assistant", content: "guest synthetic reply" }, finish_reason: "stop" }],
      usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 },
    };
  } }),
  log: { level: "error", emit: () => {} },
});
try {
  if ((await host.server.info()).urls.length !== 0) throw new Error("SDK opened an unexpected listener.");
  const session = await host.sessions.create({ location: { directory: workspace } });
  if (process.env.CODEBADGER_SDK_CONTROL_CHECK === "1") {
    if (editing) await host.sessions.update({ sessionID: session.id, permissions: [
      { action: "shell", resource: "*", effect: "deny" }, { action: "edit", resource: "*", effect: "allow" },
    ] });
    await runSessionControl({ host, sessionID: session.id, input: process.stdin, output: process.stdout,
      close: () => host.close() });
    if (editing && fs.readFileSync("/workspace/selected.txt", "utf8") !== "selected reviewed edit\n")
      throw new Error("Interactive selected-file edit failed.");
  } else if (editing) {
    await host.sessions.update({ sessionID: session.id, permissions: [
      { action: "shell", resource: "*", effect: "deny" }, { action: "edit", resource: "*", effect: "allow" },
    ] });
    let resolveTurn;
    const completed = new Promise(resolve => { resolveTurn = resolve; });
    const controller = createSessionController({ host, sessionID: session.id, close: async () => {}, emit(event) {
      if (event.event === "idle" || event.event === "failed-state") resolveTurn();
    } });
    await controller.start();
    await controller.command({ id: 1, operation: "prompt", text: "Apply the synthetic selected-file edit." });
    await completed;
    if (controller.state !== "ready") throw new Error("Guest control turn failed.");
    await controller.command({ id: 2, operation: "interrupt" });
    await controller.command({ id: 3, operation: "stop" });
    if (controller.state !== "stopped") throw new Error("Guest control stop failed.");
    if ((!external && !editIssued) || fs.readFileSync("/workspace/selected.txt", "utf8") !== "selected reviewed edit\n" || fs.existsSync("/workspace/unselected.txt"))
      throw new Error(`Synthetic SDK tool edit failed (requests=${requests}, issued=${editIssued}).`);
  } else {
    const result = await host.sessions.generate({ sessionID: session.id, prompt: "Return the synthetic fixture reply." });
    if (result.text !== "guest synthetic reply" || requests !== 1) throw new Error("Synthetic guest generation failed.");
  }
} finally { external?.close(); await host.close(); }
if (process.env.CODEBADGER_SDK_CONTROL_CHECK !== "1") console.log("CB_SDK_GENERATION_OK");
