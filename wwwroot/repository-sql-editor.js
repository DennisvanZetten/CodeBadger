const attached = new WeakMap();
const queryTextByInput = new WeakMap();
const resultScrollbars = new WeakMap();
const columnResizers = new WeakMap();
const settingsClickAwayListeners = new WeakMap();
const queryTimers = new WeakMap();
const autocompleteSchemas = new WeakMap();
const autocompleteIndexes = new WeakMap();

const sqlKeywords = new Set(`add all alter and any as asc authorization backup begin between break browse bulk by cascade case cast check checkpoint close clustered coalesce collate column commit compute constraint contains containstable continue convert create cross current current_date current_time current_timestamp current_user cursor database dbcc deallocate declare default delete deny desc disk distinct distributed drop dump else end errlvl escape except exec execute exists exit external fetch file fillfactor for foreign freetext freetexttable from full function goto grant group having holdlock identity identity_insert if in index inner insert intersect into is join key kill left like lineno load national no nocheck nonclustered not null nullif of off offsets on open option or order outer over percent pivot plan precision primary print proc procedure public raiserror read readtext reconfigure references replication restore restrict return revoke right rollback rowcount rowguidcol rule save schema select session_user set setuser shutdown some statistics system_user table tablesample textsize then to top tran transaction trigger truncate try_convert try_parse union unique unpivot update updlock use user values varying view waitfor when where while with work writetext true false null`.toLowerCase().split(/\s+/));
const sqlCompletionKeywords = `SELECT FROM WHERE JOIN INNER LEFT RIGHT FULL OUTER CROSS ON AND OR NOT IN EXISTS BETWEEN LIKE IS NULL DISTINCT TOP AS GROUP HAVING ORDER BY ASC DESC UNION ALL INSERT INTO VALUES UPDATE SET DELETE CASE WHEN THEN ELSE END WITH OFFSET FETCH NEXT ROWS ONLY` .split(/\s+/);
const sqlReservedIdentifierKeywords = new Set(`key user password order table column index primary unique check references constraint group select insert update delete from where join having top percent identity default null current_user public authorization grant revoke open close read write exec execute procedure trigger view schema database backup restore cursor rowcount`.split(/\s+/));
const mongoShellCompletions = `find findOne aggregate countDocuments estimatedDocumentCount distinct insertOne insertMany updateOne updateMany replaceOne deleteOne deleteMany findOneAndUpdate findOneAndDelete findOneAndReplace drop createIndex createIndexes indexes renameCollection stats`.split(/\s+/);
const mongoOperatorCompletions = `$and $or $nor $not $in $nin $gt $gte $lt $lte $eq $ne $exists $regex $options $elemMatch $all $size $type $mod $text $where $set $unset $inc $mul $min $max $rename $push $pull $addToSet $pop $each $currentDate`.split(/\s+/);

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
    if (typeof editor?.querySelector !== "function") return;
    const input = editor.querySelector(".repository-sql-query-input");
    const code = editor.querySelector(".repository-sql-query-highlight code");
    if (!input || !code) return;
    const source = input.value || "";
    const isMongo = editor.dataset.engine === "mongodb";
    try { code.innerHTML = highlightWithDiagnostics(editor, source, isMongo); }
    catch { code.innerHTML = highlight(source, isMongo); }
    const pre = code.parentElement;
    pre.scrollTop = input.scrollTop;
    pre.scrollLeft = input.scrollLeft;
}

function highlightWithDiagnostics(editor, source, isMongo) {
    const parserDiagnostics = JSON.parse(editor.querySelector(".repository-sql-diagnostics")?.value || "[]");
    const diagnostics = parserDiagnostics.map(item => ({
        start: item.start ?? item.Start,
        end: item.end ?? item.End,
        message: item.message ?? item.Message
    }));
    if (!isMongo) diagnostics.push(...findReservedIdentifierDiagnostics(editor, source));
    const visibleDiagnostics = diagnostics
        .filter(item => Number.isInteger(item.start) && Number.isInteger(item.end) && item.start >= 0 && item.end <= source.length)
        .sort((left, right) => left.start - right.start);
    let code = "";
    let cursor = 0;
    for (const diagnostic of visibleDiagnostics) {
        if (diagnostic.start < cursor) continue;
        code += highlight(source.slice(cursor, diagnostic.start), isMongo);
        code += `<span class="repository-sql-diagnostic" title="${escapeHtml(diagnostic.message || "Syntax error")}">${highlight(source.slice(diagnostic.start, diagnostic.end), isMongo)}</span>`;
        cursor = diagnostic.end;
    }
    code += highlight(source.slice(cursor), isMongo);
    const message = editor.querySelector(".repository-sql-diagnostic-message");
    if (message) {
        const first = visibleDiagnostics.find(item => item.message?.includes("reserved keyword")) || visibleDiagnostics[0];
        message.textContent = first?.message || "";
        message.hidden = !first;
    }
    return code;
}

function findReservedIdentifierDiagnostics(editor, source) {
    const tokens = [];
    const pattern = /--[^\n]*|\/\*[\s\S]*?\*\/|'(?:''|[^'])*'|"(?:""|[^"])*"|\[[^\]]*\]|[A-Za-z_$#][\w$#]*/g;
    for (const match of source.matchAll(pattern)) {
        const value = match[0];
        if (value.startsWith("--") || value.startsWith("/*") || value.startsWith("'") || value.startsWith('"') || value.startsWith("[")) continue;
        const lower = value.toLowerCase();
        if (sqlKeywords.has(lower)) tokens.push({ value: lower, start: match.index, end: match.index + value.length });
    }

    const diagnostics = [];
    const selectIndexes = tokens.map((token, index) => token.value === "select" ? index : -1).filter(index => index >= 0);
    for (let selectIndex = 0; selectIndex < selectIndexes.length; selectIndex++) {
        const startTokenIndex = selectIndexes[selectIndex];
        const select = tokens[startTokenIndex];
        const nextSelectIndex = selectIndexes[selectIndex + 1] ?? tokens.length;
        const clauseIndex = tokens.findIndex((token, index) => index > startTokenIndex && index < nextSelectIndex &&
            ["from", "where", "group", "having", "order", "union", "except", "intersect"].includes(token.value));
        if (clauseIndex < 0) continue;
        const clause = tokens[clauseIndex];
        const projection = source.slice(select.end, clause.start);
        const commas = [];
        let quote = "";
        let bracketDepth = 0;
        let parenDepth = 0;
        for (let i = 0; i < projection.length; i++) {
            const character = projection[i];
            if (quote) {
                if (character === quote && projection[i + 1] === quote) { i++; continue; }
                if (character === quote) quote = "";
                continue;
            }
            if (character === "'" || character === '"') { quote = character; continue; }
            if (character === "[") bracketDepth++;
            else if (character === "]" && bracketDepth) bracketDepth--;
            else if (!bracketDepth && character === "(") parenDepth++;
            else if (!bracketDepth && character === ")" && parenDepth) parenDepth--;
            else if (!bracketDepth && !parenDepth && character === ",") commas.push(i);
        }
        const boundaries = [-1, ...commas, projection.length];
        for (let itemIndex = 0; itemIndex < boundaries.length - 1; itemIndex++) {
            let itemStart = boundaries[itemIndex] + 1;
            let itemEnd = boundaries[itemIndex + 1];
            while (/\s/.test(projection[itemStart] || "")) itemStart++;
            while (itemEnd > itemStart && /\s/.test(projection[itemEnd - 1])) itemEnd--;
            if (itemStart >= itemEnd) continue;
            let item = projection.slice(itemStart, itemEnd);
            const aliasIndex = item.search(/\s+AS\s+/i);
            if (aliasIndex >= 0) item = item.slice(0, aliasIndex).trimEnd();
            const identifier = item.match(/^([A-Za-z_$#][\w$#]*)$/);
            if (!identifier || !sqlReservedIdentifierKeywords.has(identifier[1].toLowerCase())) continue;
            const start = select.end + itemStart;
            const value = identifier[1];
            const template = editor.dataset.reservedKeywordWarning || "'{0}' is a reserved keyword. Use '[{1}]' for this column name.";
            diagnostics.push({ start, end: start + value.length, value,
                message: template.replace("{0}", value).replace("{1}", value) });
        }
    }
    return diagnostics;
}

export function refreshEditor(editor) {
    if (typeof editor?.querySelector !== "function") return;
    const input = editor.querySelector(".repository-sql-query-input");
    if (input) {
        const queryText = input.dataset.queryText ?? "";
        if (queryTextByInput.get(input) !== queryText) {
            // A render may carry an older server value while a local edit is
            // being synchronized. Do not erase that edit or reset its selection.
            const localEditPending = editor._queryTextDirty && input.value !== queryText;
            if (!localEditPending) {
                queryTextByInput.set(input, queryText);
                if (input.value !== queryText) input.value = queryText;
                editor._queryTextDirty = false;
            }
        }
    }
    renderEditor(editor);
}

function autocompleteContext(input, schema, indexes, engine, force) {
    const source = input.value;
    const cursor = input.selectionStart;
    const before = source.slice(0, cursor);
    const tokenMatch = before.match(/[\w$#]*$/);
    const token = tokenMatch?.[0] || "";
    const left = before.slice(0, before.length - token.length);
    const mongoObjectContext = engine === "mongodb" && /\{[^}]*$/.test(left);
    if (!force && token.length < 1 && !mongoObjectContext && !/(?:\bdb|(?:\[[^\]]+\]|[\w$#]+))\s*\.\s*$/i.test(left)) return null;
    if (/--[^\n]*$/.test(left) || /\/\*[^]*\*\/$/.test(left)) return null;
    const lower = left.toLowerCase();
    let candidates = [];
    let completions = null;
    let completeTableNameOnly = false;
    let isTableContext = false;
    let isQualifiedContext = false;
    if (engine === "mongodb") {
        const collectionPrefix = before.match(/\bdb\.([\w$]*)$/i);
        const methodPrefix = before.match(/\bdb\.([\w$]+)\.([\w$]*)$/i);
        if (methodPrefix) {
            candidates = mongoShellCompletions;
            isTableContext = true;
        } else if (collectionPrefix) {
            candidates = indexes.tables;
            isTableContext = true;
        } else if (mongoObjectContext || /,\s*[\w$]*$/.test(left)) {
            candidates = [...mongoOperatorCompletions, ...indexes.columns];
        } else if (/\bdb\.([\w$]+)\.(?:find|findone|aggregate|updateone|updatemany|deleteone|deletemany)\s*\(\s*$/i.test(before)) {
            candidates = mongoShellCompletions;
        }
    } else {
        const tableContext = before.match(/\b(?:from|join|update|into|table)\s+(?:\[?([\w$#]+)\]?\s*\.\s*)?\[?([\w$#]*)\]?$/i);
        if (tableContext) {
            isTableContext = true;
            const schemaName = tableContext[1]?.toLowerCase();
            completeTableNameOnly = Boolean(schemaName);
            const typedTable = tableContext[2] || "";
            const tableToken = typedTable.toLowerCase();
            candidates = schemaName ? indexes.tablesBySchema[schemaName] || [] : indexes.tablesByName;
            completions = candidates
                .filter(table => {
                    const parts = table.split(".");
                    const name = parts.at(-1);
                    const tableSchema = parts.length > 1 ? parts.at(-2) : "";
                    return (!schemaName || tableSchema.toLowerCase() === schemaName) &&
                        (!tableToken || name.toLowerCase().startsWith(tableToken));
                });
        } else {
            const qualifier = left.match(/(?:\[([^\]]+)\]|([\w$#]+))\s*\.\s*$/);
            if (qualifier) {
                isQualifiedContext = true;
                const name = qualifier[1] || qualifier[2];
                const references = [...lower.matchAll(/\b(?:from|join)\s+((?:\[[^\]]+\]|[\w$#]+)(?:\s*\.\s*(?:\[[^\]]+\]|[\w$#]+))?)(?:\s+(?:as\s+)?([\w$#]+))?/g)];
                const alias = references.find(match => match[2] === name.toLowerCase() && !sqlKeywords.has(match[2]));
                const physicalName = alias?.[1].replace(/\[|\]/g, "").replace(/\s/g, "").toLowerCase() || name.toLowerCase();
                const table = Object.keys(schema).find(key => key.toLowerCase() === physicalName || key.split(".").at(-1).toLowerCase() === physicalName);
                if (table) candidates = schema[table];
                else if (!alias) candidates = indexes.tables
                    .filter(key => key.split(".").length > 1 && key.split(".").at(-2).toLowerCase() === physicalName)
                    .flatMap(key => schema[key]);
            } else {
                const refs = [...lower.matchAll(/\b(?:from|join)\s+((?:\[[^\]]+\]|[\w$#]+)(?:\s*\.\s*(?:\[[^\]]+\]|[\w$#]+))?)(?:\s+(?:as\s+)?([\w$#]+))?/g)];
                const tables = refs.map(match => {
                    const full = match[1].replace(/\[|\]/g, "").replace(/\s/g, "");
                    return Object.keys(schema).find(key => key.toLowerCase() === full || key.split(".").at(-1).toLowerCase() === full.split(".").at(-1));
                }).filter(Boolean);
                candidates = tables.length ? tables.flatMap(table => schema[table]) : indexes.columns;
            }
        }
    }
    if (engine !== "mongodb" && !isTableContext && !isQualifiedContext)
        candidates = [...sqlCompletionKeywords, ...candidates];
    if (force && !token) candidates = indexes.items;
    const normalizedToken = (tableContextToken(before) ?? token).toLowerCase();
    const matches = [];
    for (const candidate of candidates) {
        const matchText = isTableContext ? candidate.split(".").at(-1).toLowerCase() : candidate.toLowerCase();
        if (normalizedToken && !matchText.includes(normalizedToken)) continue;
        matches.push({ label: candidate, insertText: completions
            ? (completeTableNameOnly ? candidate.split(".").at(-1) : candidate)
            : candidate });
        if (matches.length >= 40) break;
    }
    return matches.length ? { token, start: cursor - token.length, end: cursor, items: matches } : null;
}

function tableContextToken(before) {
    const match = before.match(/\b(?:from|join|update|into|table)\s+(?:\[?[\w$#]+\]?\s*\.\s*)?\[?([\w$#]*)\]?$/i);
    return match?.[1] ?? null;
}

function positionAutocomplete(editor, input, popup) {
    const style = getComputedStyle(input);
    const line = input.value.slice(0, input.selectionStart).split("\n").at(-1);
    const canvas = positionAutocomplete.canvas ||= document.createElement("canvas");
    const context = canvas.getContext("2d");
    context.font = style.font;
    const x = input.offsetLeft + parseFloat(style.paddingLeft) + context.measureText(line).width - input.scrollLeft;
    const lineNumber = input.value.slice(0, input.selectionStart).split("\n").length - 1;
    const y = input.offsetTop + parseFloat(style.paddingTop) + lineNumber * parseFloat(style.lineHeight) - input.scrollTop;
    const maxLeft = Math.max(0, editor.clientWidth - popup.offsetWidth - 8);
    popup.style.left = `${Math.min(Math.max(4, x), maxLeft)}px`;
    popup.style.top = `${Math.min(Math.max(4, y + parseFloat(style.lineHeight)), Math.max(4, editor.clientHeight - popup.offsetHeight - 4))}px`;
}

function updateAutocomplete(editor, forced = false) {
    const input = editor?.querySelector(".repository-sql-query-input");
    const popup = editor?.querySelector(".repository-sql-autocomplete");
    if (!input || !popup) return;
    if (document.activeElement !== input && document.activeElement !== popup) { popup.hidden = true; return; }
    const schema = autocompleteSchemas.get(editor) || {};
    const context = autocompleteContext(input, schema, autocompleteIndexes.get(editor) || { tables: [], columns: [], items: [] }, editor.dataset.engine, forced);
    popup.replaceChildren();
    if (!context) { popup.hidden = true; editor._autocompleteContext = null; return; }
    editor._autocompleteContext = context;
    for (const [index, item] of context.items.entries()) {
        const option = document.createElement("button");
        option.type = "button";
        option.className = "repository-sql-autocomplete-item";
        option.setAttribute("role", "option");
        option.setAttribute("aria-selected", index === 0 ? "true" : "false");
        option.textContent = item.label;
        option.addEventListener("mousedown", event => event.preventDefault());
        option.addEventListener("click", () => acceptAutocomplete(editor, index));
        popup.append(option);
    }
    popup.hidden = false;
    positionAutocomplete(editor, input, popup);
}

function acceptAutocomplete(editor, index = 0) {
    const input = editor?.querySelector(".repository-sql-query-input");
    const context = editor?._autocompleteContext;
    if (!input || !context || !context.items[index]) return;
    const item = context.items[index];
    const typed = input.value.slice(context.start, context.end);
    if (item.insertText.toLowerCase().startsWith(typed.toLowerCase())) {
        input.setRangeText(item.insertText.slice(typed.length), context.end, context.end, "end");
    } else {
        input.setRangeText(item.insertText, context.start, context.end, "end");
    }
    const popup = editor.querySelector(".repository-sql-autocomplete");
    if (popup) popup.hidden = true;
    editor._autocompleteContext = null;
    editor._autocompleteSuppressNextInput = true;
    input.dispatchEvent(new Event("input", { bubbles: true }));
    input.focus();
}

function autocompleteKeydown(editor, event) {
    if (editor?._autocompleteUpdateFrame) {
        window.cancelAnimationFrame(editor._autocompleteUpdateFrame);
        editor._autocompleteUpdateFrame = 0;
    }
    const popup = editor.querySelector(".repository-sql-autocomplete");
    const visible = popup && !popup.hidden;
    if ((event.ctrlKey || event.metaKey) && event.code === "Space") {
        event.preventDefault();
        updateAutocomplete(editor, true);
        return;
    }
    if (!visible) return;
    const options = [...popup.querySelectorAll("[role=option]")];
    let selected = Math.max(0, options.findIndex(option => option.getAttribute("aria-selected") === "true"));
    if (event.key === "ArrowDown" || event.key === "ArrowUp") {
        event.preventDefault();
        selected = (selected + (event.key === "ArrowDown" ? 1 : options.length - 1)) % options.length;
        options.forEach((option, index) => option.setAttribute("aria-selected", String(index === selected)));
        options[selected]?.scrollIntoView({ block: "nearest" });
    } else if (event.key === "Enter" || event.key === "Tab") {
        event.preventDefault();
        acceptAutocomplete(editor, selected);
    } else if (event.key === "Escape") {
        popup.hidden = true;
    }
}

export function setAutocompleteSchema(editor, schema) {
    if (!editor) return;
    const normalized = {};
    const uniqueSorted = values => [...new Map(values.map(value => [value.toLowerCase(), value])).values()]
        .sort((a, b) => a.toLowerCase() < b.toLowerCase() ? -1 : a.toLowerCase() > b.toLowerCase() ? 1 : 0);
    for (const [table, columns] of Object.entries(schema && typeof schema === "object" ? schema : {}))
        normalized[table] = uniqueSorted(Array.isArray(columns) ? columns : []);
    const tables = uniqueSorted(Object.keys(normalized));
    const tablesByName = [...tables].sort((a, b) => {
        const left = a.split(".").at(-1).toLowerCase();
        const right = b.split(".").at(-1).toLowerCase();
        return left < right ? -1 : left > right ? 1 : a.toLowerCase().localeCompare(b.toLowerCase());
    });
    const tablesBySchema = {};
    for (const table of tables) {
        const parts = table.split(".");
        if (parts.length < 2) continue;
        const schemaName = parts.at(-2).toLowerCase();
        (tablesBySchema[schemaName] ||= []).push(table);
    }
    for (const schemaTables of Object.values(tablesBySchema))
        schemaTables.sort((a, b) => a.split(".").at(-1).toLowerCase().localeCompare(b.split(".").at(-1).toLowerCase()));
    const columns = uniqueSorted(Object.values(normalized).flat());
    const items = uniqueSorted([...tables, ...columns]);
    autocompleteSchemas.set(editor, normalized);
    autocompleteIndexes.set(editor, { tables, tablesByName, tablesBySchema, columns, items });
    updateAutocomplete(editor);
}

export function highlightAiQueries(host) {
    if (!host) return;
    for (const code of host.querySelectorAll(".repository-sql-ai-query-code code")) {
        if (code.dataset.syntaxRendered === "true") continue;
        const source = code.textContent || "";
        code.innerHTML = highlight(source, code.parentElement?.dataset.engine === "mongodb");
        code.dataset.syntaxRendered = "true";
    }
}

export function startQueryTimer(host, initialMilliseconds) {
    if (!host) return;
    const label = host.querySelector(".repository-sql-query-progress-time");
    if (!label) return;
    const existing = queryTimers.get(host);
    if (existing?.label === label) return;
    if (existing) clearInterval(existing.timer);
    const startedAt = performance.now();
    const initial = Math.max(0, Number(initialMilliseconds) || 0);
    const update = () => {
        if (!label.isConnected) {
            stopQueryTimer(host);
            return;
        }
        const elapsed = initial + performance.now() - startedAt;
        label.textContent = elapsed >= 1000 ? `${(elapsed / 1000).toFixed(3)} s` : `${elapsed.toFixed(2)} ms`;
    };
    update();
    queryTimers.set(host, { label, timer: setInterval(update, 100) });
}

export function stopQueryTimer(host) {
    const existing = host && queryTimers.get(host);
    if (!existing) return;
    clearInterval(existing.timer);
    queryTimers.delete(host);
}

// Build DOM nodes rather than HTML so document contents can never become markup.
export function highlightMongoDocuments(host) {
    if (!host) return;
    for (const code of host.querySelectorAll(".repository-sql-mongo-json code")) {
        const button = code.closest(".repository-sql-mongo-document")?.querySelector(".repository-sql-mongo-expand-all");
        if (button && !button._mongoExpandAttached) {
            button.addEventListener("click", () => {
                const root = code.querySelector(".mongo-json-node");
                if (!root) return;
                if (button.getAttribute("aria-pressed") === "true") {
                    for (const node of root.querySelectorAll(".mongo-json-node")) node.open = false;
                    root.open = true;
                    button.setAttribute("aria-pressed", "false");
                    button.setAttribute("aria-label", button.dataset.expandLabel);
                    button.title = button.dataset.expandLabel;
                    return;
                }
                const expand = node => {
                    node.open = true;
                    node._mongoPopulate?.();
                    for (const child of node.querySelectorAll(":scope > .mongo-json-children > .mongo-json-entry > .mongo-json-node"))
                        expand(child);
                };
                expand(root);
                button.setAttribute("aria-pressed", "true");
                button.setAttribute("aria-label", button.dataset.collapseLabel);
                button.title = button.dataset.collapseLabel;
            });
            button._mongoExpandAttached = true;
        }
        // Blazor replaces the generated children with a text node if the source changes.
        if (code._mongoRendered && code.firstElementChild) continue;
        const source = code.textContent || "";
        if (code._mongoRendered && code._mongoHighlightedSource === source) continue;
        const fragment = document.createDocumentFragment();
        try {
            const value = JSON.parse(source);
            renderMongoJsonValue(value, fragment, null);
        } catch {
            fragment.appendChild(document.createTextNode(source));
        }
        if (fragment.firstChild && !fragment.firstElementChild) {
            const fallback = document.createElement("span");
            fallback.appendChild(fragment.firstChild);
            fragment.appendChild(fallback);
        }
        code.replaceChildren(fragment);
        code._mongoHighlightedSource = source;
        code._mongoRendered = true;
    }
}

export function highlightJsonViews(host) {
    if (!host) return;
    const renderHighlight = (code, source) => {
        if (code._jsonHighlightedSource === source) return;
        const tokenPattern = /"(?:\\.|[^"\\])*"|-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?|true|false|null/g;
        const fragment = document.createDocumentFragment();
        let previousIndex = 0;
        for (const match of source.matchAll(tokenPattern)) {
            const index = match.index ?? 0;
            if (index > previousIndex) fragment.appendChild(document.createTextNode(source.slice(previousIndex, index)));
            const token = match[0];
            const after = source.slice(index + token.length).match(/^\s*/)?.[0].length ?? 0;
            const isKey = token.startsWith('"') && source[index + token.length + after] === ":";
            const span = document.createElement("span");
            span.className = isKey ? "sql-json-key" : token.startsWith('"') ? "sql-json-string" : /^(?:true|false|null)$/.test(token) ? "sql-json-literal" : "sql-json-number";
            span.textContent = token;
            fragment.appendChild(span);
            previousIndex = index + token.length;
        }
        if (previousIndex < source.length) fragment.appendChild(document.createTextNode(source.slice(previousIndex)));
        code.replaceChildren(fragment);
        code._jsonHighlightedSource = source;
    };

    for (const code of host.querySelectorAll(".repository-sql-json-view code")) {
        if (code._jsonRendered && code.firstElementChild) continue;
        const source = code.textContent || "";
        renderHighlight(code, source);
        code._jsonRendered = true;
    }

    for (const editor of host.querySelectorAll(".repository-sql-mongo-edit-input")) {
        const input = editor.querySelector(".repository-sql-mongo-edit-textarea");
        const code = editor.querySelector(".repository-sql-mongo-edit-highlight code");
        if (!input || !code) continue;
        const render = () => renderHighlight(code, input.value);
        if (!input._mongoJsonHighlightAttached) {
            input.addEventListener("input", render);
            input.addEventListener("scroll", () => {
                const highlight = editor.querySelector(".repository-sql-mongo-edit-highlight");
                if (!highlight) return;
                highlight.scrollTop = input.scrollTop;
                highlight.scrollLeft = input.scrollLeft;
            }, { passive: true });
            input._mongoJsonHighlightAttached = true;
        }
        render();
        const highlight = editor.querySelector(".repository-sql-mongo-edit-highlight");
        if (highlight) {
            highlight.scrollTop = input.scrollTop;
            highlight.scrollLeft = input.scrollLeft;
        }
    }
}

export function attachSettingsClickAway(anchor, dotNetReference) {
    if (!anchor || !dotNetReference || settingsClickAwayListeners.has(anchor)) return;
    const onPointerDown = event => {
        const path = event.composedPath?.() || [];
        const selector = ".repository-editor-settings-popover, .repository-editor-settings-paper, .repository-editor-settings-select-popover";
        const targetInsidePopover = event.target?.closest?.(selector);
        const insideSettings = path.includes(anchor) ||
            path.some(node => node instanceof Element && node.matches?.(selector)) ||
            !!targetInsidePopover || anchor.contains(event.target);
        if (!insideSettings) dotNetReference.invokeMethodAsync("CloseSqlSettingsPopoverAsync");
    };
    document.addEventListener("pointerdown", onPointerDown, true);
    settingsClickAwayListeners.set(anchor, onPointerDown);
}

export function detachSettingsClickAway(anchor) {
    const listener = settingsClickAwayListeners.get(anchor);
    if (!listener) return;
    document.removeEventListener("pointerdown", listener, true);
    settingsClickAwayListeners.delete(anchor);
}

function renderMongoJsonValue(value, parent, path, arrayEntry = false) {
    if (value === null || typeof value !== "object") {
        if (path !== null) {
            const key = document.createElement("span");
            key.className = "mongo-json-key";
            key.textContent = arrayEntry ? `[${path}]` : JSON.stringify(path);
            parent.append(key, document.createTextNode(": "));
        }
        const span = document.createElement("span");
        span.className = typeof value === "string" ? "mongo-json-string"
            : typeof value === "number" ? "mongo-json-number" : "mongo-json-literal";
        span.textContent = JSON.stringify(value);
        parent.appendChild(span);
        return;
    }

    const entries = Array.isArray(value)
        ? value.map((item, index) => [String(index), item])
        : Object.entries(value);
    const isArray = Array.isArray(value);
    const open = isArray ? "[" : "{";
    const close = isArray ? "]" : "}";
    if (entries.length === 0) {
        const line = document.createElement("span");
        if (path !== null) {
            const key = document.createElement("span");
            key.className = "mongo-json-key";
            key.textContent = arrayEntry ? `[${path}]` : JSON.stringify(path);
            line.append(key, document.createTextNode(": "));
        }
        line.appendChild(document.createTextNode(open + close));
        parent.appendChild(line);
        return;
    }
    const details = document.createElement("details");
    details.className = "mongo-json-node";
    if (path === null) details.open = true;

    const summary = document.createElement("summary");
    if (path === null) {
        summary.textContent = open;
    } else {
        const key = document.createElement("span");
        key.className = "mongo-json-key";
        key.textContent = arrayEntry ? `[${path}]` : JSON.stringify(path);
        summary.append(key, document.createTextNode(`: ${open}`));
    }
    const collapsed = document.createElement("span");
    collapsed.className = "mongo-json-collapsed";
    collapsed.textContent = ` … ${close}`;
    summary.appendChild(collapsed);
    details.appendChild(summary);

    let populated = false;
    const populate = () => {
        if (populated) return;
        populated = true;
        const children = document.createElement("div");
        children.className = "mongo-json-children";
        for (const [key, item] of entries) {
            const child = document.createElement("div");
            child.className = "mongo-json-entry";
            renderMongoJsonValue(item, child, key, isArray);
            children.appendChild(child);
        }
        details.appendChild(children);
        const closing = document.createElement("div");
        closing.className = "mongo-json-closing";
        closing.textContent = close;
        details.appendChild(closing);
    };
    details._mongoPopulate = populate;
    if (details.open) populate();
    else details.addEventListener("toggle", () => { if (details.open) populate(); });
    parent.appendChild(details);
}

export function exportResults(format, fileName, columns, rows) {
    const escapeCsv = value => {
        if (value === null || value === undefined) return "";
        const text = String(value);
        return /[",\r\n]/.test(text) ? `"${text.replaceAll('"', '""')}"` : text;
    };
    let content;
    let mimeType;
    let extension;
    if (format === "csv") {
        content = [columns.map(escapeCsv).join(","), ...rows.map(row => row.map(escapeCsv).join(","))].join("\r\n");
        mimeType = "text/csv;charset=utf-8";
        extension = "csv";
    } else if (format === "json") {
        content = JSON.stringify(rows.map(row => Object.fromEntries(columns.map((column, index) => [column, row[index] ?? null]))), null, 2);
        mimeType = "application/json;charset=utf-8";
        extension = "json";
    } else if (format === "excel") {
        const cell = value => `<Cell><Data ss:Type="String">${String(value ?? "").replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;").replaceAll('"', "&quot;").replaceAll("'", "&apos;")}</Data></Cell>`;
        const tableRows = [columns, ...rows].map(row => `<Row>${row.map(cell).join("")}</Row>`).join("");
        content = `<?xml version="1.0"?><Workbook xmlns="urn:schemas-microsoft-com:office:spreadsheet" xmlns:ss="urn:schemas-microsoft-com:office:spreadsheet"><Worksheet ss:Name="Results"><Table>${tableRows}</Table></Worksheet></Workbook>`;
        mimeType = "application/vnd.ms-excel;charset=utf-8";
        extension = "xls";
    } else {
        throw new Error(`Unsupported export format: ${format}`);
    }

    const blob = new Blob(["\uFEFF", content], { type: mimeType });
    const url = URL.createObjectURL(blob);
    const link = document.createElement("a");
    link.href = url;
    link.download = `${fileName}.${extension}`;
    link.style.display = "none";
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
}

function setupSplitters(layout, queryArea, tabId, queryAreaHeightPercent, dotNetReference) {
    const cleanups = [];
    const install = (splitter, axis, styleElement, property, min, max, startValue, invert = false, onCommit = null) => {
        if (!splitter || !styleElement) return;
        let dragging = false;
        let pointerOffset = 0;
        const minimum = () => axis === "x"
            ? Math.min(max, 160 * 100 / Math.max(1, layout.getBoundingClientRect().width))
            : min;
        const current = () => {
            const value = styleElement.style.getPropertyValue(property);
            if (value.endsWith("fr") || value.endsWith("%")) {
                const parsed = parseFloat(value);
                if (Number.isFinite(parsed)) return parsed;
            }
            return startValue;
        };
        const move = event => {
            if (!dragging) return;
            const bounds = axis === "x" ? layout.getBoundingClientRect() : queryArea.getBoundingClientRect();
            let position = (axis === "x" ? event.clientX - bounds.left : event.clientY - bounds.top) - pointerOffset;
            let extent = axis === "x" ? bounds.width : bounds.height;
            if (axis === "y") {
                const toolbar = queryArea.querySelector(".repository-sql-query-tabs");
                position -= toolbar?.getBoundingClientRect().height || 0;
                extent -= (toolbar?.getBoundingClientRect().height || 0) + splitter.offsetHeight;
            }
            const percent = Math.max(minimum(), Math.min(max, position * 100 / Math.max(1, extent)));
            setSize(axis === "y" && percent < 2 ? 0 : percent);
        };
        const setSize = percent => {
            if (axis === "x") styleElement.style.setProperty(property, `${percent}%`);
            else {
                styleElement.style.setProperty(property, `${percent}fr`);
                styleElement.style.setProperty("--repository-sql-results-height", `${100 - percent}fr`);
            }
        };
        const commit = () => {
            if (axis === "y" && onCommit) onCommit(current());
        };
        const finish = () => {
            if (!dragging) return;
            dragging = false;
            document.body.classList.remove("repository-sql-resizing");
            document.body.classList.remove("repository-sql-resizing-x", "repository-sql-resizing-y");
            window.removeEventListener("pointermove", move);
            window.removeEventListener("pointerup", finish);
            window.removeEventListener("pointercancel", finish);
            commit();
        };
        const start = event => {
            if (event.button !== 0) return;
            event.preventDefault();
            dragging = true;
            const splitterBounds = splitter.getBoundingClientRect();
            pointerOffset = axis === "x" ? event.clientX - splitterBounds.left : event.clientY - splitterBounds.top;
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
            const adjusted = Math.max(minimum(), Math.min(max, next));
            setSize(adjusted);
            commit();
        };
        splitter.addEventListener("pointerdown", start);
        splitter.addEventListener("keydown", keydown);
        cleanups.push(() => {
            finish();
            splitter.removeEventListener("pointerdown", start);
            splitter.removeEventListener("keydown", keydown);
        });
    };

    install(layout.querySelector(".repository-sql-layout-splitter"), "x", layout, "--repository-sql-explorer-width", 0, 45, 18);
    const saveHeight = value => {
        if (dotNetReference && tabId) {
            dotNetReference.invokeMethodAsync("SetQueryAreaHeightAsync", tabId, value).catch(() => { });
        }
    };
    const parsedHeight = Number(queryAreaHeightPercent);
    const initialHeight = Math.max(0, Math.min(90, Number.isFinite(parsedHeight) ? parsedHeight : 55));
    queryArea.style.setProperty("--repository-sql-query-height", `${initialHeight}fr`);
    queryArea.style.setProperty("--repository-sql-results-height", `${100 - initialHeight}fr`);
    install(queryArea.querySelector(".repository-sql-results-splitter"), "y", queryArea,
        "--repository-sql-query-height", 0, 90, initialHeight, false, saveHeight);
    return () => cleanups.forEach(cleanup => cleanup());
}

export function attach(layout, queryArea, editor, dotNetReference, tabId, queryAreaHeightPercent = 55) {
    // An ElementReference whose conditional Razor element has not rendered yet
    // arrives as a plain object, not null. Do not treat it as a DOM element.
    if (typeof layout?.querySelector !== "function" || typeof queryArea?.querySelector !== "function") return;
    attached.get(layout)?.();
    attached.delete(layout);
    const cleanup = setupSplitters(layout, queryArea, tabId, queryAreaHeightPercent, dotNetReference);
    const listeners = [];
    const tabsScroller = queryArea.querySelector(".repository-sql-query-tabs-scroll");
    const tabsTrack = queryArea.querySelector(".repository-sql-tabs-scrollbar");
    if (tabsScroller && tabsTrack) listeners.push(setupHorizontalScrollbar(tabsScroller, tabsTrack, true));
    const editors = typeof editor?.querySelector === "function" && queryArea.contains(editor)
        ? [editor] : queryArea.querySelectorAll(".repository-sql-query-editor");
    for (const currentEditor of editors) {
        const input = currentEditor.querySelector(".repository-sql-query-input");
        if (!input) continue;
        const syncQueryText = () => {
            if (!currentEditor._queryTextSyncTimer) return;
            window.clearTimeout(currentEditor._queryTextSyncTimer);
            currentEditor._queryTextSyncTimer = 0;
            if (dotNetReference && tabId) {
                dotNetReference.invokeMethodAsync("SetQueryTextAsync", tabId, input.value)
                    .catch(() => { });
            }
        };
        const onInput = () => {
            currentEditor._queryTextDirty = true;
            if (!currentEditor._editorUpdateFrame) {
                currentEditor._editorUpdateFrame = window.requestAnimationFrame(() => {
                    currentEditor._editorUpdateFrame = 0;
                    renderEditor(currentEditor);
                });
            }
            if (currentEditor._queryTextSyncTimer) window.clearTimeout(currentEditor._queryTextSyncTimer);
            currentEditor._queryTextSyncTimer = window.setTimeout(syncQueryText, 120);
        };
        const onAutocompleteInput = () => {
            if (currentEditor._autocompleteSuppressNextInput) {
                currentEditor._autocompleteSuppressNextInput = false;
                const popup = currentEditor.querySelector(".repository-sql-autocomplete");
                if (popup) popup.hidden = true;
                return;
            }
            if (currentEditor._autocompleteUpdateFrame)
                window.cancelAnimationFrame(currentEditor._autocompleteUpdateFrame);
            currentEditor._autocompleteUpdateFrame = window.requestAnimationFrame(() => {
                currentEditor._autocompleteUpdateFrame = 0;
                updateAutocomplete(currentEditor);
            });
        };
        const onAutocompleteKeydown = event => autocompleteKeydown(currentEditor, event);
        const onAutocompleteClick = () => updateAutocomplete(currentEditor);
        const onContextMenu = event => {
            const start = input.selectionStart;
            const end = input.selectionEnd;
            if (start === end) return;
            event.preventDefault();
            event.stopPropagation();
            dotNetReference?.invokeMethodAsync("ShowListConversionMenuAsync", input.value.slice(start, end),
                event.clientX, event.clientY, start, end);
        };
        const onScroll = () => {
            const pre = currentEditor.querySelector(".repository-sql-query-highlight");
            if (pre) { pre.scrollTop = input.scrollTop; pre.scrollLeft = input.scrollLeft; }
        };
        input.addEventListener("input", onInput);
        input.addEventListener("input", onAutocompleteInput);
        input.addEventListener("blur", syncQueryText);
        input.addEventListener("keydown", onAutocompleteKeydown);
        input.addEventListener("click", onAutocompleteClick);
        input.addEventListener("contextmenu", onContextMenu);
        input.addEventListener("scroll", onScroll);
        listeners.push(() => {
            syncQueryText();
            if (currentEditor._editorUpdateFrame)
                window.cancelAnimationFrame(currentEditor._editorUpdateFrame);
            currentEditor._editorUpdateFrame = 0;
            if (currentEditor._autocompleteUpdateFrame)
                window.cancelAnimationFrame(currentEditor._autocompleteUpdateFrame);
            currentEditor._autocompleteUpdateFrame = 0;
            input.removeEventListener("input", onInput);
            input.removeEventListener("input", onAutocompleteInput);
            input.removeEventListener("blur", syncQueryText);
            input.removeEventListener("keydown", onAutocompleteKeydown);
            input.removeEventListener("click", onAutocompleteClick);
            input.removeEventListener("contextmenu", onContextMenu);
            input.removeEventListener("scroll", onScroll);
        });
        refreshEditor(currentEditor);
    }
    attached.set(layout, () => {
        cleanup?.();
        listeners.forEach(remove => remove());
    });
}

export function replaceQuerySelection(editor, start, end, text) {
    if (typeof editor?.querySelector !== "function") return;
    const input = editor?.querySelector(".repository-sql-query-input");
    if (!input) return;
    input.focus();
    input.setRangeText(text, start, end, "end");
    input.dispatchEvent(new Event("input", { bubbles: true }));
}

export function getQueryText(editor) {
    return editor?.querySelector(".repository-sql-query-input")?.value ?? "";
}

export function detach(layout) {
    attached.get(layout)?.();
    attached.delete(layout);
    const queryArea = layout?.querySelector(".repository-sql-query-area");
    if (queryArea) stopQueryTimer(queryArea);
    detachResultsScrollbar(layout);
}

export function detachResultsScrollbar(layout) {
    resultScrollbars.get(layout)?.();
    resultScrollbars.delete(layout);
    columnResizers.get(layout)?.();
    columnResizers.delete(layout);
}

export function attachResultsScrollbar(layout, scroller, track) {
    resultScrollbars.get(layout)?.();
    const cleanup = setupHorizontalScrollbar(scroller, track);
    if (!scroller || typeof scroller.addEventListener !== "function") return;
    // Native horizontal overflow is hidden to avoid WKWebView's duplicate
    // overlay indicator; preserve trackpad and Shift-wheel navigation.
    const wheel = event => {
        const delta = event.deltaX || (event.shiftKey ? event.deltaY : 0);
        if (!delta || scroller.scrollWidth <= scroller.clientWidth) return;
        const scale = event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? scroller.clientWidth : 1;
        event.preventDefault();
        scroller.scrollLeft += delta * scale;
        if (!event.shiftKey && event.deltaY) scroller.scrollTop += event.deltaY * scale;
    };
    scroller.addEventListener("wheel", wheel, { passive: false });
    resultScrollbars.set(layout, () => {
        cleanup();
        scroller.removeEventListener("wheel", wheel);
    });
}

function setupHorizontalScrollbar(scroller, track, hideWhenUnused = false) {
    const thumb = track?.querySelector(".repository-sql-results-scrollbar-thumb");
    if (!scroller || !track || !thumb) return () => {};
    let dragging = false;
    let pointerOffset = 0;
    const update = () => {
        const maxScroll = Math.max(0, scroller.scrollWidth - scroller.clientWidth);
        if (hideWhenUnused) track.hidden = maxScroll === 0;
        const trackWidth = track.clientWidth;
        const thumbWidth = Math.min(trackWidth, Math.max(28, trackWidth * scroller.clientWidth / Math.max(1, scroller.scrollWidth)));
        const travel = Math.max(0, trackWidth - thumbWidth);
        const left = maxScroll ? scroller.scrollLeft / maxScroll * travel : 0;
        thumb.style.width = `${thumbWidth}px`;
        thumb.style.transform = `translateX(${left}px)`;
        track.setAttribute("aria-disabled", String(maxScroll === 0));
        track.setAttribute("aria-valuenow", String(maxScroll ? Math.round(scroller.scrollLeft / maxScroll * 100) : 0));
    };
    const move = event => {
        if (!dragging) return;
        const maxScroll = Math.max(0, scroller.scrollWidth - scroller.clientWidth);
        const travel = Math.max(0, track.clientWidth - thumb.offsetWidth);
        const x = event.clientX - track.getBoundingClientRect().left - pointerOffset;
        scroller.scrollLeft = travel ? Math.max(0, Math.min(travel, x)) / travel * maxScroll : 0;
        update();
    };
    const finish = () => {
        dragging = false;
        window.removeEventListener("pointermove", move);
        window.removeEventListener("pointerup", finish);
        window.removeEventListener("pointercancel", finish);
    };
    const start = event => {
        if (event.button !== 0 || scroller.scrollWidth <= scroller.clientWidth) return;
        event.preventDefault();
        const thumbBounds = thumb.getBoundingClientRect();
        pointerOffset = event.target === thumb ? event.clientX - thumbBounds.left : thumbBounds.width / 2;
        dragging = true;
        if (document.documentElement.dataset.platform === "macos") {
            try { track.setPointerCapture(event.pointerId); } catch { }
        }
        window.addEventListener("pointermove", move);
        window.addEventListener("pointerup", finish);
        window.addEventListener("pointercancel", finish);
        move(event);
    };
    const keydown = event => {
        const amount = event.key === "ArrowRight" ? 80 : event.key === "ArrowLeft" ? -80
            : event.key === "PageDown" ? scroller.clientWidth : event.key === "PageUp" ? -scroller.clientWidth : 0;
        if (event.key === "Home") scroller.scrollLeft = 0;
        else if (event.key === "End") scroller.scrollLeft = scroller.scrollWidth;
        else if (amount) scroller.scrollLeft += amount;
        else return;
        event.preventDefault();
        update();
    };
    const observer = new ResizeObserver(update);
    observer.observe(scroller);
    observer.observe(track);
    const table = scroller.querySelector("table");
    if (table) observer.observe(table);
    const tabs = scroller.querySelector(".repository-sql-query-tabs");
    if (tabs) observer.observe(tabs);
    scroller.addEventListener("scroll", update);
    track.addEventListener("pointerdown", start);
    track.addEventListener("keydown", keydown);
    update();
    return () => {
        finish();
        observer.disconnect();
        scroller.removeEventListener("scroll", update);
        track.removeEventListener("pointerdown", start);
        track.removeEventListener("keydown", keydown);
    };
}

export function attachColumnResizers(layout, tableWrap, dotNetReference) {
    columnResizers.get(layout)?.();
    if (!tableWrap) return;
    const table = tableWrap.querySelector(".repository-sql-results-table");
    if (!table) return;
    const columns = Array.from(table.querySelectorAll("col"));
    const headers = Array.from(table.querySelectorAll("thead th"));
    if (columns.length !== headers.length || columns.length === 0) return;

    // Fixed table layout only respects col widths when the table itself has a
    // definite width. Keep each column and the total in sync while dragging.
    const widths = columns.map((column, index) => {
        const width = parseFloat(getComputedStyle(column).width);
        return Number.isFinite(width) && width > 0 ? Math.max(80, width) : Math.max(80, headers[index].getBoundingClientRect().width);
    });
    const applyWidths = () => {
        widths.forEach((width, index) => { columns[index].style.width = `${width}px`; });
        table.style.width = `${widths.reduce((total, width) => total + width, 0)}px`;
    };
    applyWidths();

    let active = null;
    const move = event => {
        if (!active) return;
        const width = Math.max(80, Math.min(640, active.startWidth + event.clientX - active.startX));
        widths[active.index] = width;
        applyWidths();
    };
    const end = () => {
        if (!active) return;
        active = null;
        document.body.classList.remove("repository-sql-column-resizing");
        window.removeEventListener("pointermove", move);
        window.removeEventListener("pointerup", end);
        window.removeEventListener("pointercancel", end);
    };
    const down = event => {
        if (event.button !== 0) return;
        const handle = event.target.closest(".repository-sql-column-resizer");
        const header = handle?.closest("th");
        if (!header || !table.contains(header)) return;
        const index = Number(handle.dataset.columnIndex);
        if (!Number.isInteger(index) || index < 0 || index >= columns.length) return;
        const bounds = header.getBoundingClientRect();
        event.preventDefault();
        active = { index, startX: event.clientX, startWidth: bounds.width };
        if (document.documentElement.dataset.platform === "macos") {
            try { handle.setPointerCapture(event.pointerId); } catch { }
        }
        document.body.classList.add("repository-sql-column-resizing");
        window.addEventListener("pointermove", move);
        window.addEventListener("pointerup", end);
        window.addEventListener("pointercancel", end);
    };
    let selection = null;
    let selecting = false;
    let dragged = false;
    let startPoint = null;
    let suppressJsonClick = false;
    const cellCoordinates = cell => ({ row: cell.parentElement.sectionRowIndex, column: cell.cellIndex });
    const clearSelection = () => {
        table.querySelectorAll("td.repository-sql-cell-selected").forEach(cell => cell.classList.remove("repository-sql-cell-selected"));
        headers.forEach(header => header.classList.remove("repository-sql-column-selected"));
        selection = null;
    };
    const selectColumn = index => {
        clearSelection();
        headers[index]?.classList.add("repository-sql-column-selected");
        const rows = table.tBodies[0]?.rows.length ?? 0;
        if (rows) {
            selection = { start: { row: 0, column: index }, end: { row: rows - 1, column: index }, entireColumn: index };
            updateSelection(selection.end);
        }
        table.focus({ preventScroll: true });
    };
    const selectAll = () => {
        clearSelection();
        const rows = table.tBodies[0]?.rows.length ?? 0;
        if (!rows || !headers.length) return;
        selection = { start: { row: 0, column: 0 }, end: { row: rows - 1, column: headers.length - 1 } };
        updateSelection(selection.end);
        table.focus({ preventScroll: true });
    };
    const copySelection = () => {
        if (!selection) return;
        if (selection.entireColumn !== undefined) {
            dotNetReference?.invokeMethodAsync("CopyResultColumnAsync", selection.entireColumn);
        } else {
            dotNetReference?.invokeMethodAsync("CopyResultCellsAsync",
                Math.min(selection.start.row, selection.end.row), Math.max(selection.start.row, selection.end.row),
                Math.min(selection.start.column, selection.end.column), Math.max(selection.start.column, selection.end.column));
        }
    };
    const updateSelection = end => {
        selection.end = end;
        const firstRow = Math.min(selection.start.row, end.row);
        const lastRow = Math.max(selection.start.row, end.row);
        const firstColumn = Math.min(selection.start.column, end.column);
        const lastColumn = Math.max(selection.start.column, end.column);
        for (const row of table.tBodies[0].rows) {
            for (const cell of row.cells) {
                cell.classList.toggle("repository-sql-cell-selected", row.sectionRowIndex >= firstRow && row.sectionRowIndex <= lastRow &&
                    cell.cellIndex >= firstColumn && cell.cellIndex <= lastColumn);
            }
        }
    };
    const selectDown = event => {
        if (event.button !== 0 || event.target.closest("input, textarea, .repository-sql-column-resizer")) return;
        const cell = event.target.closest("tbody td");
        if (!cell || !table.contains(cell)) return;
        if (!event.target.closest(".repository-sql-json-cell")) event.preventDefault();
        table.focus({ preventScroll: true });
        window.getSelection()?.removeAllRanges();
        clearSelection();
        const start = cellCoordinates(cell);
        selection = { start, end: start };
        selecting = true;
        dragged = false;
        startPoint = { x: event.clientX, y: event.clientY };
        updateSelection(start);
        window.addEventListener("pointermove", selectMove);
        window.addEventListener("pointerup", selectEnd);
        window.addEventListener("pointercancel", selectEnd);
    };
    const selectMove = event => {
        if (!selecting) return;
        const cell = document.elementFromPoint(event.clientX, event.clientY)?.closest("tbody td");
        if (!cell || !table.contains(cell)) return;
        const end = cellCoordinates(cell);
        if (end.row !== selection.start.row || end.column !== selection.start.column ||
            Math.abs(event.clientX - startPoint.x) > 4 || Math.abs(event.clientY - startPoint.y) > 4) dragged = true;
        updateSelection(end);
    };
    const selectEnd = () => {
        if (dragged) {
            suppressJsonClick = true;
            setTimeout(() => { suppressJsonClick = false; }, 0);
        }
        selecting = false;
        window.removeEventListener("pointermove", selectMove);
        window.removeEventListener("pointerup", selectEnd);
        window.removeEventListener("pointercancel", selectEnd);
    };
    const preventDraggedClick = event => {
        if (suppressJsonClick && event.target.closest(".repository-sql-json-cell")) {
            event.preventDefault();
            event.stopImmediatePropagation();
        }
        suppressJsonClick = false;
    };
    const clickHeader = event => {
        const header = event.target.closest("thead th");
        if (!header || event.target.closest(".repository-sql-column-resizer")) return;
        selectColumn(header.cellIndex);
    };
    let menu = null;
    const closeMenu = () => {
        menu?.remove();
        menu = null;
        document.removeEventListener("pointerdown", closeOnOutside, true);
        document.removeEventListener("keydown", closeOnEscape, true);
    };
    const closeOnOutside = event => { if (!menu?.contains(event.target)) closeMenu(); };
    const closeOnEscape = event => { if (event.key === "Escape") { closeMenu(); table.focus({ preventScroll: true }); } };
    const contextmenu = event => {
        if (event.target.closest("input, textarea, .repository-sql-column-resizer")) return;
        const header = event.target.closest("thead th");
        const cell = event.target.closest("tbody td");
        if ((!header && !cell) || !table.contains(header || cell)) return;
        event.preventDefault();
        event.stopPropagation();
        if (cell && !cell.classList.contains("repository-sql-cell-selected")) {
            clearSelection();
            const start = cellCoordinates(cell);
            selection = { start, end: start };
            updateSelection(start);
        }
        closeMenu();
        menu = document.createElement("div");
        menu.className = "repository-sql-results-context-menu git-commit-context-menu";
        menu.setAttribute("role", "menu");
        const addItem = (label, action) => {
            const button = document.createElement("button");
            button.type = "button";
            button.className = "git-commit-context-menu-item";
            button.setAttribute("role", "menuitem");
            button.textContent = label;
            button.addEventListener("click", () => { closeMenu(); action(); });
            menu.appendChild(button);
        };
        if (header) {
            addItem(tableWrap.dataset.selectColumn, () => selectColumn(header.cellIndex));
            addItem(tableWrap.dataset.selectAll, selectAll);
            addItem(tableWrap.dataset.copyColumn, () => dotNetReference?.invokeMethodAsync("CopyResultColumnAsync", header.cellIndex));
        } else {
            addItem(tableWrap.dataset.copySelection, copySelection);
            addItem(tableWrap.dataset.copyColumn, () => dotNetReference?.invokeMethodAsync("CopyResultColumnAsync", cell.cellIndex));
            addItem(tableWrap.dataset.selectAll, selectAll);
        }
        document.body.appendChild(menu);
        const bounds = menu.getBoundingClientRect();
        menu.style.left = `${Math.max(0, Math.min(event.clientX, window.innerWidth - bounds.width))}px`;
        menu.style.top = `${Math.max(0, Math.min(event.clientY, window.innerHeight - bounds.height))}px`;
        document.addEventListener("pointerdown", closeOnOutside, true);
        document.addEventListener("keydown", closeOnEscape, true);
        menu.querySelector("button")?.focus();
    };
    const keydown = event => {
        if (event.key.toLowerCase() !== "c" || !(event.metaKey || event.ctrlKey)) return;
        const header = event.target.closest("thead th");
        if (header && table.contains(header)) {
            event.preventDefault();
            dotNetReference?.invokeMethodAsync("CopyResultColumnAsync", header.cellIndex);
        } else if (selection && event.target === table) {
            event.preventDefault();
            copySelection();
        }
    };
    table.addEventListener("pointerdown", down);
    table.addEventListener("pointerdown", selectDown);
    table.addEventListener("click", preventDraggedClick, true);
    table.addEventListener("click", clickHeader);
    table.addEventListener("contextmenu", contextmenu);
    table.addEventListener("keydown", keydown);
    columnResizers.set(layout, () => {
        end();
        selectEnd();
        closeMenu();
        clearSelection();
        table.removeEventListener("pointerdown", down);
        table.removeEventListener("pointerdown", selectDown);
        table.removeEventListener("click", preventDraggedClick, true);
        table.removeEventListener("click", clickHeader);
        table.removeEventListener("contextmenu", contextmenu);
        table.removeEventListener("keydown", keydown);
    });
}
