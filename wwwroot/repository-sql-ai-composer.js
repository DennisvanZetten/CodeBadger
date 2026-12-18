const composers = new WeakMap();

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
    const onKeyDown = async event => {
        if (event.key !== "Enter" || event.shiftKey ||
            event.isComposing || event.keyCode === 229 || document.activeElement !== input) return;
        event.preventDefault();
        event.stopPropagation();
        if (input.readOnly || submitting || event.repeat || !input.value.trim()) return;
        submitting = true;
        try {
            await dotNetReference.invokeMethodAsync("SubmitComposerAsync", input.value);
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
