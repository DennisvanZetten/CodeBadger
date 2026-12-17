let controller;

export function attach(root, reference) {
    if (!root || controller) return;
    const started = performance.now();
    let expected = started + 250;
    let lastReport = -Infinity;
    let pendingFrame = false;
    const report = (phase, duration) => {
        if (duration < 200 || performance.now() - lastReport < 1000) return;
        lastReport = performance.now();
        reference.invokeMethodAsync("ReportInputLatency", phase, duration, performance.now() - started).catch(() => {});
    };
    const timer = setInterval(() => {
        const now = performance.now();
        if (!root.isConnected || now - started > 120000) { detach(root); return; }
        if (!document.hidden) report("browser.event-loop", now - expected);
        expected = now + 250;
    }, 250);
    const input = event => {
        if (!event.target.closest?.(".repository-codebadger-input") || pendingFrame) return;
        const entered = performance.now();
        report("browser.input-dispatch", entered - event.timeStamp);
        pendingFrame = true;
        requestAnimationFrame(() => requestAnimationFrame(() => {
            pendingFrame = false;
            if (controller?.root === root) report("browser.input-frame", performance.now() - entered);
        }));
    };
    root.addEventListener("input", input, true);
    controller = { root, timer, input };
}

export function detach(root) {
    if (controller?.root !== root) return;
    clearInterval(controller.timer);
    root.removeEventListener("input", controller.input, true);
    controller = undefined;
}
