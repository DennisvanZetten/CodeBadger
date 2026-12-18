import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

const source = await readFile(new URL("../wwwroot/repository-sql-ai-composer.js", import.meta.url), "utf8");
const { attach, detach } = await import(`data:text/javascript;base64,${Buffer.from(source).toString("base64")}`);
const listeners = new Map();
const input = {
    value: "Mijn vraag", readOnly: false, style: {}, scrollHeight: 60,
    addEventListener: (name, handler) => listeners.set(name, handler),
    removeEventListener: name => listeners.delete(name)
};
globalThis.document = { activeElement: input };
const calls = [];
attach(input, { invokeMethodAsync: async (...args) => calls.push(args) });
const key = (options = {}) => ({ key: "Enter", preventDefault() { this.prevented = true; }, stopPropagation() {}, ...options });
const enter = key();
await listeners.get("keydown")(enter);
assert.equal(enter.prevented, true);
assert.deepEqual(calls, [["SubmitComposerAsync", "Mijn vraag"]]);
for (const options of [{ shiftKey: true }, { isComposing: true }, { keyCode: 229 }, { key: "a" }]) {
    const event = key(options);
    await listeners.get("keydown")(event);
    assert.equal(event.prevented, undefined);
}
for (const options of [{ ctrlKey: true }, { altKey: true }, { metaKey: true }])
    await listeners.get("keydown")(key(options));
input.readOnly = true;
await listeners.get("keydown")(key());
input.readOnly = false;
input.value = "  ";
await listeners.get("keydown")(key());
input.value = "Vraag";
await listeners.get("keydown")(key({ repeat: true }));
document.activeElement = null;
await listeners.get("keydown")(key());
assert.equal(calls.length, 4);
assert.equal(input.style.height, "60px");
document.activeElement = input;
const suggestions = ["/help", "/databases", "/model"].map(command => ({
    dataset: { sqlAiCommand: command }, selected: "false",
    getAttribute() { return this.selected; },
    setAttribute(name, value) { this.selected = value; }
}));
input.closest = () => ({ querySelectorAll: () => suggestions });
input.value = "/";
await listeners.get("keydown")(key({ key: "ArrowDown" }));
await listeners.get("keydown")(key({ key: "ArrowDown" }));
await listeners.get("keydown")(key());
assert.deepEqual(calls.at(-1), ["SubmitComposerAsync", "/databases"]);
input.value = "/model";
await listeners.get("keydown")(key());
assert.deepEqual(calls.at(-1), ["SubmitComposerAsync", "/model"]);
detach(input);
assert.equal(listeners.size, 0);
console.log("SQL AI composer tests passed.");
