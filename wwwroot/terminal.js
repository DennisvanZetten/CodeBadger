const terminals = new Map();

function terminalTheme(theme) {
    if (!theme) return { background: '#0b1220', foreground: '#e5e7eb', cursor: '#60a5fa', selectionBackground: '#334155' };
    const { isDark, ...colors } = theme;
    return isDark ? colors : {
        ...colors,
        black: '#1f2937', red: '#b42318', green: '#176b35', yellow: '#805600',
        blue: '#1c56a5', magenta: '#913b91', cyan: '#006978', white: '#4b5563',
        brightBlack: '#596273', brightRed: '#b42318', brightGreen: '#176b35', brightYellow: '#805600',
        brightBlue: '#1c56a5', brightMagenta: '#913b91', brightCyan: '#006978', brightWhite: '#1f2937'
    };
}

window.addEventListener('repo-launcher-theme-changed', event => {
    for (const { terminal } of terminals.values()) terminal.options.theme = terminalTheme(event.detail);
});

export function create(id, element, dotnet) {
    if (typeof element === 'string') element = document.getElementById(element);
    if (!(element instanceof HTMLElement) || !element.isConnected || !element.parentElement) return false;

    const terminal = new Terminal({
        cursorBlink: true,
        rightClickSelectsWord: false,
        fontFamily: 'Consolas, "Cascadia Mono", monospace',
        fontSize: 14,
        convertEol: false,
        theme: terminalTheme(window.codeBadgerTerminalTheme)
    });
    const fitAddon = new FitAddon.FitAddon();
    terminal.loadAddon(fitAddon);
    terminal.open(element);
    terminal.attachCustomKeyEventHandler(event => {
        if (event.type === 'keydown' && (event.metaKey || event.ctrlKey) && event.key.toLowerCase() === 'c' && terminal.hasSelection()) {
            event.preventDefault();
            event.stopPropagation();
            event.stopImmediatePropagation();
            dotnet.invokeMethodAsync('CopySelectionToClipboardAsync', terminal.getSelection()).catch(error => {
                console.error('Could not copy terminal selection to the native clipboard.', error);
            });
            return false;
        }
        return true;
    });
    const focusOnPointerDown = () => terminal.focus();
    const focusOnClick = () => terminal.focus();
    element.addEventListener('pointerdown', focusOnPointerDown, true);
    element.addEventListener('click', focusOnClick);
    let resizeFrame = 0;
    let lastColumns = 0;
    let lastRows = 0;
    const notifyResize = (columns, rows) => {
        if (columns === lastColumns && rows === lastRows) return;
        lastColumns = columns;
        lastRows = rows;
        dotnet.invokeMethodAsync('Resize', columns, rows).catch(() => {});
    };
    const fitWhenVisible = () => {
        if (resizeFrame) return;
        resizeFrame = requestAnimationFrame(() => {
            resizeFrame = 0;
            const bounds = element.getBoundingClientRect();
            if (bounds.width <= 0 || bounds.height <= 0 || !element.isConnected) return;
            fitAddon.fit();
            // The first fit may happen before the PTY exists. Send its current
            // dimensions again after the session starts even if xterm did not resize.
            notifyResize(terminal.cols, terminal.rows);
        });
    };
    terminal.onData(data => dotnet.invokeMethodAsync('SendInput', data));
    terminal.onResize(size => notifyResize(size.cols, size.rows));
    const observer = new ResizeObserver(() => {
        fitWhenVisible();
    });
    observer.observe(element);
    terminals.set(id, { terminal, fitAddon, observer, dotnet, element, fitWhenVisible, focusOnPointerDown, focusOnClick,
        visible: false, resetResize: () => { lastColumns = 0; lastRows = 0; }, get resizeFrame() { return resizeFrame; } });
    fitWhenVisible();
    return true;
}

export function write(id, text) {
    terminals.get(id)?.terminal.write(text);
}

export function flush(id) {
    const entry = terminals.get(id);
    if (!entry) return Promise.resolve();
    return new Promise(resolve => entry.terminal.write('', resolve));
}

export function getSelection(id) {
    const entry = terminals.get(id);
    return entry?.terminal.hasSelection() ? entry.terminal.getSelection() : '';
}

export function setVisible(id, visible) {
    const entry = terminals.get(id);
    if (!entry || entry.visible === visible) return;
    entry.visible = visible;
    if (visible) {
        // Re-send dimensions when first shown, after the PTY has started.
        entry.resetResize();
        entry.fitWhenVisible();
    }
}

export function dispose(id) {
    const entry = terminals.get(id);
    if (!entry) return;
    entry.observer.disconnect();
    entry.element.removeEventListener('pointerdown', entry.focusOnPointerDown, true);
    entry.element.removeEventListener('click', entry.focusOnClick);
    if (entry.resizeFrame) cancelAnimationFrame(entry.resizeFrame);
    entry.terminal.dispose();
    terminals.delete(id);
}
