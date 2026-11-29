// Optional host-only compatibility smoke test using isolated, pinned SDK
// dependencies. Does not start the VM, contact a provider or use credentials.
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";
import { brokerFetch } from "../Resources/Raw/mac-sandbox/provider-transport.mjs";
import { createSessionController } from "../Resources/Raw/mac-sandbox/session-control.mjs";

const dependencies = process.env.CODEBADGER_SDK_TEST_MODULES;
const parent = process.env.CODEBADGER_TEST_TEMP;
if (!dependencies || !parent || !path.isAbsolute(dependencies) || !path.isAbsolute(parent))
  throw new Error("Set CODEBADGER_SDK_TEST_MODULES and CODEBADGER_TEST_TEMP to isolated absolute test directories.");
const packageFile = path.join(dependencies, "@opencode/sdk/package.json");
assert.equal(JSON.parse(fs.readFileSync(packageFile, "utf8")).version, "2.4.2");
const root = fs.mkdtempSync(path.join(parent, "mac-sdk-synthetic-"));
for (const key of ["HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME"]) process.env[key] = root;
const configFile = path.join(root, "opencode.json");
fs.writeFileSync(configFile, JSON.stringify({
  "$schema": "https://opencode.ai/config.json", model: "codebadger/fixture-model", snapshots: false,
  providers: { codebadger: {
    name: "Synthetic fixture", package: "@opencode/ai/providers/openai-compatible",
    settings: { baseURL: "https://codebadger.invalid/v1", apiKey: "not-a-provider-key" },
    models: { "fixture-model": { name: "fixture-model", limit: { context: 32000, output: 4096 } } },
  } },
  policies: [ { action: "provider.use", resource: "*", effect: "deny" }, { action: "provider.use", resource: "codebadger", effect: "allow" } ],
}), { mode: 0o600 });
let requests = 0;
const transport = {
  async complete(body) {
    assert.equal(body.model, "fixture-model");
    assert.ok(Array.isArray(body.messages));
    requests++;
    return {
      id: "fixture", object: "chat.completion", created: 1, model: "fixture-model",
      choices: [{ index: 0, message: { role: "assistant", content: "synthetic SDK reply" }, finish_reason: "stop" }],
      usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 },
    };
  },
};
const { OpenCode } = await import(pathToFileURL(path.join(dependencies, "@opencode/sdk/dist/index.js")));
const host = await OpenCode.create({
  config: { directory: root, project: false, claude: false, file: configFile },
  models: { fetch: false }, fs: { filewatcher: false, fff: false },
  fetch: brokerFetch(transport), log: { level: "error", emit: () => {} },
});
try {
  assert.deepEqual((await host.server.info()).urls, []);
  const session = await host.sessions.create({ location: { directory: root } });
  const generated = await host.sessions.generate({ sessionID: session.id, prompt: "Return the synthetic reply" });
  assert.equal(generated.text, "synthetic SDK reply");
  assert.equal(requests, 1);
  const events = [];
  let idle;
  const done = new Promise(resolve => { idle = resolve; });
  const controller = createSessionController({ host, sessionID: session.id, close: () => host.close(), emit(event) {
    events.push(event);
    if (event.event === "idle" || event.event === "failed-state") idle();
  } });
  await controller.start();
  await controller.command({ id: 1, operation: "prompt", text: "Return the synthetic reply through the agent loop" });
  await Promise.race([done, new Promise((_, reject) => { const timer = setTimeout(() => reject(new Error("Control turn timeout")), 30000); timer.unref(); })]);
  assert.equal(controller.state, "ready");
  assert.ok(events.some(event => event.event === "text" && event.text.includes("synthetic SDK reply")), JSON.stringify(events));
  await controller.command({ id: 2, operation: "stop" });
  assert.equal(events.at(-1).event, "sdk-closed");
  console.log("PASS: pinned SDK creates embedded host without HTTP listener and generates through Mac broker fetch; synthetic callback only");
} finally { await host.close(); }
