import fs from "node:fs";
import { createProviderTransport, brokerFetch } from "./provider-transport.mjs";
import { runSessionControl } from "./session-control.mjs";

// This runner is not launched by the app yet. The verified guest runtime must
// provide SDK dependencies and a guest vsock-to-Unix agent before enablement.
if (process.platform !== "linux" || process.cwd() !== "/workspace") throw new Error("Runner requires the isolated Linux workspace.");
const icu = process.env.ICU_DATA;
if (!icu || !/^\/usr\/share\/icu\/[0-9]+\.[0-9]+$/.test(icu)) throw new Error("Verified ICU runtime data required.");
const icuData = fs.lstatSync(`${icu}/icudt${process.versions.icu.split(".")[0]}l.dat`);
if (!icuData.isFile() || icuData.isSymbolicLink() || icuData.size < 1024 || icuData.size > 64 * 1024 * 1024)
  throw new Error("ICU data missing or invalid; refusing native normalization.");
if ("e\u0301".normalize("NFC") !== "é") throw new Error("Guest Unicode normalization failed.");
const home = "/codebadger/home";
for (const key of ["HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME"]) process.env[key] = home;
const configPath = "/codebadger/session.json";
const configInfo = fs.lstatSync(configPath);
if (!configInfo.isFile() || configInfo.isSymbolicLink() || configInfo.size > 16384)
  throw new Error("Invalid guest session configuration file.");
const config = fs.readFileSync(configPath);
if (config.length > 16384) throw new Error("Guest session configuration exceeds its bound.");
const settings = JSON.parse(config.toString("utf8"));
if (Object.keys(settings).length !== 1 || typeof settings.model !== "string" || !settings.model || settings.model.length > 256 || /[\x00-\x1f\x7f]/.test(settings.model))
  throw new Error("Invalid host-selected guest model.");
fs.mkdirSync(home, { recursive: true, mode: 0o700 });
const configFile = `${home}/opencode.json`;
fs.writeFileSync(configFile, JSON.stringify({
  "$schema": "https://opencode.ai/config.json", model: `codebadger/${settings.model}`, snapshots: false,
  providers: { codebadger: {
    name: "CodeBadger Mac sandbox", package: "@opencode/ai/providers/openai-compatible",
    settings: { baseURL: "https://codebadger.invalid/v1", apiKey: "not-a-provider-key" },
    models: { [settings.model]: { name: settings.model, limit: { context: 32000, output: 4096 } } },
  } },
  policies: [
    { action: "provider.use", resource: "*", effect: "deny" },
    { action: "provider.use", resource: "codebadger", effect: "allow" },
    { action: "mcp.use", resource: "*", effect: "deny" },
  ],
}), { mode: 0o600 });
const transport = createProviderTransport();
const { OpenCode } = await import("@opencode/sdk");
const host = await OpenCode.create({
  config: { directory: home, project: false, claude: false, file: configFile },
  models: { fetch: false }, fs: { filewatcher: false, fff: false }, fetch: brokerFetch(transport),
  log: { level: "error", emit: () => {} },
});
let sdkClosed = false;
const close = async () => {
  if (!sdkClosed) { sdkClosed = true; transport.close(); await host.close(); }
};
try {
  if ((await host.server.info()).urls.length !== 0) throw new Error("Embedded SDK opened an unexpected listener.");
  const session = await host.sessions.create({ location: { directory: "/workspace" } });
  await host.sessions.update({ sessionID: session.id, permissions: [
    { action: "shell", resource: "*", effect: "deny" },
    { action: "edit", resource: "*", effect: "allow" },
  ] });
  // Only inherited guest control pipes, never a TCP listener or SDK API route.
  // Host VM session launch/UI remains disabled until the lifecycle agent and
  // verified runtime distribution are connected and tested end to end.
  await runSessionControl({ host, sessionID: session.id, input: process.stdin, output: process.stdout,
    close });
} finally { await close(); }
