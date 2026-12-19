const attached = new WeakMap();

export function attach(splitter, dotnet) {
    detach(splitter);
    const workspace = splitter.closest('.repository-workspace');
    if (!workspace) return;

    let dragging = false;
    let pendingPercent = null;
    let pointerOffset = 0;
    let startPercent = 0;
    let pendingFrame = 0;
    let latestClientY = 0;
    const clamp = value => Math.max(0, Math.min(100, value));
    const snap = value => value <= 4 ? 0 : value >= 96 ? 100 : value;
    const isGitBottomPanel = () => splitter.classList.contains('repository-git-bottom-splitter');
    const sizeProperty = () => isGitBottomPanel() ? '--repository-git-bottom-height' : '--repository-git-height';
    const currentPercent = () => (isGitBottomPanel()
        ? workspace.classList.contains('repository-workspace-git-bottom-collapsed')
        : workspace.classList.contains('repository-workspace-git-collapsed'))
        ? 0 : (parseFloat(workspace.style.getPropertyValue(sizeProperty())) || 0) * 100;
    const preview = percent => {
        pendingPercent = snap(clamp(percent));
        if (isGitBottomPanel()) {
            workspace.classList.toggle('repository-workspace-git-bottom-collapsed', pendingPercent === 0);
        } else {
            workspace.classList.toggle('repository-workspace-git-collapsed', pendingPercent === 0);
            workspace.classList.toggle('repository-workspace-git-expanded', pendingPercent !== 0);
            workspace.style.setProperty('--repository-agent-height', `${1 - pendingPercent / 100}fr`);
        }
        workspace.style.setProperty(sizeProperty(), `${pendingPercent / 100}fr`);
    };
    const updatePosition = () => {
        pendingFrame = 0;
        if (!dragging) return;
        const bounds = workspace.getBoundingClientRect();
        const available = Math.max(1, bounds.height - splitter.offsetHeight);
        const distance = latestClientY - bounds.top - pointerOffset;
        preview(isGitBottomPanel()
            ? (bounds.height - distance) * 100 / available
            : 100 - distance * 100 / available);
    };
    const move = event => {
        if (!dragging) return;
        latestClientY = event.clientY;
        if (!pendingFrame) pendingFrame = requestAnimationFrame(updatePosition);
    };
    const finish = event => {
        if (!dragging) return;
        if (event?.type === 'pointerup') {
            if (pendingFrame) cancelAnimationFrame(pendingFrame);
            pendingFrame = 0;
            latestClientY = event.clientY;
            updatePosition();
        }
        if (pendingFrame) cancelAnimationFrame(pendingFrame);
        pendingFrame = 0;
        dragging = false;
        document.body.classList.remove('repository-git-workspace-resizing');
        window.removeEventListener('pointermove', move);
        window.removeEventListener('pointerup', finish);
        window.removeEventListener('pointercancel', finish);
        if (event?.type === 'pointercancel') {
            preview(startPercent);
            pendingPercent = null;
        } else if (pendingPercent !== null) {
            const result = pendingPercent;
            preview(startPercent);
            pendingPercent = null;
            dotnet.invokeMethodAsync('SetGitPanelSize', result);
        }
    };
    const start = event => {
        if (event.button !== 0) return;
        event.preventDefault();
        event.stopPropagation();
        document.getSelection()?.removeAllRanges();
        startPercent = currentPercent();
        pointerOffset = event.clientY - splitter.getBoundingClientRect().top;
        pendingPercent = null;
        dragging = true;
        document.body.classList.add('repository-git-workspace-resizing');
        if (event.currentTarget.setPointerCapture) {
            try { event.currentTarget.setPointerCapture(event.pointerId); } catch { }
        }
        if (document.documentElement.dataset.platform === 'macos') {
            try { splitter.setPointerCapture(event.pointerId); } catch { }
        }
        window.addEventListener('pointermove', move);
        window.addEventListener('pointerup', finish);
        window.addEventListener('pointercancel', finish);
    };
    const keydown = event => {
        if (!['ArrowUp', 'ArrowDown', 'Home', 'End'].includes(event.key)) return;
        event.preventDefault();
        const next = event.key === 'Home' ? (isGitBottomPanel() ? 0 : 100)
            : event.key === 'End' ? (isGitBottomPanel() ? 100 : 0)
                : snap(clamp(currentPercent() + (event.key === 'ArrowUp' ? (isGitBottomPanel() ? -6 : 6) : (isGitBottomPanel() ? 6 : -6))));
        dotnet.invokeMethodAsync('SetGitPanelSize', next);
    };
    splitter.addEventListener('pointerdown', start);
    splitter.addEventListener('keydown', keydown);
    attached.set(splitter, () => {
        if (dragging) finish();
        splitter.removeEventListener('pointerdown', start);
        splitter.removeEventListener('keydown', keydown);
    });
}

export function detach(splitter) {
    attached.get(splitter)?.();
    attached.delete(splitter);
}
