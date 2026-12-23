const attached = new WeakMap();

export function attach(splitter, dotnet, axis) {
    detach(splitter);
    const panel = splitter.closest('.repository-analysis');
    const container = axis === 'history' ? panel : splitter.closest('.repository-analysis-main');
    const resizedPane = axis === 'history'
        ? panel?.querySelector('.repository-analysis-history')
        : panel?.querySelector('.repository-analysis-info');
    if (!panel || !container || !resizedPane) return;

    const isHistory = axis === 'history';
    const property = isHistory ? '--analysis-history-width' : '--analysis-info-height';
    const collapsedClass = 'repository-analysis-info-collapsed';
    const resizingClass = isHistory ? 'repository-analysis-resizing-history' : 'repository-analysis-resizing-info';
    let dragging = false;
    let startPosition = 0;
    let startPercent = 0;
    let startStyle = '';
    let startCollapsed = false;
    let pendingPercent = null;
    let frame = 0;
    let pointerValue = 0;

    const current = () => {
        if (!isHistory && panel.classList.contains(collapsedClass)) return 0;
        const value = parseFloat(panel.style.getPropertyValue(property));
        return Number.isFinite(value) ? value : (isHistory ? 25 : 24);
    };
    const minimum = () => isHistory
        ? Math.min(45, 160 * 100 / Math.max(1, container.getBoundingClientRect().width))
        : 12;
    const clamp = value => isHistory ? Math.max(minimum(), Math.min(45, value)) : Math.max(12, Math.min(75, value));
    if (isHistory) splitter.setAttribute('aria-valuemin', String(Math.round(minimum())));
    const preview = value => {
        pendingPercent = !isHistory && value < 8 ? 0 : clamp(value);
        if (!isHistory) panel.classList.toggle(collapsedClass, pendingPercent === 0);
        if (pendingPercent !== 0) panel.style.setProperty(property, `${pendingPercent}%`);
        splitter.setAttribute('aria-valuenow', String(Math.round(pendingPercent)));
    };
    const restore = () => {
        panel.style.setProperty(property, startStyle);
        if (!isHistory) panel.classList.toggle(collapsedClass, startCollapsed);
        splitter.setAttribute('aria-valuenow', String(Math.round(startPercent)));
    };
    const update = () => {
        frame = 0;
        if (!dragging) return;
        const bounds = container.getBoundingClientRect();
        const available = Math.max(1, isHistory ? bounds.width : bounds.height);
        const delta = (pointerValue - startPosition) * 100 / available;
        preview(startPercent + (isHistory ? delta : -delta));
    };
    const move = event => {
        if (!dragging) return;
        event.preventDefault();
        pointerValue = isHistory ? event.clientX : event.clientY;
        if (!frame) frame = requestAnimationFrame(update);
    };
    const finish = event => {
        if (!dragging) return;
        if (event?.type === 'pointerup') {
            if (frame) cancelAnimationFrame(frame);
            frame = 0;
            pointerValue = isHistory ? event.clientX : event.clientY;
            update();
        }
        if (frame) cancelAnimationFrame(frame);
        frame = 0;
        dragging = false;
        document.body.classList.remove('repository-analysis-resizing', resizingClass);
        window.removeEventListener('pointermove', move);
        window.removeEventListener('pointerup', finish);
        window.removeEventListener('pointercancel', finish);
        const result = event?.type === 'pointercancel' ? null : pendingPercent;
        restore();
        pendingPercent = null;
        if (result !== null) dotnet.invokeMethodAsync('SetAnalysisPaneSize', axis, result);
    };
    const start = event => {
        if (event.button !== 0 || dragging) return;
        event.preventDefault();
        event.stopPropagation();
        document.getSelection()?.removeAllRanges();
        startStyle = panel.style.getPropertyValue(property);
        startCollapsed = panel.classList.contains(collapsedClass);
        const bounds = container.getBoundingClientRect();
        const paneBounds = resizedPane.getBoundingClientRect();
        const available = Math.max(1, isHistory ? bounds.width : bounds.height);
        startPercent = !isHistory && startCollapsed ? 0 :
            (isHistory ? paneBounds.width : paneBounds.height) * 100 / available;
        startPosition = isHistory ? event.clientX : event.clientY;
        pendingPercent = null;
        dragging = true;
        document.body.classList.add('repository-analysis-resizing', resizingClass);
        try { splitter.setPointerCapture(event.pointerId); } catch { }
        window.addEventListener('pointermove', move, { passive: false });
        window.addEventListener('pointerup', finish);
        window.addEventListener('pointercancel', finish);
    };
    const keydown = event => {
        const axisKeys = isHistory ? ['ArrowLeft', 'ArrowRight'] : ['ArrowUp', 'ArrowDown'];
        if (![...axisKeys, 'Home', 'End'].includes(event.key)) return;
        event.preventDefault();
        const increase = isHistory ? event.key === 'ArrowRight' : event.key === 'ArrowUp';
        const next = event.key === 'Home' ? (isHistory ? minimum() : 0)
            : event.key === 'End' ? (isHistory ? 45 : 75)
                : clamp(current() + (increase ? 4 : -4));
        dotnet.invokeMethodAsync('SetAnalysisPaneSize', axis, next);
    };
    splitter.addEventListener('pointerdown', start);
    splitter.addEventListener('keydown', keydown);
    attached.set(splitter, () => {
        if (dragging) finish({ type: 'pointercancel' });
        splitter.removeEventListener('pointerdown', start);
        splitter.removeEventListener('keydown', keydown);
    });
}

export function detach(splitter) {
    attached.get(splitter)?.();
    attached.delete(splitter);
}
