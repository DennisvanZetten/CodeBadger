const composers = new WeakMap();

export function clickDatabaseMenu(anchorHost) {
    const button = anchorHost?.querySelector("button");
    if (button && !button.disabled) button.click();
}

export function attach(input, dotNetReference) {
    if (!input) return;
    const resize = () => {
        input.style.height = "auto";
        input.style.height = `${input.scrollHeight}px`;
    };
    if (composers.has(input)) {
        resize();
        return;
    }
    let submitting = false;
    const options = () => Array.from(input.closest?.(".repository-sql-ai-composer")?.querySelectorAll("[data-sql-ai-command]") ?? []);
    const onKeyDown = async event => {
        if (event.isComposing || event.keyCode === 229 || document.activeElement !== input || input.readOnly) return;
        const suggestions = options();
        const selected = suggestions.findIndex(option => option.getAttribute("aria-selected") === "true");
        if (suggestions.length && (event.key === "ArrowDown" || event.key === "ArrowUp")) {
            event.preventDefault();
            const next = selected < 0 ? (event.key === "ArrowDown" ? 0 : suggestions.length - 1)
                : (selected + (event.key === "ArrowDown" ? 1 : -1) + suggestions.length) % suggestions.length;
            suggestions.forEach((option, index) => option.setAttribute("aria-selected", String(index === next)));
            suggestions[next].scrollIntoView?.({ block: "nearest" });
            return;
        }
        if (event.key !== "Enter" || event.shiftKey ||
            event.isComposing || event.keyCode === 229 || document.activeElement !== input) return;
        event.preventDefault();
        event.stopPropagation();
        if (input.readOnly || submitting || event.repeat || !input.value.trim()) return;
        submitting = true;
        try {
            const chosen = suggestions[selected >= 0 ? selected : 0];
            // Exact /model opens the catalog; a displayed model is selected on the next Enter.
            const command = input.value.trim().toLowerCase() === "/model" ? input.value : chosen?.dataset.sqlAiCommand ?? input.value;
            await dotNetReference.invokeMethodAsync("SubmitComposerAsync", command);
        } finally {
            submitting = false;
        }
    };
    input.addEventListener("keydown", onKeyDown);
    input.addEventListener("input", resize);
    composers.set(input, { onKeyDown, resize });
    resize();
}

export function detach(input) {
    const composer = composers.get(input);
    if (!composer) return;
    input.removeEventListener("keydown", composer.onKeyDown);
    input.removeEventListener("input", composer.resize);
    composers.delete(input);
}
