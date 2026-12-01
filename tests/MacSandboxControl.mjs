import assert from "node:assert/strict";
import { Readable, Writable } from "node:stream";
import { validateCommand, readCommands, frameEvent, createSessionController, runSessionControl } from "../Resources/Raw/mac-sandbox/session-control.mjs";

for (const invalid of [{ id: 0, operation: "stop" }, { id: 1, operation: "shell" },
  { id: 1, operation: "prompt", text: "" }, { id: 1, operation: "prompt", text: "x".repeat(32001) },
  { id: 1, operation: "stop", endpoint: "https://example.com" }]) assert.throws(() => validateCommand(invalid));
const commands = [{ id: 1, operation: "prompt", text: "fixture" }, { id: 2, operation: "stop" }];
const frames = Buffer.concat(commands.map(frameEvent));
const decoded = [];
for await (const command of readCommands(Readable.from([...frames].map(byte => Buffer.from([byte]))))) decoded.push(command);
assert.deepEqual(decoded, commands);
for (const invalid of [frames.subarray(0, frames.length - 1), Buffer.from([0, 0, 0, 0]), Buffer.from([1, 0, 1, 0])]) {
  await assert.rejects(async () => { for await (const _ of readCommands(Readable.from([invalid]))) {} });
}

let release, entered;
const ready = new Promise(resolve => { entered = resolve; });
let closeCount = 0, interrupted = 0;
const events = [];
const host = { sessions: {
  async prompt() { entered(); await new Promise(resolve => { release = resolve; }); },
  async wait() {},
  async interrupt() { interrupted++; release?.(); },
  async context() { return [{ type: "assistant", time: { completed: 1 }, content: [{ type: "text", text: "fixture reply" }] }]; },
} };
const controller = createSessionController({ host, sessionID: "fixture", emit: event => { events.push(event); }, close: async () => { closeCount++; } });
await controller.start();
await controller.command({ id: 1, operation: "prompt", text: "synthetic prompt" });
await ready;
assert.equal(controller.state, "busy");
await assert.rejects(() => controller.command({ id: 2, operation: "prompt", text: "overlap" }));
await controller.command({ id: 3, operation: "interrupt" });
assert.equal(controller.state, "ready");
assert.equal(interrupted, 1);
await assert.rejects(() => controller.command({ id: 3, operation: "interrupt" }));
await controller.command({ id: 4, operation: "stop" });
await controller.disconnect();
assert.equal(closeCount, 1);
assert.equal(controller.state, "stopped");
assert.equal(events.at(-1).event, "sdk-closed");
assert.ok(!events.some(event => event.event === "text"));

let closed = false;
const out = [];
const output = new Writable({ write(chunk, _, callback) { out.push(chunk); callback(); } });
await runSessionControl({ host, sessionID: "fixture", input: Readable.from([frameEvent({ id: 1, operation: "stop" })]), output,
  close: async () => { closed = true; } });
assert.ok(closed);
assert.equal(Buffer.concat(out).readUInt32LE(), Buffer.byteLength('{"event":"ready"}'));

let cleanupRelease, stopEntered;
const joined = new Promise(resolve => { stopEntered = resolve; });
const slow = createSessionController({ host: { sessions: { ...host.sessions,
  async prompt() { await new Promise(resolve => { cleanupRelease = resolve; }); },
  async interrupt() { stopEntered(); },
} }, sessionID: "fixture", emit() {}, close: async () => { closed = true; } });
closed = false;
await slow.start();
await slow.command({ id: 1, operation: "prompt", text: "slow" });
const stopping = slow.command({ id: 2, operation: "stop" });
await joined;
assert.equal(closed, false);
cleanupRelease();
await stopping;
assert.equal(closed, true);
const failedEvents = [];
let failedIdle;
const failedDone = new Promise(resolve => { failedIdle = resolve; });
const broken = createSessionController({ host: { sessions: { ...host.sessions, async prompt() { throw new Error("untrusted provider error"); } } },
  sessionID: "fixture", close: async () => {}, emit(event) {
    failedEvents.push(event);
    if (event.event === "failed-state") failedIdle();
  } });
await broken.start();
await broken.command({ id: 1, operation: "prompt", text: "fail" });
await failedDone;
assert.equal(broken.state, "failed");
await assert.rejects(() => broken.command({ id: 2, operation: "prompt", text: "retry without stop" }));
assert.ok(!JSON.stringify(failedEvents).includes("untrusted provider error"));
await broken.command({ id: 3, operation: "stop" });

const lost = createSessionController({ host, sessionID: "fixture", close: async () => {}, emit() { throw new Error("event channel broken"); } });
await assert.rejects(() => lost.start());
await assert.rejects(() => lost.disconnect());
assert.notEqual(lost.state, "stopped");
console.log("PASS: bounded fragmented control frames, prompt/interrupt/stop ordering, replay/overlap refusal, EOF cleanup and writer-join before close");
