/**
 * Opens context menus with a held finger where the browser does not: iOS never raises "contextmenu"
 * for touch. The event is raised here instead, so every element with a menu works unchanged.
 * Browsers that raise it themselves (Android) win if they are first and are ignored afterwards.
 */
(function () {
    const HOLD_MS = 500;
    const MOVE_TOLERANCE = 10; // px; more is a scroll

    let timer = 0;
    let start = { x: 0, y: 0 };
    let opened = false; // this touch opened a menu

    function cancel() {
        clearTimeout(timer);
        timer = 0;
    }

    // Any later input ends that touch. Without this, closing the menu with a mouse or trackpad would leave
    // `opened` set, and every right-click after it would be swallowed below.
    for (const type of ['pointerdown', 'keydown'])
        document.addEventListener(type, () => { opened = false; }, true);

    document.addEventListener('touchstart', e => {
        cancel();
        const target = e.target as Element;
        // A held draggable element starts a drag (file browser with move rights).
        if (e.touches.length !== 1 || target.closest('[draggable="true"]')) return;
        const { clientX, clientY } = e.touches[0];
        start = { x: clientX, y: clientY };
        timer = window.setTimeout(() => {
            timer = 0;
            // Only an element with its own menu prevents the default action.
            opened = !target.dispatchEvent(new MouseEvent('contextmenu', {
                bubbles: true, cancelable: true, composed: true, view: window, button: 2, clientX, clientY,
            }));
        }, HOLD_MS);
    }, { capture: true, passive: true });

    document.addEventListener('touchmove', e => {
        const { clientX, clientY } = e.touches[0];
        if (Math.hypot(clientX - start.x, clientY - start.y) > MOVE_TOLERANCE) cancel();
    }, { capture: true, passive: true });

    document.addEventListener('touchcancel', cancel, true);

    document.addEventListener('touchend', e => {
        cancel();
        // Without this, lifting the finger clicks what is now below it: the menu or its backdrop.
        if (opened && e.cancelable) e.preventDefault();
    }, { capture: true, passive: false });

    document.addEventListener('contextmenu', e => {
        if (!e.isTrusted) return;
        cancel();
        if (!opened) return;
        e.preventDefault();
        e.stopPropagation();
    }, true);
})();
