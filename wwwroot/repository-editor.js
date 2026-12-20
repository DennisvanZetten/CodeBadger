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
        if (!host?.isConnected) return false;
        const code = host.querySelector(".repository-code-highlight code");
        const gutter = host.querySelector(".repository-code-gutter code");
        const input = host.querySelector(".repository-code-input");
        if (!code || !gutter || !input) return false;

        input.value = source;
        // Browsers normalize textarea line endings to LF. Keep the visible layer
        // and the textarea's character offsets identical for CRLF source files.
        const editorSource = input.value;
        host.dataset.filePath = filePath;
        host._diagnostics = [];
        renderEditorHighlight(host, editorSource);
        window.codeBadgerEditor.setOptions(host, options || {});
        const lineCount = Math.max(1, editorSource.split("\n").length);
        gutter.innerHTML = Array.from({ length: lineCount }, (_, index) => `<span>${index + 1}</span>`).join("");
        host.dataset.originalContent = normalizeEditorLineEndings(originalSource ?? source);
        host._requestDiagnostics?.();
        updateEditorStatus(host, editorSource);
        gutter.parentElement.scrollTop = input.scrollTop;
        code.parentElement.scrollTop = input.scrollTop;
        code.parentElement.scrollLeft = input.scrollLeft;
        return true;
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
    getMarkdownPreviewText: function (host) {
        const preview = host?.querySelector(".markdown-content") ?? host;
        return preview?.textContent ?? "";
    },
    setMarkdownSearchHighlights: function (host, matches, activeIndex, length) {
        const preview = host?.querySelector(".markdown-content") ?? host;
        if (!preview) return;
        preview.querySelectorAll("mark.repository-search-match").forEach(mark => mark.replaceWith(...mark.childNodes));
        preview.normalize();
        if (!length || !matches?.length) return;

        const nodes = [];
        const walker = document.createTreeWalker(preview, NodeFilter.SHOW_TEXT);
        let node;
        let fullText = "";
        let position = 0;
        while ((node = walker.nextNode())) {
            const value = node.nodeValue ?? "";
            if (!value.length) continue;
            nodes.push({ node, start: position, end: position + value.length });
            fullText += value;
            position += value.length;
        }

        for (let matchIndex = matches.length - 1; matchIndex >= 0; matchIndex--) {
            const start = matches[matchIndex];
            const end = start + length;
            if (start < 0 || end > fullText.length) continue;
            const first = nodes.find(item => start >= item.start && start < item.end);
            const last = nodes.find(item => end > item.start && end <= item.end);
            if (!first || !last) continue;
            const range = document.createRange();
            range.setStart(first.node, start - first.start);
            range.setEnd(last.node, end - last.start);
            const mark = document.createElement("mark");
            mark.className = `repository-search-match${matchIndex === activeIndex ? " is-active" : ""}`;
            mark.append(range.extractContents());
            range.insertNode(mark);
        }
    },
    goToMarkdownSearchResult: function (host, index, length) {
        const preview = host?.querySelector(".markdown-content") ?? host;
        if (!preview) return;
        const activeMark = preview.querySelector("mark.repository-search-match.is-active");
        if (activeMark) {
            activeMark.scrollIntoView({ block: "center", inline: "nearest" });
            return;
        }
        const walker = document.createTreeWalker(preview, NodeFilter.SHOW_TEXT);
        let node;
        let position = 0;
        while ((node = walker.nextNode())) {
            const value = node.nodeValue ?? "";
            if (index >= position && index < position + value.length) {
                const range = document.createRange();
                range.setStart(node, index - position);
                range.setEnd(node, Math.min(value.length, index - position + length));
                const rect = range.getBoundingClientRect();
                const container = preview.closest(".repository-editor-markdown-preview");
                if (container && rect.height)
                    container.scrollTop += rect.top - container.getBoundingClientRect().top - container.clientHeight / 2;
                return;
            }
            position += value.length;
        }
    },
    setContent: function (host, content) {
        const input = host?.querySelector(".repository-code-input");
        if (!input) return;
        const start = input.selectionStart;
        const end = input.selectionEnd;
        input.value = content ?? "";
        input.dispatchEvent(new Event("input", { bubbles: true }));
        input.setSelectionRange(Math.min(start, input.value.length), Math.min(end, input.value.length));
        window.codeBadgerEditor.syncScroll(host);
    },
    replaceTextRange: function (host, start, length, replacement) {
        const input = host?.querySelector(".repository-code-input");
        if (!input) return;
        input.focus();
        input.setRangeText(replacement ?? "", start, start + length, "end");
        input.dispatchEvent(new Event("input", { bubbles: true }));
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
    attachReferenceColumnResize: function (splitter, table, dotNetReference) {
        if (!splitter || !table || !dotNetReference || splitter._referenceResizeAttached) return;
        splitter._referenceResizeAttached = true;
        let pointerId = null;
        let width = 0;
        const setWidth = value => {
            width = Math.round(Math.max(120, Math.min(900, table.clientWidth * 0.7, value)));
            table.style.setProperty("--reference-file-width", `${width}px`);
            splitter.setAttribute("aria-valuenow", String(width));
        };
        const move = event => {
            if (event.pointerId !== pointerId) return;
            event.preventDefault();
            setWidth(event.clientX - table.getBoundingClientRect().left);
        };
        const finish = event => {
            if (pointerId === null || (event?.pointerId != null && event.pointerId !== pointerId)) return;
            const commit = event?.type === "pointerup" && splitter.isConnected;
            pointerId = null;
            document.body.classList.remove("repository-editor-resizing-x");
            document.removeEventListener("pointermove", move, true);
            document.removeEventListener("pointerup", finish, true);
            document.removeEventListener("pointercancel", finish, true);
            if (commit) dotNetReference.invokeMethodAsync("SetReferenceFileWidth", width).catch(() => {});
        };
        splitter.addEventListener("pointerdown", event => {
            if (event.button !== 0) return;
            event.preventDefault();
            pointerId = event.pointerId;
            width = parseFloat(getComputedStyle(table).getPropertyValue("--reference-file-width")) || 300;
            document.body.classList.add("repository-editor-resizing-x");
            document.addEventListener("pointermove", move, true);
            document.addEventListener("pointerup", finish, true);
            document.addEventListener("pointercancel", finish, true);
        });
        splitter.addEventListener("keydown", event => {
            const current = parseFloat(getComputedStyle(table).getPropertyValue("--reference-file-width")) || 300;
            if (event.key === "ArrowLeft") setWidth(current - 20);
            else if (event.key === "ArrowRight") setWidth(current + 20);
            else if (event.key === "Home") setWidth(120);
            else if (event.key === "End") setWidth(900);
            else return;
            event.preventDefault();
            dotNetReference.invokeMethodAsync("SetReferenceFileWidth", width).catch(() => {});
        });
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
    clearSearchResultsList: function (host) {
        host?.querySelector(":scope > .repository-editor-search-results-list")?.replaceChildren();
    },
    attachSearchResultColumnResize: function (host, dotNetReference, initialWidth) {
        if (!host || !dotNetReference || host._searchResultResizeAttached) return;
        host._searchResultResizeAttached = true;
        host.style.setProperty("--search-file-width", `${initialWidth || 180}px`);
        let pointerId = null;
        let width = initialWidth || 180;
        const setWidth = value => {
            const list = host.querySelector(".repository-editor-search-results-list");
            const maxWidth = Math.min(900, (list?.clientWidth || host.clientWidth) * 0.7);
            width = Math.round(Math.max(120, Math.min(maxWidth, value)));
            host.style.setProperty("--search-file-width", `${width}px`);
            list?.style.setProperty("--search-file-width", `${width}px`);
            list?.querySelector(".repository-editor-search-result-heading")?.style.setProperty("--search-file-width", `${width}px`);
            const splitter = host.querySelector(".repository-editor-search-result-resizer");
            splitter?.setAttribute("aria-valuenow", String(width));
        };
        const move = event => {
            if (event.pointerId !== pointerId) return;
            event.preventDefault();
            const list = host.querySelector(".repository-editor-search-results-list");
            if (!list) return;
            setWidth(event.clientX - list.getBoundingClientRect().left);
        };
        const finish = event => {
            if (pointerId === null || (event?.pointerId != null && event.pointerId !== pointerId)) return;
            const commit = event?.type === "pointerup" && host.isConnected;
            pointerId = null;
            document.body.classList.remove("repository-editor-resizing-x");
            document.removeEventListener("pointermove", move, true);
            document.removeEventListener("pointerup", finish, true);
            document.removeEventListener("pointercancel", finish, true);
            if (commit) dotNetReference.invokeMethodAsync("SetSearchResultFileWidth", width).catch(() => {});
        };
        host.addEventListener("pointerdown", event => {
            if (!(event.target instanceof Element) || !event.target.closest(".repository-editor-search-result-resizer") || event.button !== 0) return;
            event.preventDefault();
            pointerId = event.pointerId;
            width = parseFloat(getComputedStyle(host).getPropertyValue("--search-file-width")) || 180;
            document.body.classList.add("repository-editor-resizing-x");
            document.addEventListener("pointermove", move, true);
            document.addEventListener("pointerup", finish, true);
            document.addEventListener("pointercancel", finish, true);
        });
        host.addEventListener("keydown", event => {
            if (!(event.target instanceof Element) || !event.target.closest(".repository-editor-search-result-resizer")) return;
            const current = parseFloat(getComputedStyle(host).getPropertyValue("--search-file-width")) || 180;
            if (event.key === "ArrowLeft") setWidth(current - 20);
            else if (event.key === "ArrowRight") setWidth(current + 20);
            else if (event.key === "Home") setWidth(120);
            else if (event.key === "End") setWidth(900);
            else return;
            event.preventDefault();
            dotNetReference.invokeMethodAsync("SetSearchResultFileWidth", width).catch(() => {});
        });
    },
    updateSearchResultsList: function (host, results, query, dotNetReference, fileWidth, fileLabel, contentLabel, lineLabel, resizeLabel) {
        if (!host || !Array.isArray(results)) return;
        let list = host.querySelector(":scope > .repository-editor-search-results-list");
        if (!list) {
            host.replaceChildren();
            list = document.createElement("div");
            list.className = "repository-editor-search-results-list";
            host.append(list);
        }
        list.style.setProperty("--search-file-width", `${fileWidth || 180}px`);
        if (!list.__searchResultClickHandler && dotNetReference) {
            list.__searchResultClickHandler = event => {
                const result = event.target.closest(".repository-editor-search-result");
                if (!result || !list.contains(result)) return;
                event.preventDefault();
                dotNetReference.invokeMethodAsync("OpenSearchResultFromIndexAsync", Number(result.dataset.searchResultIndex));
            };
            list.addEventListener("click", list.__searchResultClickHandler);
        }

        const fragment = document.createDocumentFragment();
        const heading = document.createElement("div");
        heading.className = "repository-editor-search-result-heading";
        heading.setAttribute("role", "row");
        heading.style.setProperty("--search-file-width", `${fileWidth || 180}px`);
        const file = document.createElement("span");
        file.setAttribute("role", "columnheader");
        file.textContent = fileLabel;
        const resizer = document.createElement("div");
        resizer.className = "repository-editor-search-result-resizer";
        resizer.setAttribute("role", "separator");
        resizer.setAttribute("aria-orientation", "vertical");
        resizer.setAttribute("aria-label", resizeLabel);
        resizer.setAttribute("aria-valuemin", "120");
        resizer.setAttribute("aria-valuemax", "900");
        resizer.setAttribute("aria-valuenow", String(fileWidth || 180));
        resizer.tabIndex = 0;
        const content = document.createElement("span");
        content.setAttribute("role", "columnheader");
        content.textContent = contentLabel;
        const lineHeading = document.createElement("span");
        lineHeading.setAttribute("role", "columnheader");
        lineHeading.textContent = lineLabel;
        heading.append(file, resizer, content, lineHeading);
        fragment.append(heading);
        for (const [index, result] of results.entries()) {
            const button = document.createElement("button");
            button.type = "button";
            button.className = "repository-editor-search-result";
            button.dataset.searchResultIndex = String(index);
            button.dataset.searchResultPath = result.relativePath;
            button.dataset.searchResultPosition = String(result.index);

            const location = document.createElement("span");
            location.className = "repository-editor-search-result-location";
            location.title = result.relativePath;
            location.textContent = result.relativePath;

            const line = document.createElement("span");
            line.className = "repository-editor-search-result-line";
            line.textContent = String(result.line);

            const snippet = document.createElement("code");
            snippet.className = "repository-editor-search-result-snippet";
            const column = Math.max(0, Math.min(result.column || 0, result.snippet.length));
            const before = document.createElement("span");
            before.className = "repository-editor-search-context";
            before.textContent = result.snippet.slice(0, column);
            const hit = document.createElement("mark");
            hit.className = "repository-editor-search-hit";
            hit.textContent = result.snippet.slice(column, column + query.length);
            const afterStart = Math.min(result.snippet.length, column + query.length);
            const afterEnd = Math.min(result.snippet.length, afterStart + 140);
            const after = document.createElement("span");
            after.className = "repository-editor-search-context";
            after.textContent = result.snippet.slice(afterStart, afterEnd) + (afterEnd < result.snippet.length ? "…" : "");
            snippet.append(before, hit, after);
            const spacer = document.createElement("span");
            spacer.setAttribute("aria-hidden", "true");
            button.append(location, spacer, snippet, line);
            fragment.append(button);
        }
        const scrollTop = list.scrollTop;
        list.replaceChildren(fragment);
        list.scrollTop = scrollTop;
    },
    setSearchHighlights: function (host, matches, activeIndex, length) {
        if (!host) return;
        host._searchMatches = matches || [];
        host._activeSearchMatch = activeIndex;
        host._searchMatchLength = length || 0;
        renderEditorHighlight(host, host.querySelector(".repository-code-input")?.value ?? "");
    },
    focusInput: function (host) { host?.querySelector(".repository-code-input")?.focus(); },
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
        host.dataset.originalContent = normalizeEditorLineEndings(content);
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
        // Scrolling (including automatic caret scrolling) must move both layers
        // in the same browser event, not after a round trip through Blazor.
        input.addEventListener("scroll", () => window.codeBadgerEditor.syncScroll(host));
        input.addEventListener("input", event => {
            scheduleEditorUpdate(host, input);
            window.codeBadgerEditor.syncScroll(host);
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
    attachPaneSplitter: function (splitter, dotNetReference, initialRatio) {
        if (!splitter || !dotNetReference) return;
        const layout = splitter.closest(".repository-editor-editors");
        if (!layout) return;
        const axis = splitter.classList.contains("is-vertical") ? "x" : "y";
        splitter._editorPaneSplitterCleanup?.();
        const move = event => {
            if (!splitter.isConnected || splitter.getClientRects().length === 0) { finish(); return; }
            const bounds = layout.getBoundingClientRect();
            const size = axis === "x" ? bounds.width : bounds.height;
            if (!size) return;
            const offset = axis === "x" ? event.clientX - bounds.left : event.clientY - bounds.top;
            const ratio = Math.max(20, Math.min(80, Math.round(offset / size * 100)));
            layout.style.setProperty("--repository-editor-split-ratio", `${ratio}%`);
            splitter.setAttribute("aria-valuenow", String(ratio));
            splitter._editorPaneRatio = ratio;
        };
        const finish = () => {
            document.removeEventListener("pointermove", move);
            document.removeEventListener("pointerup", finish);
            document.removeEventListener("pointercancel", finish);
            document.body.classList.remove(axis === "x" ? "repository-editor-resizing-x" : "repository-editor-resizing-y");
            if (splitter._editorPaneRatio !== undefined) {
                dotNetReference.invokeMethodAsync("SetEditorSplitRatio", splitter._editorPaneRatio).catch(() => {});
                delete splitter._editorPaneRatio;
            }
        };
        const start = event => {
            if (event.button !== 0) return;
            event.preventDefault();
            splitter.setPointerCapture?.(event.pointerId);
            document.addEventListener("pointermove", move);
            document.addEventListener("pointerup", finish, { once: true });
            document.addEventListener("pointercancel", finish, { once: true });
            document.body.classList.add(axis === "x" ? "repository-editor-resizing-x" : "repository-editor-resizing-y");
        };
        const keydown = event => {
            if (!["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown"].includes(event.key)) return;
            event.preventDefault();
            const current = Number.parseFloat(layout.style.getPropertyValue("--repository-editor-split-ratio")) || initialRatio || 50;
            const delta = ["ArrowRight", "ArrowDown"].includes(event.key) ? 5 : -5;
            const ratio = Math.max(20, Math.min(80, current + delta));
            layout.style.setProperty("--repository-editor-split-ratio", `${ratio}%`);
            splitter.setAttribute("aria-valuenow", String(ratio));
            dotNetReference.invokeMethodAsync("SetEditorSplitRatio", ratio).catch(() => {});
        };
        splitter.addEventListener("pointerdown", start);
        splitter.addEventListener("keydown", keydown);
        splitter.dataset.splitterAttached = "true";
        splitter._editorPaneSplitterAxis = axis;
        splitter._editorPaneSplitterCleanup = () => {
            finish();
            splitter.removeEventListener("pointerdown", start);
            splitter.removeEventListener("keydown", keydown);
            delete splitter.dataset.splitterAttached;
            delete splitter._editorPaneSplitterAxis;
            delete splitter._editorPaneSplitterCleanup;
        };
    },
    detachPaneSplitter: function (splitter) { splitter?._editorPaneSplitterCleanup?.(); },
    attachSettingsClickAway: function (anchor, content, dotNetReference) {
        if (!anchor || !dotNetReference || anchor.dataset.clickAwayAttached) return;
        anchor.dataset.clickAwayAttached = "true";
        const onPointerDown = event => {
            if (!anchor.isConnected || anchor.getClientRects().length === 0) return;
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
            if (!host.isConnected || host.getClientRects().length === 0) return;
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
    attachSearchShortcuts: function (dotNetReference, findEnabled, searchAllEnabled, host = window) {
        window.codeBadgerEditor.detachSearchShortcuts(host);
        const onKeyDown = event => {
            if (host !== window && (!host.isConnected || host.getClientRects().length === 0)) return;
            if (!(event.metaKey || event.ctrlKey) || event.altKey || event.isComposing) return;
            if (event.key.toLowerCase() !== "f") return;
            if (event.shiftKey ? !searchAllEnabled : !findEnabled) return;
            event.preventDefault();
            event.stopPropagation();
            dotNetReference.invokeMethodAsync("OpenSearchShortcutAsync", event.shiftKey);
        };
        document.addEventListener("keydown", onKeyDown, true);
        host._codeBadgerSearchShortcuts = onKeyDown;
    },
    detachSearchShortcuts: function (host = window) {
        if (!host._codeBadgerSearchShortcuts) return;
        document.removeEventListener("keydown", host._codeBadgerSearchShortcuts, true);
        delete host._codeBadgerSearchShortcuts;
    },
    attachSaveShortcuts: function (dotNetReference, host = window) {
        if (!dotNetReference || host._codeBadgerSaveShortcuts) return;
        const onKeyDown = event => {
            if (host !== window && (!host.isConnected || !host.contains(event.target))) return;
            if (!(event.metaKey || event.ctrlKey) || event.altKey || event.isComposing || event.key.toLowerCase() !== "s") return;
            event.preventDefault();
            event.stopPropagation();
            dotNetReference.invokeMethodAsync("SaveFromShortcutAsync", event.shiftKey)
                .catch(error => console.error("Could not save editor files from keyboard shortcut.", error));
        };
        document.addEventListener("keydown", onKeyDown, true);
        host._codeBadgerSaveShortcuts = onKeyDown;
    },
    detachSaveShortcuts: function (host = window) {
        if (!host._codeBadgerSaveShortcuts) return;
        document.removeEventListener("keydown", host._codeBadgerSaveShortcuts, true);
        delete host._codeBadgerSaveShortcuts;
    },
    attachExplorerClipboardShortcuts: function (dotNetReference, host = window) {
        window.codeBadgerEditor.detachExplorerClipboardShortcuts(host);
        const onKeyDown = event => {
            if (host !== window && (!host.isConnected || host.getClientRects().length === 0 || !host.contains(event.target))) return;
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
        host._codeBadgerExplorerClipboardShortcuts = onKeyDown;
    },
    detachExplorerClipboardShortcuts: function (host = window) {
        const handler = host._codeBadgerExplorerClipboardShortcuts;
        if (!handler) return;
        document.removeEventListener("keydown", handler, true);
        delete host._codeBadgerExplorerClipboardShortcuts;
    }
};

function normalizeEditorLineEndings(source) {
    return source.replace(/\r\n?/g, "\n");
}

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
    const pane = host.closest(".repository-editor-split-pane, .repository-editor-file-view");
    const indicator = pane?.querySelector("[data-editor-unsaved]");
    const status = host.closest(".repository-editor-main")?.querySelector(".repository-editor-statusbar [data-editor-status]");
    const lineCount = host.closest(".repository-editor-main")?.querySelector("[data-editor-line-count]");
    const saveButton = host.closest(".repository-editor-split-pane")
        ? pane.querySelector(".repository-editor-split-save")
        : pane?.querySelector(".repository-editor-pane-save") || document.querySelector(".repository-editor-save-button");
    const activeTab = [...(host.closest(".repository-editor-main")?.querySelectorAll("[data-tab-path]") || [])]
        .find(tab => tab.dataset.tabPath === host.dataset.filePath);
    const tabIndicator = activeTab?.querySelector("[data-tab-unsaved]");
    const splitTab = [...(host.closest(".repository-editor-main")?.querySelectorAll(".repository-editor-split-tab-strip [data-tab-path]") || [])]
        .find(tab => tab.dataset.tabPath === host.dataset.filePath);
    const splitTabIndicator = splitTab?.querySelector("[data-tab-unsaved]");
    if (tabIndicator) tabIndicator.hidden = !dirty;
    if (splitTabIndicator) splitTabIndicator.hidden = !dirty;
    const layout = host.closest(".repository-editor-editors");
    const activePath = layout?.dataset.activePath;
    if (layout?.querySelector(".repository-editor-split-pane") && activePath === host.dataset.filePath) {
        const siblingEditor = layout.querySelector(".repository-editor-file-view .repository-code-editor");
        const siblingInput = siblingEditor?.querySelector(".repository-code-input");
        if (siblingInput) {
            const siblingDirty = siblingInput.value !== (siblingEditor.dataset.originalContent ?? "");
            const siblingTab = [...(host.closest(".repository-editor-main")?.querySelectorAll("[data-tab-path]") || [])]
                .find(tab => tab.dataset.tabPath === siblingEditor.dataset.filePath);
            const siblingIndicator = siblingTab?.querySelector("[data-tab-unsaved]");
            if (siblingIndicator) siblingIndicator.hidden = !siblingDirty;
        }
    }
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
    // The textarea text is transparent and the highlighted layer is what the user
    // sees. Update it synchronously on every edit so its text positions always
    // match the textarea's selection and caret (incremental DOM range patches can
    // drift when edits cross syntax-highlight spans).
    renderEditorHighlight(host, input.value);
    host._editorUpdateTimer = window.setTimeout(() => {
        if (!host.isConnected) return;
        const source = host._editorPendingSource;
        const gutter = host.querySelector(".repository-code-gutter code");
        if (gutter) updateGutter(gutter, source);
        window.codeBadgerEditor.syncScroll(host);
    }, 120);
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
    // Rebuilding the mirror can clamp its scroll position, especially at EOF.
    window.codeBadgerEditor.syncScroll(host);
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
        const enumBodies = [...source.matchAll(/\benum\s+[A-Za-z_]\w*(?:\s*:\s*[\w.]+)?\s*\{([\s\S]*?)\}/g)]
            .map(match => [match.index + match[0].indexOf("{") + 1, match.index + match[0].length - 1]);
        for (const match of source.matchAll(bareIdentifier)) {
            const position = match.index + match[0].indexOf(match[1]);
            if (enumBodies.some(([start, end]) => position >= start && position < end)) continue;
            const name = match[1];
            if (reserved.has(name)) continue;
            add(position, position + name.length, `Invalid standalone identifier '${name}'.`);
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
