import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

class Element {
    constructor(bounds = { left: 0, top: 0, width: 1000, height: 800 }) {
        this.bounds = bounds;
        this.listeners = new Map();
        this.attributes = {};
        this.children = {};
        this.style = {
            values: {},
            setProperty(name, value) { this.values[name] = value; },
            getPropertyValue(name) { return this.values[name] || ""; }
        };
    }
    querySelector(selector) { return this.children[selector] || null; }
    querySelectorAll() { return []; }
    getBoundingClientRect() { return this.bounds; }
    addEventListener(name, fn) { this.listeners.set(name, fn); }
    removeEventListener(name) { this.listeners.delete(name); }
    setAttribute(name, value) { this.attributes[name] = value; }
    setPointerCapture() { this.captured = true; }
    fire(name, event) { this.listeners.get(name)?.({ preventDefault() {}, ...event }); }
}

globalThis.window = new Element();
globalThis.document = { documentElement: { dataset: { platform: "macos" } },
    body: { classList: { add() {}, remove() {} } } };
globalThis.ResizeObserver = class { observe() {} disconnect() {} };
const source = await readFile(new URL("../../wwwroot/repository-sql-editor.js", import.meta.url), "utf8");
const editor = await import(`data:text/javascript;base64,${Buffer.from(source).toString("base64")}`);

const layout = new Element();
const query = new Element();
const vertical = new Element({ left: 0, top: 400, width: 1000, height: 7 });
vertical.offsetHeight = 7;
const horizontal = new Element();
const toolbar = new Element({ height: 50 });
layout.children[".repository-sql-layout-splitter"] = horizontal;
query.children[".repository-sql-results-splitter"] = vertical;
query.children[".repository-sql-query-tabs"] = toolbar;
editor.attach(layout, query, null);
vertical.fire("pointerdown", { button: 0, clientY: 402, pointerId: 1 });
window.fire("pointermove", { clientY: 52 });
assert.equal(query.style.values["--repository-sql-query-height"], "0fr");
assert.equal(query.style.values["--repository-sql-results-height"], "100fr");
assert.equal(vertical.captured, true);
window.fire("pointerup", {});
vertical.fire("keydown", { key: "ArrowDown" });
assert.equal(query.style.values["--repository-sql-query-height"], "4fr");
assert.equal(query.style.values["--repository-sql-results-height"], "96fr");

const scroller = new Element();
scroller.clientWidth = 200;
scroller.scrollWidth = 1000;
scroller.scrollLeft = 0;
const track = new Element({ left: 0, top: 0, width: 200, height: 20 });
track.clientWidth = 200;
const thumb = new Element({ left: 0, top: 0, width: 40, height: 14 });
thumb.offsetWidth = 40;
track.children[".repository-sql-results-scrollbar-thumb"] = thumb;
editor.attachResultsScrollbar(layout, scroller, track);
assert.equal(thumb.style.width, "40px");
track.fire("pointerdown", { button: 0, clientX: 20, target: thumb, pointerId: 2 });
window.fire("pointermove", { clientX: 180 });
assert.equal(scroller.scrollLeft, 800);
assert.equal(track.attributes["aria-valuenow"], "100");
assert.equal(track.captured, true);
window.fire("pointerup", {});
track.fire("keydown", { key: "Home" });
assert.equal(scroller.scrollLeft, 0);
editor.detach(layout);
assert.equal(track.listeners.size, 0);
console.log("SQL result scrollbar and splitter interactions passed.");
