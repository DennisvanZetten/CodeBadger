window.codeBadgerEditor = {
    render: function (host, source, filePath, originalSource, options) {
        if (!host) return;
        const code = host.querySelector(".repository-code-highlight code");
        const gutter = host.querySelector(".repository-code-gutter code");
        const input = host.querySelector(".repository-code-input");
        if (!code || !gutter || !input) return;

        input.value = source;
        const extension = (filePath.split(".").pop() || "").toLowerCase();
        const markup = ["html", "htm", "razor"].includes(extension);
        const keywords = markup
            ? /^(?:async|await|class|const|else|export|extends|false|for|function|if|import|in|interface|let|new|null|private|public|return|static|this|true|typeof|var|void|while|yield|@code|@inject|@page|@using)$/
            : /^(?:abstract|as|async|await|bool|break|case|catch|char|class|const|continue|decimal|default|delegate|do|double|else|enum|event|export|extends|false|final|finally|float|for|foreach|function|get|if|implements|import|in|instanceof|int|interface|internal|is|let|long|namespace|new|null|of|override|package|params|private|protected|public|readonly|return|set|short|static|string|struct|switch|this|throw|true|try|typeof|using|var|void|while)$/;
        const token = /(\/\*[\s\S]*?\*\/|<!--[\s\S]*?-->|@\*[\s\S]*?\*@|\/\/[^\n]*|#[^\n]*|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`|<\/?[A-Za-z][^<>]*?>|\b\d+(?:\.\d+)?\b|@?[A-Za-z_$][\w$@]*)/g;
        const escape = text => text.replace(/[&<>"']/g, character => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[character]));
        let result = "";
        let last = 0;
        for (const match of source.matchAll(token)) {
            const value = match[0];
            result += escape(source.slice(last, match.index));
            let kind = "";
            if (/^(?:\/\*|\/\/|<!--|@\*)/.test(value) || (value.startsWith("#") && !markup)) kind = "comment";
            else if (/^["'`]/.test(value)) kind = "string";
            else if (/^<\/?[A-Za-z]/.test(value)) kind = "tag";
            else if (/^\d/.test(value)) kind = "number";
            else if (keywords.test(value)) kind = "keyword";
            else if (/^[A-Z]/.test(value)) kind = "type";
            result += kind ? `<span class="syntax-${kind}">${escape(value)}</span>` : escape(value);
            last = match.index + value.length;
        }
        result += escape(source.slice(last));
        host.dataset.filePath = filePath;
        renderEditorHighlight(host, source);
        window.codeBadgerEditor.setOptions(host, options || {});
        updateCompletions(host, input, extension);
        const lineCount = Math.max(1, source.split("\n").length);
        gutter.innerHTML = Array.from({ length: lineCount }, (_, index) => `<span>${index + 1}</span>`).join("");
        host.dataset.originalContent = originalSource ?? source;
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
        if (input) updateCompletions(host, input, (host.dataset.filePath || "").split(".").pop() || "");
    },
    handleCompletionKey: function (host, key, shiftKey) {
        const input = host?.querySelector(".repository-code-input");
        const popup = host?.querySelector(".repository-editor-completions");
        if (!input || !popup || popup.hidden) return;
        const items = [...popup.querySelectorAll(".repository-editor-completion")];
        if (!items.length) return;
        let active = Number(popup.dataset.activeIndex || 0);
        if (key === "Escape") {
            popup.hidden = true;
            return;
        }
        if (key === "ArrowDown" || key === "ArrowUp") {
            active = (active + (key === "ArrowDown" ? 1 : -1) + items.length) % items.length;
            popup.dataset.activeIndex = String(active);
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
            popup.hidden = true;
        }
    },
    attachCompletionKeys: function (host) {
        const input = host?.querySelector(".repository-code-input");
        if (!input || input.dataset.completionKeysAttached) return;
        input.dataset.completionKeysAttached = "true";
        input.addEventListener("input", () => {
            scheduleEditorUpdate(host, input);
            updateEditorStatus(host, input.value);
            updateCompletions(host, input, (host.dataset.filePath || "").split(".").pop() || "");
        });
        input.addEventListener("keydown", event => {
            if (host.dataset.autoClosingEnabled !== "false" && handleAutoClosing(input, event, host.dataset.filePath || "")) return;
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
            event.preventDefault();
            window.codeBadgerEditor.handleCompletionKey(host, event.key, event.shiftKey);
        });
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
    if (host._editorUpdateScheduled) return;
    host._editorUpdateScheduled = true;
    requestAnimationFrame(() => {
        host._editorUpdateScheduled = false;
        const source = host._editorPendingSource;
        const code = host.querySelector(".repository-code-highlight code");
        const gutter = host.querySelector(".repository-code-gutter code");
        if (code) renderEditorHighlight(host, source);
        if (gutter) updateGutter(gutter, source);
        window.codeBadgerEditor.syncScroll(host);
    });
}

function renderEditorHighlight(host, source) {
    const code = host?.querySelector(".repository-code-highlight code");
    if (!code) return;
    const filePath = host.dataset.filePath || "";
    const queryLength = host._searchMatchLength || 0;
    const matches = host._searchMatches || [];
    let html = "";
    let last = 0;
    if (queryLength > 0 && matches.length) {
        matches.forEach((index, matchIndex) => {
            if (index < last || index + queryLength > source.length) return;
            html += highlightSource(source.slice(last, index), filePath);
            const active = matchIndex === host._activeSearchMatch;
            html += `<mark class="repository-search-match${active ? " is-active" : ""}">${highlightSource(source.slice(index, index + queryLength), filePath)}</mark>`;
            last = index + queryLength;
        });
    }
    html += highlightSource(source.slice(last), filePath);
    code.innerHTML = html + (source.endsWith("\n") ? " " : "");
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
    return result + escapeHtml(source.slice(last)) + (source.endsWith("\n") ? " " : "");
}

function escapeHtml(value) {
    return value.replace(/[&<>"']/g, character => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[character]));
}

function updateCompletions(host, input, extension) {
    const popup = host.querySelector(".repository-editor-completions");
    if (!popup) return;
    const caret = input.selectionStart;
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
    if (!supported || host.dataset.intelliSenseEnabled === "false" || token.length < 1) {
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
    popup.innerHTML = unique.map((item, index) => `<div class="repository-editor-completion${index === 0 ? " is-active" : ""}" role="option" data-label="${escapeAttribute(item.label)}" data-insert="${escapeAttribute(item.insert || item.label)}"><span>${escapeHtml(item.label)}</span><span class="repository-editor-completion-kind">${escapeHtml(item.kind)}</span></div>`).join("");
    popup.hidden = false;
    const lineHeight = 20;
    const lines = preceding.split("\n");
    const row = lines.length - 1;
    const column = lines[lines.length - 1].length;
    popup.style.top = `${12 + row * lineHeight - input.scrollTop + lineHeight}px`;
    popup.style.left = `${59 + Math.min(column, 45) * 7.8 - input.scrollLeft}px`;
}

function escapeAttribute(value) {
    return escapeHtml(value);
}
