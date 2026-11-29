import assert from "node:assert/strict";
import { EventEmitter } from "node:events";
import { brokerFetch, completionResponse, createProviderTransport } from "../Resources/Raw/mac-sandbox/provider-transport.mjs";

let called = 0;
const reply = { id: "fixture", model: "fixture", choices: [{ index: 0, message: { role: "assistant", content: "fixture reply" }, finish_reason: "stop" }] };
const fetch = brokerFetch({ complete: async (body) => { called++; assert.equal(body.model, "fixture"); return reply; } });
const response = await fetch("https://codebadger.invalid/v1/chat/completions", { method: "POST", body: JSON.stringify({ model: "fixture", stream: true }) });
assert.match(await response.text(), /data: \[DONE\]/);
assert.equal(called, 1);
for (const url of ["https://example.com/v1/chat/completions", "http://codebadger.invalid/v1/chat/completions", "https://codebadger.invalid/v1/chat/completions?q=x", "https://codebadger.invalid/other"]) {
  await assert.rejects(() => fetch(url, { method: "POST", body: "{}" }));
}
await assert.rejects(() => fetch("https://codebadger.invalid/v1/chat/completions", { method: "POST", body: "x".repeat(4 * 1024 * 1024 + 1) }));
assert.equal(called, 1);
assert.deepEqual(await completionResponse(reply, false).json(), reply);
assert.throws(() => completionResponse({}, true));
console.log("PASS: Mac-only broker fetch, destination/body bounds and synthetic SSE shape; no network used");

function fixtureSocket(answer, split = false) {
  const socket = new EventEmitter();
  socket.destroy = () => { queueMicrotask(() => socket.emit("close")); };
  socket.end = (frame) => {
    assert.equal(frame.readUInt32LE(), frame.length - 4);
    const request = JSON.parse(frame.subarray(4));
    assert.equal(request.operation, "complete");
    assert.equal(request.body.stream, false);
    queueMicrotask(() => {
      if (split) {
        for (const byte of answer) socket.emit("data", Buffer.from([byte]));
      } else socket.emit("data", answer);
      socket.emit("end");
    });
  };
  queueMicrotask(() => socket.emit("connect"));
  return socket;
}
const bytes = Buffer.from(JSON.stringify({ response: reply }));
const header = Buffer.alloc(4);
header.writeUInt32LE(bytes.length);
const frame = Buffer.concat([header, bytes]);
const good = createProviderTransport(() => fixtureSocket(frame, true));
assert.deepEqual(await good.complete({ model: "fixture", stream: true }), reply);
good.close();
await assert.rejects(() => good.complete({}));
for (const invalid of [Buffer.alloc(0), frame.subarray(0, frame.length - 1), Buffer.concat([frame, Buffer.from("trailing")]), Buffer.from([0, 0, 0, 0])]) {
  const transport = createProviderTransport(() => fixtureSocket(invalid));
  await assert.rejects(() => transport.complete({ model: "fixture" }));
  transport.close();
}
let active;
const waiting = createProviderTransport(() => {
  active = new EventEmitter();
  active.end = () => {};
  active.destroy = () => queueMicrotask(() => active.emit("close"));
  queueMicrotask(() => active.emit("connect"));
  return active;
});
const canceled = new AbortController();
const pending = waiting.complete({ model: "fixture" }, canceled.signal);
await assert.rejects(() => waiting.complete({ model: "fixture" }));
canceled.abort();
await assert.rejects(() => pending);
waiting.close();
console.log("PASS: guest Unix transport fragmentation, truncation/trailing frames, closed state, overlapping requests and cancellation");
