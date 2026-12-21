let activePointerId = null;

const preventSelection = event => {
    if (activePointerId !== null) event.preventDefault();
};

const stopResizing = event => {
    if (activePointerId === null ||
        (event?.pointerId != null && event.pointerId !== activePointerId)) return;

    activePointerId = null;
    document.body.classList.remove("app-splitter-resizing");
    document.removeEventListener("selectstart", preventSelection, true);
    document.removeEventListener("pointerup", stopResizing, true);
    document.removeEventListener("pointercancel", stopResizing, true);
    window.removeEventListener("blur", stopResizing);
};

document.addEventListener("pointerdown", event => {
    if (event.button !== 0 || !event.target.closest?.('[role="separator"][tabindex]')) return;

    stopResizing();
    activePointerId = event.pointerId;
    window.getSelection()?.removeAllRanges();
    document.body.classList.add("app-splitter-resizing");
    document.addEventListener("selectstart", preventSelection, true);
    document.addEventListener("pointerup", stopResizing, true);
    document.addEventListener("pointercancel", stopResizing, true);
    window.addEventListener("blur", stopResizing);
}, true);
