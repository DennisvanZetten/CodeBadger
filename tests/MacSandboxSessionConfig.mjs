import assert from "node:assert/strict";
import { parseSessionConfig } from "../Resources/Raw/mac-sandbox/session-config.mjs";

assert.equal(parseSessionConfig(Buffer.from('{"model":"host-selected-model"}')).model, "host-selected-model");
for (const input of [
  '{}', 'null', '[]', '{"model":""}', '{"model":"  "}', '{"model":"x","apiKey":"never"}',
  '{"model":"first","model":"second"}', '{"model":"x\\n"}', '{ "model": "x" }',
  JSON.stringify({ model: "x".repeat(257) }),
]) assert.throws(() => parseSessionConfig(Buffer.from(input)));
assert.throws(() => parseSessionConfig(Buffer.from([0xff])));
assert.throws(() => parseSessionConfig(Buffer.alloc(16385)));
console.log("PASS: host model bootstrap, no keys/authority/duplicates, canonical JSON, UTF8/size/control-character refusal");
