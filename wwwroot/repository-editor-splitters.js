let detachCurrent = null;
let attachedExplorer = null;
let attachedTerminal = null;

export function attach(explorerSplitter, terminalSplitter, dotnet) {
    if (explorerSplitter === attachedExplorer && terminalSplitter === attachedTerminal) return;
    detach();
    const cleanups = [];

    const bind = (splitter, options) => {
        if (!splitter) return;
        const { axis, min, max, parent, cssProperty, callback } = options;
        if (!parent) return;
        let dragging = false;
        let pointerId = null;

        const valueFromEvent = event => {
            const bounds = parent.getBoundingClientRect();
            const coordinate = axis === 'x' ? bounds.right - event.clientX - 8 : bounds.bottom - event.clientY - 8;
            const size = Math.round(Math.max(min, Math.min(max, coordinate)));
            parent.style.setProperty(cssProperty, `${size}px`);
            splitter.setAttribute('aria-valuenow', `${size}`);
            return size;
        };
        const move = event => {
            if (!dragging || (pointerId !== null && event.pointerId !== pointerId)) return;
            event.preventDefault();
            valueFromEvent(event);
        };
        const finish = event => {
            if (!dragging || (event?.pointerId != null && pointerId !== null && event.pointerId !== pointerId)) return;
            const value = event?.type === 'pointerup' ? valueFromEvent(event) : null;
            const completedPointerId = pointerId;
            dragging = false;
            pointerId = null;
            if (completedPointerId !== null && splitter.hasPointerCapture?.(completedPointerId)) {
                try { splitter.releasePointerCapture(completedPointerId); } catch { }
            }
            document.body.classList.remove(`repository-editor-resizing-${axis}`);
            document.removeEventListener('selectstart', preventSelection, true);
            window.getSelection()?.removeAllRanges();
            document.removeEventListener('pointermove', move, true);
            document.removeEventListener('pointerup', finish, true);
            document.removeEventListener('pointercancel', finish, true);
            if (value !== null) dotnet.invokeMethodAsync(callback, value);
        };
        const start = event => {
            if (event.button !== 0) return;
            event.preventDefault();
            dragging = true;
            pointerId = event.pointerId;
            splitter.focus({ preventScroll: true });
            if (document.documentElement.dataset.platform === 'macos') {
                try { splitter.setPointerCapture(event.pointerId); } catch { }
            }
            window.getSelection()?.removeAllRanges();
            document.body.classList.add(`repository-editor-resizing-${axis}`);
            document.addEventListener('selectstart', preventSelection, true);
            // Capture-phase document listeners work reliably in the macOS WebView.
            document.addEventListener('pointermove', move, true);
            document.addEventListener('pointerup', finish, true);
            document.addEventListener('pointercancel', finish, true);
        };
        const keydown = event => {
            const negative = axis === 'x' ? 'ArrowRight' : 'ArrowDown';
            const positive = axis === 'x' ? 'ArrowLeft' : 'ArrowUp';
            let current = parseFloat(getComputedStyle(parent).getPropertyValue(cssProperty));
            if (!Number.isFinite(current)) current = axis === 'x' ? 300 : 280;
            if (event.key === 'Home') current = min;
            else if (event.key === 'End') current = max;
            else if (event.key === negative) current -= 20;
            else if (event.key === positive) current += 20;
            else return;
            event.preventDefault();
            const next = Math.round(Math.max(min, Math.min(max, current)));
            parent.style.setProperty(cssProperty, `${next}px`);
            splitter.setAttribute('aria-valuenow', `${next}`);
            dotnet.invokeMethodAsync(callback, next);
        };
        const preventSelection = event => {
            if (!dragging) return;
            event.preventDefault();
        };

        splitter.addEventListener('pointerdown', start);
        splitter.addEventListener('keydown', keydown);
        cleanups.push(() => {
            finish();
            document.removeEventListener('selectstart', preventSelection, true);
            splitter.removeEventListener('pointerdown', start);
            splitter.removeEventListener('keydown', keydown);
        });
    };

    bind(explorerSplitter, {
        axis: 'x', min: 208, max: 520,
        parent: explorerSplitter.closest('.repository-editor-workspace'),
        cssProperty: '--repository-editor-explorer-width', callback: 'SetExplorerWidth'
    });
    bind(terminalSplitter, {
        axis: 'y', min: 144, max: 720,
        parent: terminalSplitter?.closest('.repository-editor-content'),
        cssProperty: '--repository-editor-terminal-height', callback: 'SetTerminalHeight'
    });
    detachCurrent = () => {
        for (const cleanup of cleanups) cleanup();
        detachCurrent = null;
    };
    attachedExplorer = explorerSplitter;
    attachedTerminal = terminalSplitter;
}

export function detach() {
    detachCurrent?.();
    attachedExplorer = null;
    attachedTerminal = null;
}
