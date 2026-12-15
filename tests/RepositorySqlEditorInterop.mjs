import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

const source = await readFile(new URL("../wwwroot/repository-sql-editor.js", import.meta.url), "utf8");
const { attach, refreshEditor, replaceQuerySelection, detach } = await import(
    `data:text/javascript;base64,${Buffer.from(source).toString("base64")}`);

const layout = { querySelector: () => null };
let renders = 0;
const code = { innerHTML: "", parentElement: {} };
const listeners = new Map();
const input = {
    value: "SELECT 1;", scrollTop: 0, scrollLeft: 0,
    addEventListener: (name, handler) => listeners.set(name, handler),
    removeEventListener: name => listeners.delete(name)
};
const editor = {
    dataset: { engine: "sql" },
    querySelector: selector => {
        if (selector === ".repository-sql-query-input") return input;
        if (selector === ".repository-sql-query-highlight code") { renders++; return code; }
        return null;
    }
};
let editors = [];
const queryArea = {
    querySelector: () => null,
    querySelectorAll: () => editors,
    contains: value => editors.includes(value)
};

// Unrendered ElementReferences are truthy plain objects.
assert.doesNotThrow(() => attach(layout, queryArea, {}, null));
assert.doesNotThrow(() => attach({}, {}, {}, null));
assert.doesNotThrow(() => refreshEditor({}));
assert.doesNotThrow(() => replaceQuerySelection({}, 0, 0, "test"));

editors = [editor];
attach(layout, queryArea, {}, null);
assert.equal(renders, 1);
assert.equal(listeners.size, 3);
assert.match(code.innerHTML, /SELECT/);

// Rebinding removes old listeners and stale references resolve from the DOM.
attach(layout, queryArea, { querySelector() { throw new Error("Stale editor used"); } }, null);
assert.equal(renders, 2);
assert.equal(listeners.size, 3);

editors = [];
attach(layout, queryArea, {}, null);
assert.equal(listeners.size, 0);
detach(layout);
console.log("SQL editor interop regression checks passed.");
