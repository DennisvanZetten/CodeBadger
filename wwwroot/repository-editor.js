const editorDiagnosticRequests = new Map();
let editorDiagnosticWorker;
let editorDiagnosticSequence = 0;

function analyzeEditorDiagnostics(source, filePath) {
    if (editorDiagnosticWorker === undefined) {
        try {
            const workerSource = `const findBasicDiagnostics = ${findBasicDiagnostics.toString()};\n` +
                `self.onmessage = event => { const { id, source, filePath } = event.data; ` +
                `try { self.postMessage({ id, diagnostics: findBasicDiagnostics(source, filePath) }); } ` +
                `catch (error) { self.postMessage({ id, error: String(error) }); } };`;
            const url = URL.createObjectURL(new Blob([workerSource], { type: "text/javascript" }));
            try { editorDiagnosticWorker = new Worker(url); }
            finally { URL.revokeObjectURL(url); }
            editorDiagnosticWorker.onmessage = event => {
                const pending = editorDiagnosticRequests.get(event.data.id);
                if (!pending) return;
                editorDiagnosticRequests.delete(event.data.id);
                if (event.data.error) pending.reject(new Error(event.data.error));
                else pending.resolve(event.data.diagnostics);
            };
            editorDiagnosticWorker.onerror = error => {
                for (const pending of editorDiagnosticRequests.values()) pending.reject(error);
                editorDiagnosticRequests.clear();
                editorDiagnosticWorker?.terminate();
                editorDiagnosticWorker = null;
            };
        } catch {
            editorDiagnosticWorker = null;
        }
    }
    if (!editorDiagnosticWorker) return Promise.resolve().then(() => findBasicDiagnostics(source, filePath));
    return new Promise((resolve, reject) => {
        const id = ++editorDiagnosticSequence;
        editorDiagnosticRequests.set(id, { resolve, reject });
        editorDiagnosticWorker.postMessage({ id, source, filePath });
    });
}

window.codeBadgerEditor = {
    render: function (host, source, filePath, originalSource, options) {
        if (!host) return;
        const code = host.querySelector(".repository-code-highlight code");
        const gutter = host.querySelector(".repository-code-gutter code");
        const input = host.querySelector(".repository-code-input");
        if (!code || !gutter || !input) return;

        input.value = source;
        host.dataset.filePath = filePath;
        host._diagnostics = [];
        renderEditorHighlight(host, source);
        window.codeBadgerEditor.setOptions(host, options || {});
        const lineCount = Math.max(1, source.split("\n").length);
        gutter.innerHTML = Array.from({ length: lineCount }, (_, index) => `<span>${index + 1}</span>`).join("");
        host.dataset.originalContent = originalSource ?? source;
        host._requestDiagnostics?.();
        updateEditorStatus(host, source);
        gutter.parentElement.scrollTop = input.scrollTop;
        code.parentElement.scrollTop = input.scrollTop;
        code.parentElement.scrollLeft = input.scrollLeft;
    },
    syncScroll: function (host) {
        const input = host?.querySelector(".repository-code-input");
        const pre = host?.querySelector(".repository-code-highlight");
        const gutter = host?.querySelector(".repository-code-gutter");
        if (input && pre && gutter) {
            pre.scrollTop = input.scrollTop;
            pre.scrollLeft = input.scrollLeft;
            gutter.scrollTop = input.scrollTop;
        }
    },
    getContent: function (host) {
        return host?.querySelector(".repository-code-input")?.value ?? "";
    },
    getSnapshot: function (host) {
        const input = host?.querySelector(".repository-code-input");
        if (!input) throw new Error("Editor input is unavailable");
        return {
            content: input.value,
            selectionStart: input.selectionStart,
            selectionEnd: input.selectionEnd,
            selectionDirection: input.selectionDirection || "none",
            scrollTop: input.scrollTop,
            scrollLeft: input.scrollLeft
        };
    },
    restoreView: function (host, start, end, direction, top, left) {
        const input = host?.querySelector(".repository-code-input");
        if (!input) return;
        input.setSelectionRange(start, end, direction || "none");
        input.scrollTop = top;
        input.scrollLeft = left;
        window.codeBadgerEditor.syncScroll(host);
    },
    getCaret: function (host) {
        return host?.querySelector(".repository-code-input")?.selectionEnd ?? 0;
    },
    getSymbolPosition: function (host) {
        const input = host?.querySelector(".repository-code-input");
        if (!input) return [];
        const caret = input.selectionStart;
        const before = input.value.slice(0, caret);
        return [before.split("\n").length - 1, before.length - before.lastIndexOf("\n") - 1];
    },
    getSymbolAnchor: function (host) {
        const input = host?.querySelector(".repository-code-input");
        if (!input) return [];
        const style = getComputedStyle(input);
        const lineHeight = parseFloat(style.lineHeight) || 20;
        const canvas = document.createElement("canvas");
        const context = canvas.getContext("2d");
        if (context) context.font = style.font;
        const charWidth = context?.measureText("M").width || 8;
        const line = input.value.slice(0, input.selectionStart).split("\n").length - 1;
        const before = input.value.slice(0, input.selectionStart);
        const column = before.length - before.lastIndexOf("\n") - 1;
        return [Math.max(0, column * charWidth - input.scrollLeft), Math.max(0, line * lineHeight - input.scrollTop)];
    },
    goToLocation: function (host, line, character) {
        const input = host?.querySelector(".repository-code-input");
        if (!input) return;
        const lines = input.value.split("\n");
        const safeLine = Math.max(0, Math.min(line, lines.length - 1));
        const start = lines.slice(0, safeLine).reduce((offset, value) => offset + value.length + 1, 0);
        const column = Math.max(0, Math.min(character, lines[safeLine].length));
        const caret = start + column;
        input.focus();
        input.setSelectionRange(caret, caret);
        const lineHeight = parseFloat(getComputedStyle(input).lineHeight) || 20;
        input.scrollTop = Math.max(0, safeLine * lineHeight - input.clientHeight / 2);
        window.codeBadgerEditor.syncScroll(host);
    },
    revealPeekLine: function (element, line) {
        if (!element) return;
        const style = getComputedStyle(element);
        const lineHeight = parseFloat(style.lineHeight) || 20;
        element.scrollTop = Math.max(0, line * lineHeight - element.clientHeight / 2);
    },
    attachSearchResultsResize: function (splitter, panel, dotNetReference, width) {
        if (!splitter || !panel || !dotNetReference || splitter._searchResizeCleanup) return;
        let dragging = false;
        let pointerId = null;
        const setWidth = value => {
            const max = Math.min(1200, Math.max(320, window.innerWidth - 32));
            const next = Math.round(Math.max(320, Math.min(max, value)));
            panel.style.setProperty("--repository-editor-search-results-width", `${next}px`);
            splitter.setAttribute("aria-valuenow", String(next));
            return next;
        };
        setWidth(width);
        const move = event => {
            if (!dragging || event.pointerId !== pointerId) return;
            event.preventDefault();
            setWidth(event.clientX - panel.getBoundingClientRect().left);
        };
        const finish = event => {
            if (!dragging || (event?.pointerId != null && event.pointerId !== pointerId)) return;
            const finalWidth = event?.type === "pointerup" ? setWidth(event.clientX - panel.getBoundingClientRect().left) : null;
            dragging = false;
            pointerId = null;
            document.body.classList.remove("repository-editor-resizing-x");
            document.removeEventListener("pointermove", move, true);
            document.removeEventListener("pointerup", finish, true);
            document.removeEventListener("pointercancel", finish, true);
            if (finalWidth !== null)
                dotNetReference.invokeMethodAsync("SearchResultsWidthChanged", finalWidth).catch(() => {});
        };
        const start = event => {
            if (event.button !== 0) return;
            event.preventDefault();
            dragging = true;
            pointerId = event.pointerId;
            document.body.classList.add("repository-editor-resizing-x");
            document.addEventListener("pointermove", move, true);
            document.addEventListener("pointerup", finish, true);
            document.addEventListener("pointercancel", finish, true);
        };
        const keydown = event => {
            const current = panel.getBoundingClientRect().width;
            let next;
            if (event.key === "Home") next = 320;
            else if (event.key === "End") next = 1200;
            else if (event.key === "ArrowLeft") next = current - 24;
            else if (event.key === "ArrowRight") next = current + 24;
            else return;
            event.preventDefault();
            const actualWidth = setWidth(next);
            dotNetReference.invokeMethodAsync("SearchResultsWidthChanged", actualWidth).catch(() => {});
        };
        splitter.addEventListener("pointerdown", start);
        splitter.addEventListener("keydown", keydown);
        splitter._searchResizeCleanup = () => {
            finish();
            splitter.removeEventListener("pointerdown", start);
            splitter.removeEventListener("keydown", keydown);
            delete splitter._searchResizeCleanup;
        };
    },
    detachSearchResultsResize: function (splitter) {
        splitter?._searchResizeCleanup?.();
    },
    focusEditorContextMenu: function (host, editMenu) {
        const input = host?.querySelector(".repository-code-input");
        if (!input || !editMenu) return;
        const selectionExists = input.selectionStart !== input.selectionEnd;
        const cut = editMenu.querySelector("button:first-child");
        const copy = editMenu.querySelector("button:nth-child(2)");
        const paste = editMenu.querySelector("button:nth-child(3)");
        if (cut) cut.disabled = !selectionExists;
        if (copy) copy.disabled = !selectionExists;
        if (paste) paste.disabled = !navigator.clipboard?.readText;
    },
    editContextMenu: async function (host, action) {
        const input = host?.querySelector(".repository-code-input");
        if (!input) return;
        if (action === "copy" || action === "cut") {
            const value = input.value.slice(input.selectionStart, input.selectionEnd);
            if (!value) return;
            await navigator.clipboard.writeText(value);
            if (action === "cut") {
                const start = input.selectionStart;
                input.setRangeText("", start, input.selectionEnd, "start");
                input.dispatchEvent(new Event("input", { bubbles: true }));
            }
            input.focus();
            return;
        }
        if (action === "paste") {
            const value = await navigator.clipboard.readText();
            if (!value) return;
            input.setRangeText(value, input.selectionStart, input.selectionEnd, "end");
            input.dispatchEvent(new Event("input", { bubbles: true }));
            input.focus();
        }
    },
    attachSymbolShortcuts: function (host, dotNetReference) {
        const input = host?.querySelector(".repository-code-input");
        if (!input || !dotNetReference || input.dataset.symbolShortcutsAttached) return;
        input.dataset.symbolShortcutsAttached = "true";
        input.addEventListener("contextmenu", event => {
            event.preventDefault();
            const rect = input.getBoundingClientRect();
            const style = getComputedStyle(input);
            const lineHeight = parseFloat(style.lineHeight) || 20;
            const canvas = document.createElement("canvas");
            const context = canvas.getContext("2d");
            if (context) context.font = style.font;
            const characterWidth = context?.measureText("M").width || 8;
            const line = Math.max(0, Math.floor((event.clientY - rect.top + input.scrollTop) / lineHeight));
            const column = Math.max(0, Math.floor((event.clientX - rect.left + input.scrollLeft - (parseFloat(style.paddingLeft) || 0)) / characterWidth));
            const lines = input.value.split("\n");
            if (line < lines.length) {
                const lineStart = lines.slice(0, line).reduce((offset, value) => offset + value.length + 1, 0);
                const target = lineStart + Math.min(column, lines[line].length);
                if (target < input.selectionStart || target > input.selectionEnd || input.selectionStart === input.selectionEnd)
                    input.setSelectionRange(target, target);
            }
            dotNetReference.invokeMethodAsync("ShowEditorContextMenu", event.clientX, event.clientY)
                .catch(error => console.error("Could not open editor context menu.", error));
        });
        input.addEventListener("keydown", event => {
            if (event.isComposing) return;
            let method;
            if (event.key === "F12" && event.shiftKey && !event.altKey && !event.ctrlKey && !event.metaKey)
                method = "FindReferencesFromShortcut";
            else if (event.key === "F12" && event.altKey && !event.shiftKey && !event.ctrlKey && !event.metaKey)
                method = "PeekDefinitionFromShortcut";
            else if (event.key === "F12" && !event.altKey && !event.shiftKey && !event.ctrlKey && !event.metaKey)
                method = "GoToDefinitionFromShortcut";
            if (!method) return;
            event.preventDefault();
            event.stopPropagation();
            dotNetReference.invokeMethodAsync(method).catch(error => console.error("Editor symbol navigation failed.", error));
        });
    },
    revealActiveSearchResult: function (searchInput) {
        const list = searchInput?.closest(".repository-editor-search-panel")?.querySelector(".repository-editor-search-results-list");
        const active = list?.querySelector(".repository-editor-search-result.is-active");
        if (!list || !active) return;
        const listBox = list.getBoundingClientRect();
        const activeBox = active.getBoundingClientRect();
        if (activeBox.top < listBox.top)
            list.scrollTop -= listBox.top - activeBox.top;
        else if (activeBox.bottom > listBox.bottom)
            list.scrollTop += activeBox.bottom - listBox.bottom;
    },
    setSearchHighlights: function (host, matches, activeIndex, length) {
        if (!host) return;
        host._searchMatches = matches || [];
        host._activeSearchMatch = activeIndex;
        host._searchMatchLength = length || 0;
        renderEditorHighlight(host, host.querySelector(".repository-code-input")?.value ?? "");
    },
    goToSearchResult: function (host, index, length, center = true, focusEditor = true) {
        const input = host?.querySelector(".repository-code-input");
        if (!input) return;
        if (focusEditor) input.focus();
        input.setSelectionRange(index, index + length);
        const lineHeight = 20;
        const line = input.value.slice(0, index).split("\n").length - 1;
        if (center) input.scrollTop = Math.max(0, line * lineHeight - input.clientHeight / 2);
        else input.scrollTop = Math.max(0, line * lineHeight - 40);
        window.codeBadgerEditor.syncScroll(host);
    },
    isDirty: function (host) {
        const input = host?.querySelector(".repository-code-input");
        return !!input && input.value !== (host.dataset.originalContent ?? "");
    },
    markSaved: function (host, content) {
        if (!host) return;
        host.dataset.originalContent = content;
        const input = host.querySelector(".repository-code-input");
        updateEditorStatus(host, input?.value ?? content);
    },
    setOptions: function (host, options) {
        if (!host) return;
        host.dataset.intelliSenseEnabled = String(options.intelliSenseEnabled !== false);
        host.dataset.autoClosingEnabled = String(options.autoClosingEnabled !== false);
        const input = host.querySelector(".repository-code-input");
        if (input && options.intelliSenseEnabled === false) closeEditorCompletions(host);
    },
    handleCompletionKey: function (host, key, shiftKey) {
        const input = host?.querySelector(".repository-code-input");
        const popup = host?.querySelector(".repository-editor-completions");
        if (!input || !popup || popup.hidden) return;
        const items = [...popup.querySelectorAll(".repository-editor-completion")];
        if (!items.length) return;
        let active = Number(popup.dataset.activeIndex || 0);
        if (key === "Escape") {
            closeEditorCompletions(host);
            return;
        }
        if (key === "ArrowDown" || key === "ArrowUp") {
            active = (active + (key === "ArrowDown" ? 1 : -1) + items.length) % items.length;
            popup.dataset.activeIndex = String(active);
            popup.dataset.explicitSelection = "true";
            items.forEach((item, index) => item.classList.toggle("is-active", index === active));
            items[active].scrollIntoView({ block: "nearest" });
            return;
        }
        if (key === "Tab" || key === "Enter") {
            const item = items[active];
            const word = input.value.slice(0, input.selectionStart).match(/[\w@.]+$/)?.[0] || "";
            const start = input.selectionStart - word.length;
            const insertion = item.dataset.insert || item.dataset.label;
            const before = input.value.slice(0, start);
            const after = input.value.slice(input.selectionEnd);
            input.value = before + insertion + after;
            const caret = start + insertion.length;
            input.setSelectionRange(caret, caret);
            input.dispatchEvent(new Event("input", { bubbles: true }));
            closeEditorCompletions(host);
        }
    },
    attachCompletionKeys: function (host) {
        const input = host?.querySelector(".repository-code-input");
        if (!input || input.dataset.completionKeysAttached) return;
        input.dataset.completionKeysAttached = "true";
        input.addEventListener("input", event => {
            scheduleEditorUpdate(host, input);
            updateEditorStatus(host, input.value);
            if (!event.isComposing) scheduleEditorCompletions(host, input);
        });
        input.addEventListener("compositionstart", () => closeEditorCompletions(host));
        input.addEventListener("compositionend", () => scheduleEditorCompletions(host, input));
        input.addEventListener("blur", () => closeEditorCompletions(host));
        input.addEventListener("keydown", event => {
            if (event.isComposing) return;
            if (event.ctrlKey && !event.altKey && !event.metaKey && event.code === "Space") {
                event.preventDefault();
                window.clearTimeout(host._completionTimer);
                updateCompletions(host, input, (host.dataset.filePath || "").split(".").pop() || "", true);
                return;
            }
            if (host.dataset.autoClosingEnabled !== "false" && handleAutoClosing(input, event, host.dataset.filePath || "")) return;
            if (event.key === "Escape") {
                const popup = host.querySelector(".repository-editor-completions");
                if (popup && (!popup.hidden || host._completionTimer)) {
                    event.preventDefault();
                    closeEditorCompletions(host);
                }
                return;
            }
            if (!["Tab", "Enter", "ArrowUp", "ArrowDown", "Escape"].includes(event.key)) return;
            const popup = host.querySelector(".repository-editor-completions");
            if (!popup || popup.hidden) {
                if (event.key === "Tab") {
                    event.preventDefault();
                    const start = input.selectionStart;
                    const end = input.selectionEnd;
                    input.setRangeText("    ", start, end, "end");
                    input.dispatchEvent(new Event("input", { bubbles: true }));
                }
                return;
            }
            if (event.key === "Enter" && !popup.dataset.explicitSelection) {
                closeEditorCompletions(host);
                return;
            }
            event.preventDefault();
            window.codeBadgerEditor.handleCompletionKey(host, event.key, event.shiftKey);
        });
    },
    attachDiagnostics: function (host, dotNetReference) {
        const input = host?.querySelector(".repository-code-input");
        if (!input || !dotNetReference || input.dataset.diagnosticsAttached) return;
        input.dataset.diagnosticsAttached = "true";
        let timer = 0;
        let revision = 0;
        const check = () => {
            const currentRevision = ++host._diagnosticRevisionCounter;
            revision = currentRevision;
            host._diagnosticRevision = currentRevision;
            window.clearTimeout(timer);
            const filePath = host.dataset.filePath || "";
            host._diagnostics = [];
            dotNetReference.invokeMethodAsync("EditorDiagnosticInvalidated", filePath, currentRevision)
                .catch(error => console.error("Could not invalidate editor diagnostics.", error));
            timer = window.setTimeout(async () => {
                if (!host.isConnected) return;
                const source = input.value;
                const filePath = host.dataset.filePath || "";
                try {
                    if (["cs", "razor", "html", "htm", "js", "jsx", "mjs", "cjs", "ts", "tsx", "mts", "cts"].includes((filePath.split(".").pop() || "").toLowerCase())) {
                        await dotNetReference.invokeMethodAsync("EditorDiagnosticInput", filePath, source, currentRevision);
                        return;
                    }
                    const diagnostics = await analyzeEditorDiagnostics(source, filePath);
                    if (!host.isConnected || revision !== currentRevision || input.value !== source || host.dataset.filePath !== filePath) return;
                    host._diagnostics = diagnostics;
                    renderEditorHighlight(host, source);
                    await dotNetReference.invokeMethodAsync("UpdateDiagnostics", filePath, JSON.stringify(diagnostics));
                } catch (error) {
                    console.error("Could not update editor diagnostics.", error);
                }
            }, filePath.toLowerCase().endsWith(".razor") ? 1200 : 450);
        };
        input.addEventListener("input", check);
        host._diagnosticRevisionCounter ??= 0;
        host._requestDiagnostics = check;
        check();
    },
    applyLanguageDiagnostics: function (host, filePath, source, revision, diagnostics) {
        const input = host?.querySelector(".repository-code-input");
        if (!input || !host.isConnected || host.dataset.filePath !== filePath || input.value !== source || host._diagnosticRevision !== revision) return false;
        host._diagnostics = JSON.parse(diagnostics);
        renderEditorHighlight(host, source);
        return true;
    },
    refreshDiagnostics: function (host) { host?._requestDiagnostics?.(); },
    applyBasicDiagnostics: async function (host, filePath, source, revision) {
        const diagnostics = await analyzeEditorDiagnostics(source, filePath);
        if (!window.codeBadgerEditor.applyLanguageDiagnostics(host, filePath, source, revision, JSON.stringify(diagnostics))) return null;
        return JSON.stringify(diagnostics);
    },
    getBasicDiagnostics: async function (source, filePath) {
        return JSON.stringify(await analyzeEditorDiagnostics(source || "", filePath || ""));
    },
    goToDiagnostic: function (host, start, end) {
        const input = host?.querySelector(".repository-code-input");
        if (!input) return;
        input.focus();
        input.setSelectionRange(start, end);
        const lineHeight = parseFloat(getComputedStyle(input).lineHeight) || 20;
        const line = input.value.slice(0, start).split("\n").length - 1;
        input.scrollTop = Math.max(0, line * lineHeight - input.clientHeight / 2);
        window.codeBadgerEditor.syncScroll(host);
    },
    setFolderExpansion: function (host, action) {
        if (!host) return;
        host.querySelectorAll(".repository-editor-folder").forEach(folder => {
            const isExpanded = folder.getAttribute("aria-expanded") === "true";
            if ((action === "expand" && !isExpanded) || (action === "collapse" && isExpanded))
                folder.click();
        });
    },
    attachSettingsClickAway: function (anchor, content, dotNetReference) {
        if (!anchor || !dotNetReference || anchor.dataset.clickAwayAttached) return;
        anchor.dataset.clickAwayAttached = "true";
        const onPointerDown = event => {
            const path = event.composedPath?.() || [];
            const settingsSelector = ".repository-editor-settings-popover, .repository-editor-settings-paper, .repository-editor-settings-nav, .repository-editor-settings-select-popover";
            const targetInsidePopover = event.target?.closest?.(settingsSelector);
            const insideSettings = path.includes(anchor) || path.includes(content) ||
                path.some(node => node instanceof Element && node.matches?.(settingsSelector)) ||
                !!targetInsidePopover || anchor.contains(event.target) || !!content?.contains(event.target);
            if (!insideSettings)
                dotNetReference.invokeMethodAsync("CloseSettingsPopoverAsync");
        };
        document.addEventListener("pointerdown", onPointerDown, true);
        anchor._settingsClickAway = onPointerDown;
        anchor._settingsClickAwayReference = dotNetReference;
    },
    detachSettingsClickAway: function (anchor) {
        if (!anchor?._settingsClickAway) return;
        document.removeEventListener("pointerdown", anchor._settingsClickAway, true);
        delete anchor._settingsClickAway;
        delete anchor._settingsClickAwayReference;
        delete anchor.dataset.clickAwayAttached;
    },
    attachSearchClickAway: function (host, dotNetReference) {
        if (!host || !dotNetReference || host.dataset.searchClickAwayAttached) return;
        const onPointerDown = event => {
            if (!host.contains(event.target))
                dotNetReference.invokeMethodAsync("CloseSearchOnClickAwayAsync");
        };
        document.addEventListener("pointerdown", onPointerDown, true);
        host._searchClickAway = onPointerDown;
        host.dataset.searchClickAwayAttached = "true";
    },
    detachSearchClickAway: function () {
        document.querySelectorAll(".repository-editor-search-host").forEach(host => {
            if (host._searchClickAway)
                document.removeEventListener("pointerdown", host._searchClickAway, true);
            delete host._searchClickAway;
            delete host.dataset.searchClickAwayAttached;
        });
    },
    attachSearchShortcuts: function (dotNetReference, findEnabled, searchAllEnabled) {
        if (window._codeBadgerSearchShortcuts) {
            window.codeBadgerEditor.detachSearchShortcuts();
        }
        const onKeyDown = event => {
            if (!(event.metaKey || event.ctrlKey) || event.altKey || event.isComposing) return;
            if (event.key.toLowerCase() !== "f") return;
            if (event.shiftKey ? !searchAllEnabled : !findEnabled) return;
            event.preventDefault();
            event.stopPropagation();
            dotNetReference.invokeMethodAsync("OpenSearchShortcutAsync", event.shiftKey);
        };
        document.addEventListener("keydown", onKeyDown, true);
        window._codeBadgerSearchShortcuts = onKeyDown;
    },
    detachSearchShortcuts: function () {
        if (!window._codeBadgerSearchShortcuts) return;
        document.removeEventListener("keydown", window._codeBadgerSearchShortcuts, true);
        delete window._codeBadgerSearchShortcuts;
    },
    attachExplorerClipboardShortcuts: function (dotNetReference) {
        window.codeBadgerEditor.detachExplorerClipboardShortcuts();
        const onKeyDown = event => {
            if (!(event.metaKey || event.ctrlKey) || event.altKey || event.shiftKey || event.isComposing) return;
            const key = event.key.toLowerCase();
            if (!["x", "c", "v"].includes(key)) return;
            const active = document.activeElement;
            const entry = active?.closest?.("[data-editor-entry-path]");
            if (!entry || !active.closest(".repository-editor-tree")) return;
            event.preventDefault();
            event.stopPropagation();
            dotNetReference.invokeMethodAsync("ExplorerClipboardShortcutAsync", key,
                entry.dataset.editorEntryPath, entry.dataset.editorEntryDirectory === "true");
        };
        document.addEventListener("keydown", onKeyDown, true);
        window._codeBadgerExplorerClipboardShortcuts = onKeyDown;
    },
    detachExplorerClipboardShortcuts: function () {
        const handler = window._codeBadgerExplorerClipboardShortcuts;
        if (!handler) return;
        document.removeEventListener("keydown", handler, true);
        delete window._codeBadgerExplorerClipboardShortcuts;
    }
};

function handleAutoClosing(input, event, filePath) {
    if (event.isComposing || event.ctrlKey || event.metaKey || event.altKey || input.selectionStart !== input.selectionEnd)
        return false;

    const pairs = { "(": ")", "[": "]", "{": "}" };
    const character = event.key;
    const caret = input.selectionStart;
    const text = input.value;

    if (pairs[character]) {
        event.preventDefault();
        input.setRangeText(character + pairs[character], caret, caret, "end");
        input.setSelectionRange(caret + 1, caret + 1);
        input.dispatchEvent(new Event("input", { bubbles: true }));
        return true;
    }

    if ([")", "]", "}"].includes(character) && text[caret] === character) {
        event.preventDefault();
        input.setSelectionRange(caret + 1, caret + 1);
        return true;
    }

    if (character === "\"" || character === "'") {
        if (character === "'" && isRazorMarkupContext(text, caret, filePath)) return false;
        if (text[caret] === character) {
            event.preventDefault();
            input.setSelectionRange(caret + 1, caret + 1);
            return true;
        }
        event.preventDefault();
        input.setRangeText(character + character, caret, caret, "end");
        input.setSelectionRange(caret + 1, caret + 1);
        input.dispatchEvent(new Event("input", { bubbles: true }));
        return true;
    }

    if (character === ">" && isMarkupFile(filePath)) {
        const opening = text.slice(0, caret).match(/<([A-Za-z][\w:-]*)(?:\s[^<>]*)?$/);
        if (!opening || /\/$/.test(opening[0]) || isVoidHtmlElement(opening[1])) return false;
        const tagName = opening[1];
        event.preventDefault();
        const closing = `</${tagName}>`;
        input.setRangeText(`>${closing}`, caret, caret, "end");
        input.setSelectionRange(caret + 1, caret + 1);
        input.dispatchEvent(new Event("input", { bubbles: true }));
        return true;
    }

    return false;
}

function isMarkupFile(filePath) {
    return ["html", "htm", "razor"].includes((filePath.split(".").pop() || "").toLowerCase());
}

function isRazorMarkupContext(text, caret, filePath) {
    if ((filePath.split(".").pop() || "").toLowerCase() !== "razor") return false;
    const currentLine = text.slice(text.lastIndexOf("\n", caret - 1) + 1, caret);
    return /(?:^|\s)[\w:-]+\s*=\s*["']?[^"']*$/.test(currentLine) || /<[^>]*$/.test(currentLine);
}

function isVoidHtmlElement(tagName) {
    return new Set(["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"])
        .has(tagName.toLowerCase());
}

function updateEditorStatus(host, source) {
    const dirty = source !== (host.dataset.originalContent ?? "");
    const indicator = host.closest(".repository-editor-main")?.querySelector("[data-editor-unsaved]");
    const status = host.closest(".repository-editor-main")?.querySelector("[data-editor-status]");
    const lineCount = host.closest(".repository-editor-main")?.querySelector("[data-editor-line-count]");
    const saveButton = document.querySelector(".repository-editor-save-button");
    const activeTab = [...(host.closest(".repository-editor-main")?.querySelectorAll("[data-tab-path]") || [])]
        .find(tab => tab.dataset.tabPath === host.dataset.filePath);
    const tabIndicator = activeTab?.querySelector("[data-tab-unsaved]");
    if (tabIndicator) tabIndicator.hidden = !dirty;
    if (indicator) indicator.hidden = !dirty;
    if (status) status.textContent = dirty ? (host.dataset.unsavedLabel || "Unsaved changes") : (host.dataset.savedLabel || "All changes saved");
    if (lineCount) lineCount.textContent = String(Math.max(1, source.split("\n").length));
    if (saveButton) saveButton.disabled = !dirty || !host.dataset.filePath;
}

function updateGutter(gutter, source) {
    const lineCount = Math.max(1, source.split("\n").length);
    if (gutter.dataset.lineCount === String(lineCount)) return;
    gutter.innerHTML = Array.from({ length: lineCount }, (_, index) => `<span>${index + 1}</span>`).join("");
    gutter.dataset.lineCount = String(lineCount);
}

function scheduleEditorUpdate(host, input) {
    host._editorPendingSource = input.value;
    window.clearTimeout(host._editorUpdateTimer);
    // Patch just the changed text in the highlighted layer so existing colours stay
    // visible while the complete syntax highlighting is refreshed after typing.
    if (!patchEditorHighlight(host, input.value))
        renderEditorHighlight(host, input.value);
    host._editorUpdateTimer = window.setTimeout(() => {
        if (!host.isConnected) return;
        const source = host._editorPendingSource;
        const code = host.querySelector(".repository-code-highlight code");
        const gutter = host.querySelector(".repository-code-gutter code");
        if (code) renderEditorHighlight(host, source);
        if (gutter) updateGutter(gutter, source);
        window.codeBadgerEditor.syncScroll(host);
    }, 120);
}

function patchEditorHighlight(host, source) {
    const code = host.querySelector(".repository-code-highlight code");
    const previous = host._editorRenderedSource;
    if (!code || typeof previous !== "string") return false;
    if (previous === source) return true;

    let start = 0;
    const commonLength = Math.min(previous.length, source.length);
    while (start < commonLength && previous[start] === source[start]) start++;
    let oldEnd = previous.length;
    let newEnd = source.length;
    while (oldEnd > start && newEnd > start && previous[oldEnd - 1] === source[newEnd - 1]) {
        oldEnd--;
        newEnd--;
    }

    const walker = document.createTreeWalker(code, NodeFilter.SHOW_TEXT);
    let node;
    let offset = 0;
    let startNode = null, endNode = null, startOffset = 0, endOffset = 0;
    while ((node = walker.nextNode())) {
        const end = offset + node.length;
        if (!startNode && start < end) { startNode = node; startOffset = start - offset; }
        if (oldEnd <= end) {
            endNode = node;
            endOffset = oldEnd - offset;
            if (!startNode) { startNode = node; startOffset = start - offset; }
            break;
        }
        offset = end;
    }
    if (!startNode && previous.length === 0) {
        code.textContent = source;
        host._editorRenderedSource = source;
        return true;
    }
    if (!startNode || !endNode) return false;
    const range = document.createRange();
    range.setStart(startNode, startOffset);
    range.setEnd(endNode, endOffset);
    range.deleteContents();
    const inserted = source.slice(start, newEnd);
    if (inserted) range.insertNode(document.createTextNode(inserted));
    // Never leave text in the mirror that is absent from the textarea: even an
    // invisible trailing sentinel can appear as a character that cannot be deleted.
    if (code.textContent !== source) return false;
    host._editorRenderedSource = source;
    return true;
}

function renderEditorHighlight(host, source) {
    const code = host?.querySelector(".repository-code-highlight code");
    if (!code) return;
    const filePath = host.dataset.filePath || "";
    const queryLength = host._searchMatchLength || 0;
    const matches = host._searchMatches || [];
    let html = "";
    let last = 0;
    const diagnostics = (host._diagnostics || []).filter(item => item.End > item.Start && item.Start >= 0 && item.End <= source.length)
        .sort((left, right) => left.Start - right.Start);
    if (queryLength > 0 && matches.length) {
        matches.forEach((index, matchIndex) => {
            if (index < last || index + queryLength > source.length) return;
            html += renderDiagnosticSource(source.slice(last, index), last, diagnostics, filePath);
            const active = matchIndex === host._activeSearchMatch;
            html += `<mark class="repository-search-match${active ? " is-active" : ""}">${renderDiagnosticSource(source.slice(index, index + queryLength), index, diagnostics, filePath)}</mark>`;
            last = index + queryLength;
        });
    }
    html += renderDiagnosticSource(source.slice(last), last, diagnostics, filePath);
    code.innerHTML = html;
    host._editorRenderedSource = source;
}

function renderDiagnosticSource(source, offset, diagnostics, filePath) {
    let html = "";
    let cursor = offset;
    const end = offset + source.length;
    for (const diagnostic of diagnostics) {
        if (diagnostic.End <= cursor || diagnostic.Start >= end) continue;
        const start = Math.max(cursor, diagnostic.Start);
        const stop = Math.min(end, diagnostic.End);
        if (start > cursor) html += highlightSource(source.slice(cursor - offset, start - offset), filePath);
        html += `<span class="repository-code-diagnostic repository-code-diagnostic-${diagnostic.Severity || "error"}" title="${escapeAttribute(diagnostic.Message || "")}">${highlightSource(source.slice(start - offset, stop - offset), filePath)}</span>`;
        cursor = stop;
    }
    if (cursor < end) html += highlightSource(source.slice(cursor - offset), filePath);
    return html;
}

function findBasicDiagnostics(source, filePath) {
    const extension = (filePath.split(".").pop() || "").toLowerCase();
    if (!["cs", "razor", "html", "htm", "js", "jsx", "mjs", "cjs", "ts", "tsx", "mts", "cts"].includes(extension)) return [];
    // Razor mixes markup and C# (including generics, strings and expressions in
    // attributes). This lightweight scanner cannot reliably diagnose it; use a
    // Razor compiler or language server rather than reporting false errors.
    if (extension === "razor") return [];
    const isMarkup = ["html", "htm"].includes(extension);
    const diagnostics = [];
    const lineStarts = [0];
    for (let i = 0; i < source.length; i++)
        if (source.charCodeAt(i) === 10) lineStarts.push(i + 1);
    const add = (start, end, message, severity = "error") => {
        let low = 0, high = lineStarts.length;
        while (low + 1 < high) {
            const middle = (low + high) >>> 1;
            if (lineStarts[middle] <= start) low = middle;
            else high = middle;
        }
        diagnostics.push({ Start: start, End: Math.max(start + 1, end), Message: message, Severity: severity,
            Line: low + 1, Column: start - lineStarts[low] + 1 });
    };
    const stack = [];
    let quote = "";
    let quoteStart = -1;
    let verbatimString = false;
    let lineComment = false;
    let blockComment = false;
    let blockCommentStart = -1;
    for (let i = 0; i < source.length; i++) {
        const c = source[i];
        const next = source[i + 1];
        if (isMarkup) {
            if (c === "<" && source.startsWith("<!--", i)) {
                const close = source.indexOf("-->", i + 4);
                if (close < 0) { add(i, source.length, "Unterminated HTML comment."); break; }
                i = close + 2;
            } else if (c === "<" && (/[A-Za-z]/.test(next || "") || (next === "/" && /[A-Za-z]/.test(source[i + 2] || "")))) {
                let tagEnd = i + 1;
                let attributeQuote = "";
                for (; tagEnd < source.length; tagEnd++) {
                    const character = source[tagEnd];
                    if (attributeQuote) {
                        if (character === attributeQuote) attributeQuote = "";
                    } else if (character === '"' || character === "'") attributeQuote = character;
                    else if (character === ">") break;
                }
                if (tagEnd === source.length) tagEnd = -1;
                if (tagEnd < 0) { add(i, source.length, "Unterminated HTML tag."); break; }
                const openingTag = source.slice(i, tagEnd + 1);
                const tagName = openingTag.match(/^<\s*\/?\s*([A-Za-z][\w:-]*)/)?.[1];
                if (tagName && !/^<\s*\//.test(openingTag) && !/\/\s*>$/.test(openingTag) &&
                    !["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"].includes(tagName.toLowerCase()))
                    stack.push({ char: tagName.toLowerCase(), index: i });
                else if (tagName && /^<\s*\//.test(openingTag)) {
                    const opening = stack[stack.length - 1];
                    if (opening && opening.char === tagName.toLowerCase()) stack.pop();
                    else add(i, tagEnd + 1, `Unexpected closing tag '</${tagName}>'.`);
                }
                i = tagEnd;
                if (tagName && !/^<\s*\//.test(openingTag) && !/\/\s*>$/.test(openingTag) &&
                    ["script", "style"].includes(tagName.toLowerCase())) {
                    const close = new RegExp(`<\\/${tagName}\\s*>`, "ig");
                    close.lastIndex = i + 1;
                    const match = close.exec(source);
                    if (match) i = match.index - 1;
                    else break;
                }
            }
            continue;
        }
        if (lineComment) {
            if (c === "\n") lineComment = false;
            continue;
        }
        if (blockComment) {
            if (c === "*" && next === "/") { blockComment = false; i++; }
            continue;
        }
        if (quote) {
            if (verbatimString && c === "\"" && next === "\"") { i++; continue; }
            if (c === "\\") { i++; continue; }
            if (c === quote) { quote = ""; quoteStart = -1; verbatimString = false; continue; }
            if (c === "\n" && quote !== "`") {
                add(quoteStart, i, "Unterminated string literal.");
                quote = "";
                quoteStart = -1;
                verbatimString = false;
            }
            continue;
        }
        if (c === "/" && next === "/") { lineComment = true; i++; continue; }
        if (c === "/" && next === "*") { blockComment = true; blockCommentStart = i; i++; continue; }
        if (c === "\"" && extension === "cs") {
            let delimiterLength = 1;
            while (source[i + delimiterLength] === "\"") delimiterLength++;
            if (delimiterLength >= 3) {
                const delimiter = "\"".repeat(delimiterLength);
                const close = source.indexOf(delimiter, i + delimiterLength);
                if (close < 0) add(i, source.length, "Unterminated raw string literal.");
                else i = close + delimiterLength - 1;
                continue;
            }
        }
        if (["\"", "'", "`"].includes(c)) {
            quote = c;
            quoteStart = i;
            verbatimString = extension === "cs" && c === "\"" && /@\$?$/.test(source.slice(Math.max(0, i - 2), i));
            continue;
        }
        if (["(", "[", "{"].includes(c)) stack.push({ char: c, index: i });
        else if (")]}".includes(c)) {
            const expected = ({ ")": "(", "]": "[", "}": "{" })[c];
            const opening = stack.pop();
            if (!opening || opening.char !== expected) add(i, i + 1, `Unexpected closing '${c}'.`);
        }
    }
    if (quote && !isMarkup) add(quoteStart, source.length, "Unterminated string literal.");
    if (blockComment) add(blockCommentStart, Math.min(source.length, blockCommentStart + 2), "Unterminated block comment.");
    for (const opening of stack)
        add(opening.index, Math.min(source.length, opening.index + 1), isMarkup ? `Unclosed tag '<${opening.char}>'.` : `Unclosed '${opening.char}'.`);
    if (!isMarkup) {
        const incompleteAssignment = /(?:\b(?:const|let|var|int|string|bool|double|float|decimal)\s+[\w$]+\s*=\s*;|=\s*;)/g;
        for (const match of source.matchAll(incompleteAssignment)) {
            const equals = match.index + match[0].lastIndexOf("=");
            add(equals, equals + 1, "Expected an expression after '='.");
        }
    }
    if (extension === "cs") {
        const declaredNames = new Set();
        const declaration = /\b(?:var|bool|byte|char|decimal|double|float|int|long|object|sbyte|short|string|uint|ulong|ushort|Task(?:\s*<[^;{}]+>)?|[A-Z][\w.]*(?:\s*<[^;{}]+>)?)\s+([A-Za-z_]\w*)\s*(?=[=;,):({])/g;
        for (const match of source.matchAll(declaration)) declaredNames.add(match[1]);
        for (const match of source.matchAll(/\b(?:class|interface|struct|enum|record)\s+([A-Za-z_]\w*)/g)) declaredNames.add(match[1]);
        const reserved = new Set("if else while for foreach switch case return throw using lock fixed checked unchecked sizeof typeof nameof new this base true false null default is as await yield break continue do try catch finally get set init add remove where select from in out ref params public private protected internal static readonly const var void bool byte char decimal double float int long object sbyte short string uint ulong ushort dynamic".split(" "));
        const simpleCondition = /\bif\s*\(\s*([A-Za-z_]\w*)\s*\)/g;
        for (const match of source.matchAll(simpleCondition)) {
            const name = match[1];
            if (!reserved.has(name) && !declaredNames.has(name)) {
                const start = match.index + match[0].lastIndexOf(name);
                add(start, start + name.length, `Name '${name}' is not declared in this file.`);
            }
        }
        const bareIdentifier = /^\s*([A-Za-z_]\w*)\s*;?\s*$/gm;
        for (const match of source.matchAll(bareIdentifier)) {
            const name = match[1];
            if (reserved.has(name)) continue;
            const start = match.index + match[0].indexOf(name);
            add(start, start + name.length, `Invalid standalone identifier '${name}'.`);
        }
    }
    return diagnostics.sort((left, right) => left.Start - right.Start);
}

function highlightSource(source, filePath) {
    const extension = (filePath.split(".").pop() || "").toLowerCase();
    const markup = ["html", "htm", "razor"].includes(extension);
    const keywords = markup
        ? /^(?:async|await|class|const|else|export|extends|false|for|function|if|import|in|interface|let|new|null|private|public|return|static|this|true|typeof|var|void|while|yield|@code|@inject|@page|@using)$/
        : /^(?:abstract|as|async|await|bool|break|case|catch|char|class|const|continue|decimal|default|delegate|do|double|else|enum|event|export|extends|false|finally|float|for|foreach|function|get|if|implements|import|in|instanceof|int|interface|internal|is|let|long|namespace|new|null|of|override|package|params|private|protected|public|readonly|return|set|short|static|string|struct|switch|this|throw|true|try|typeof|using|var|void|while)$/;
    const token = /(\/\*[\s\S]*?\*\/|<!--[\s\S]*?-->|@\*[\s\S]*?\*@|\/\/[^\n]*|#[^\n]*|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`|<\/?[A-Za-z][^<>]*?>|\b\d+(?:\.\d+)?\b|@?[A-Za-z_$][\w$@]*)/g;
    let result = "";
    let last = 0;
    for (const match of source.matchAll(token)) {
        const value = match[0];
        result += escapeHtml(source.slice(last, match.index));
        let kind = "";
        if (/^(?:\/\*|\/\/|<!--|@\*)/.test(value) || (value.startsWith("#") && !markup)) kind = "comment";
        else if (/^["'`]/.test(value)) kind = "string";
        else if (/^<\/?[A-Za-z]/.test(value)) kind = "tag";
        else if (/^\d/.test(value)) kind = "number";
        else if (keywords.test(value)) kind = "keyword";
        else if (/^[A-Z]/.test(value)) kind = "type";
        result += kind ? `<span class="syntax-${kind}">${escapeHtml(value)}</span>` : escapeHtml(value);
        last = match.index + value.length;
    }
    return result + escapeHtml(source.slice(last));
}

function escapeHtml(value) {
    return value.replace(/[&<>"']/g, character => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[character]));
}

function closeEditorCompletions(host) {
    window.clearTimeout(host._completionTimer);
    host._completionTimer = 0;
    const popup = host.querySelector(".repository-editor-completions");
    if (popup) popup.hidden = true;
}

function scheduleEditorCompletions(host, input) {
    closeEditorCompletions(host);
    if (host.dataset.intelliSenseEnabled === "false") return;
    host._completionTimer = window.setTimeout(() => {
        host._completionTimer = 0;
        if (!host.isConnected || document.activeElement !== input) return;
        updateCompletions(host, input, (host.dataset.filePath || "").split(".").pop() || "");
    }, 350);
}

function updateCompletions(host, input, extension, explicit = false) {
    const popup = host.querySelector(".repository-editor-completions");
    if (!popup) return;
    const caret = input.selectionStart;
    if (input.selectionEnd !== caret) { popup.hidden = true; return; }
    const preceding = input.value.slice(0, caret);
    const tokenMatch = preceding.match(/([\w@.]+)$/);
    if (!tokenMatch) {
        popup.hidden = true;
        return;
    }
    const token = tokenMatch[1];
    const lowerExtension = extension.toLowerCase();
    const razor = lowerExtension === "razor";
    const supported = ["cs", "razor"].includes(lowerExtension);
    if (!supported || host.dataset.intelliSenseEnabled === "false" || (!explicit && token.replace(/^@/, "").length < 2)) {
        popup.hidden = true;
        return;
    }

    const keywords = "abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach get if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly ref return sbyte sealed set short sizeof static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void while".split(" ").map(label => ({ label, kind: "keyword" }));
    const types = "Action Array DateTime Dictionary Exception Guid HashSet IEnumerable List Math Object Random String StringBuilder Task TimeSpan Tuple ValueTask".split(" ").map(label => ({ label, kind: "type" }));
    const razorItems = ["page", "using", "inject", "code", "functions", "if", "foreach", "for", "switch", "inherits", "implements", "attribute", "typeparam", "bind", "onclick", "oninput"].map(label => ({ label: "@" + label, insert: "@" + label, kind: "Razor" }));
    const source = razor ? [...razorItems, ...keywords, ...types] : [...keywords, ...types];
    const candidates = source.filter(item => item.label.toLowerCase().startsWith(token.toLowerCase()) && item.label !== token);
    const unique = [...new Map(candidates.map(item => [item.label, item])).values()].slice(0, 40);
    if (!unique.length) {
        popup.hidden = true;
        return;
    }

    popup.dataset.activeIndex = "0";
    delete popup.dataset.explicitSelection;
    popup.innerHTML = unique.map((item, index) => `<div class="repository-editor-completion${index === 0 ? " is-active" : ""}" role="option" data-label="${escapeAttribute(item.label)}" data-insert="${escapeAttribute(item.insert || item.label)}"><span>${escapeHtml(item.label)}</span><span class="repository-editor-completion-kind">${escapeHtml(item.kind)}</span></div>`).join("");
    popup.hidden = false;
    const lineHeight = parseFloat(getComputedStyle(input).lineHeight) || 20;
    const characterWidth = parseFloat(getComputedStyle(input).fontSize) * 0.6 || 7.8;
    const lines = preceding.split("\n");
    const row = lines.length - 1;
    const column = lines[lines.length - 1].length;
    popup.style.top = `${12 + row * lineHeight - input.scrollTop + lineHeight}px`;
    popup.style.left = `${59 + Math.min(column, 45) * characterWidth - input.scrollLeft}px`;
}

function escapeAttribute(value) {
    return escapeHtml(value);
}
