const attached = new WeakMap();

const sqlKeywords = new Set(`add all alter and any as asc authorization backup begin between break browse bulk by cascade case cast check checkpoint close clustered coalesce collate column commit compute constraint contains containstable continue convert create cross current current_date current_time current_timestamp current_user cursor database dbcc deallocate declare default delete deny desc disk distinct distributed drop dump else end errlvl escape except exec execute exists exit external fetch file fillfactor for foreign freetext freetexttable from full function goto grant group having holdlock identity identity_insert if in index inner insert intersect into is join key kill left like lineno load national no nocheck nonclustered not null nullif of off offsets on open option or order outer over percent pivot plan precision primary print proc procedure public raiserror read readtext reconfigure references replication restore restrict return revoke right rollback rowcount rowguidcol rule save schema select session_user set setuser shutdown some statistics system_user table tablesample textsize then to top tran transaction trigger truncate try_convert try_parse union unique unpivot update updlock use user values varying view waitfor when where while with work writetext true false null`.toLowerCase().split(/\s+/));

const escapeHtml = value => value.replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

function highlight(source, isMongo) {
    let html = "";
    let i = 0;
    const span = (kind, text) => `<span class="syntax-${kind}">${escapeHtml(text)}</span>`;
    while (i < source.length) {
        const start = i;
        const c = source[i];
        if (c === "-" && source[i + 1] === "-" || isMongo && c === "/" && source[i + 1] === "/") {
            while (i < source.length && source[i] !== "\n") i++;
            html += span("comment", source.slice(start, i));
        } else if (c === "/" && source[i + 1] === "*") {
            i += 2;
            while (i < source.length && !(source[i] === "*" && source[i + 1] === "/")) i++;
            i = Math.min(source.length, i + 2);
            html += span("comment", source.slice(start, i));
        } else if (c === "'" || c === '"' || isMongo && c === "`") {
            const quote = c;
            i++;
            while (i < source.length) {
                if (source[i] === "\\") { i += 2; continue; }
                if (source[i++] === quote) {
                    if (quote === "'" && source[i] === "'") { i++; continue; }
                    break;
                }
            }
            html += span("string", source.slice(start, i));
        } else if (!isMongo && c === "[") {
            i++;
            while (i < source.length && source[i] !== "]") i++;
            if (i < source.length) i++;
            html += span("tag", source.slice(start, i));
        } else if (/\d/.test(c)) {
            i++;
            while (i < source.length && /[\w.]/.test(source[i])) i++;
            html += span("number", source.slice(start, i));
        } else if (/[A-Za-z_$]/.test(c)) {
            i++;
            while (i < source.length && /[\w$]/.test(source[i])) i++;
            const word = source.slice(start, i);
            const lower = word.toLowerCase();
            html += (isMongo ? mongoKeywords.has(lower) : sqlKeywords.has(lower))
                ? span("keyword", word) : /^[A-Z]/.test(word) ? span("type", word) : escapeHtml(word);
        } else {
            html += escapeHtml(c);
            i++;
        }
    }
    return html + (source.endsWith("\n") ? " " : "");
}

const mongoKeywords = new Set("db find findone aggregate collection project match sort limit skip count insertone insertmany updateone updatemany deleteone deletemany true false null and or in nin gt gte lt lte ne exists set unset inc push pull".split(" "));

function renderEditor(editor) {
    const input = editor.querySelector(".repository-sql-query-input");
    const code = editor.querySelector(".repository-sql-query-highlight code");
    if (!input || !code) return;
    const source = input.value || "";
    code.innerHTML = highlight(source, editor.dataset.engine === "mongodb");
    const pre = code.parentElement;
    pre.scrollTop = input.scrollTop;
    pre.scrollLeft = input.scrollLeft;
}

function setupSplitters(layout, queryArea) {
    const cleanups = [];
    const install = (splitter, axis, styleElement, property, min, max, startValue, invert = false) => {
        if (!splitter || !styleElement) return;
        let dragging = false;
        const current = () => {
            const value = styleElement.style.getPropertyValue(property);
            if (value.endsWith("fr")) return parseFloat(value) || startValue;
            if (value.endsWith("%")) return parseFloat(value) || startValue;
            return startValue;
        };
        const move = event => {
            if (!dragging) return;
            const bounds = axis === "x" ? layout.getBoundingClientRect() : queryArea.getBoundingClientRect();
            let position = axis === "x" ? event.clientX - bounds.left : event.clientY - bounds.top;
            let extent = axis === "x" ? bounds.width : bounds.height;
            if (axis === "y") {
                const toolbar = queryArea.querySelector(".repository-sql-query-tabs");
                position -= toolbar?.getBoundingClientRect().height || 0;
                extent -= (toolbar?.getBoundingClientRect().height || 0) + splitter.offsetHeight;
            }
            const percent = Math.max(min, Math.min(max, position * 100 / Math.max(1, extent)));
            styleElement.style.setProperty(property, axis === "x" ? `${percent}%` : `${percent}fr`);
        };
        const finish = () => {
            if (!dragging) return;
            dragging = false;
            document.body.classList.remove("repository-sql-resizing");
            document.body.classList.remove("repository-sql-resizing-x", "repository-sql-resizing-y");
            window.removeEventListener("pointermove", move);
            window.removeEventListener("pointerup", finish);
            window.removeEventListener("pointercancel", finish);
        };
        const start = event => {
            if (event.button !== 0) return;
            event.preventDefault();
            dragging = true;
            if (document.documentElement.dataset.platform === "macos") {
                try { splitter.setPointerCapture(event.pointerId); } catch { }
            }
            document.body.classList.add("repository-sql-resizing");
            document.body.classList.add(`repository-sql-resizing-${axis}`);
            window.addEventListener("pointermove", move);
            window.addEventListener("pointerup", finish);
            window.addEventListener("pointercancel", finish);
        };
        const keydown = event => {
            const increase = event.key === (axis === "x" ? "ArrowRight" : "ArrowDown");
            const decrease = event.key === (axis === "x" ? "ArrowLeft" : "ArrowUp");
            if (!increase && !decrease) return;
            event.preventDefault();
            const next = current() + (increase ? 4 : -4) * (invert ? -1 : 1);
            const adjusted = Math.max(min, Math.min(max, next));
            styleElement.style.setProperty(property, axis === "x" ? `${adjusted}%` : `${adjusted}fr`);
        };
        splitter.addEventListener("pointerdown", start);
        splitter.addEventListener("keydown", keydown);
        cleanups.push(() => {
            finish();
            splitter.removeEventListener("pointerdown", start);
            splitter.removeEventListener("keydown", keydown);
        });
    };

    install(layout.querySelector(".repository-sql-layout-splitter"), "x", layout, "--repository-sql-explorer-width", 16, 45, 25);
    install(queryArea.querySelector(".repository-sql-results-splitter"), "y", queryArea, "--repository-sql-query-height", 25, 75, 55);
    return () => cleanups.forEach(cleanup => cleanup());
}

export function attach(layout, queryArea, editor) {
    detach(layout, queryArea);
    const cleanup = setupSplitters(layout, queryArea);
    const listeners = [];
    for (const currentEditor of editor ? [editor] : queryArea.querySelectorAll(".repository-sql-query-editor")) {
        const input = currentEditor.querySelector(".repository-sql-query-input");
        if (!input) continue;
        const onInput = () => renderEditor(currentEditor);
        const onScroll = () => {
            const pre = currentEditor.querySelector(".repository-sql-query-highlight");
            if (pre) { pre.scrollTop = input.scrollTop; pre.scrollLeft = input.scrollLeft; }
        };
        input.addEventListener("input", onInput);
        input.addEventListener("scroll", onScroll);
        listeners.push(() => {
            input.removeEventListener("input", onInput);
            input.removeEventListener("scroll", onScroll);
        });
        renderEditor(currentEditor);
    }
    attached.set(layout, () => {
        cleanup?.();
        listeners.forEach(remove => remove());
    });
}

export function detach(layout) {
    attached.get(layout)?.();
    attached.delete(layout);
}
