// node tests/RepositoryEditor/terminal-resize.mjs
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const frames = [];
const calls = [];
let terminal;
let observer;
globalThis.window = { addEventListener() {} };
globalThis.HTMLElement = class {};
globalThis.requestAnimationFrame = callback => frames.push(callback);
globalThis.ResizeObserver = class {
    constructor(callback) { observer = callback; }
    observe() {}
};
globalThis.Terminal = class {
    constructor() { terminal = this; this.cols = 80; this.rows = 24; }
    loadAddon() {}
    open() {}
    attachCustomKeyEventHandler() {}
    onData() {}
    onResize(callback) { this.resize = callback; }
};
globalThis.FitAddon = { FitAddon: class { fit() {} } };
const source = readFileSync('wwwroot/terminal.js', 'utf8');
const { create, setVisible } = await import(`data:text/javascript,${encodeURIComponent(source)}`);
const element = new HTMLElement();
Object.assign(element, { isConnected: true, parentElement: {}, addEventListener() {},
    getBoundingClientRect: () => ({ width: 800, height: 400 }) });
const flush = () => { while (frames.length) frames.shift()(); };
create('test', element, { invokeMethodAsync: (...args) => { calls.push(args); return Promise.resolve(); } });
flush();
setVisible('test', true);
flush();
assert.equal(calls.length, 2, 'Initial display and PTY readiness both send dimensions');
for (let index = 0; index < 100; index++) { setVisible('test', true); observer(); flush(); }
assert.equal(calls.length, 2, 'Repeated renders and unchanged layout must not resize the PTY');
terminal.cols = 100;
terminal.resize({ cols: 100, rows: 24 });
observer();
flush();
assert.deepEqual(calls.at(-1), ['Resize', 100, 24]);
assert.equal(calls.length, 3, 'A real size change sends dimensions once');
setVisible('test', false);
setVisible('test', true);
flush();
assert.equal(calls.length, 4, 'Returning to the terminal refreshes its dimensions');
console.log('Terminal resize tests passed.');
