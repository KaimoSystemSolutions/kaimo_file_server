/**
 * Windows Explorer keyboard shortcuts for the file list: selection movement,
 * type-ahead, Ctrl+A/Z, Escape, F5, Alt+Enter, the context-menu key and
 * Ctrl+Shift+N. The handlers are page-level because the list element is
 * re-created on every folder load and focus often sits on a toolbar button or
 * the body. fileMarquee.initialize attaches them and its abort signal removes
 * them, so they live exactly as long as the file browser's .NET bridge.
 */
window.fileKeyboard = (() => {
    function attach(selector: string, invoke: KaimoInvoke, signal: AbortSignal) {
        const options = { signal };

        // Escape is page-level rather than tied to whichever non-focusable row
        // was clicked last. The component decides whether an open dialog owns it.
        document.addEventListener('keydown', event => {
            if (event.key !== 'Escape' || event.repeat) return;
            // When a modal owns the Escape (focus is inside it), the dialog's own
            // Cancel handles it. Skipping here avoids a race where the dialog
            // closes and this page-level handler then wipes the file selection.
            if ((event.target as Element).closest?.('.modal-backdrop')) return;
            void invoke('ClearSelectionOnEscape');
        }, options);

        // Ctrl+A selects all files instead of the page text, page-level like
        // Escape so it works wherever focus is. Text fields keep native behavior.
        document.addEventListener('keydown', event => {
            if (!(event.ctrlKey || event.metaKey) || event.key.toLowerCase() !== 'a') return;
            if ((event.target as Element).closest?.('input, textarea, select, [contenteditable="true"]')) return;
            event.preventDefault();
            if (event.repeat || (event.target as Element).closest?.('.modal-backdrop')) return;
            void invoke('SelectAllFiles');
        }, options);

        // Ctrl+Z reverts the last file operation in the open folder. Same scoping
        // as Ctrl+A: text fields keep their own undo, dialogs own the keyboard.
        document.addEventListener('keydown', event => {
            if (!(event.ctrlKey || event.metaKey) || event.shiftKey || event.altKey || event.key.toLowerCase() !== 'z') return;
            if ((event.target as Element).closest?.('input, textarea, select, [contenteditable="true"]')) return;
            event.preventDefault();
            if (event.repeat || (event.target as Element).closest?.('.modal-backdrop')) return;
            void invoke('UndoLast');
        }, options);

        // Ctrl+Shift+N opens the create-folder dialog like Windows Explorer. Works
        // in text fields too (they have no own binding); dialogs own the keyboard.
        // Chromium reserves this combination for an incognito window in normal tabs,
        // so the page only receives it in browsers or app windows that pass it on.
        document.addEventListener('keydown', event => {
            if (!(event.ctrlKey || event.metaKey) || !event.shiftKey || event.altKey || event.key.toLowerCase() !== 'n') return;
            event.preventDefault();
            if (event.repeat || (event.target as Element).closest?.('.modal-backdrop')) return;
            void invoke('OpenCreateFolderFromShortcut');
        }, options);

        // Keys the list handles only when focus is not inside a widget with its own
        // key handling (text fields, dialogs, menus, tabs, the inline ACL editor).
        // An open dialog keeps them even when focus fell back to <body>, because not
        // every backdrop is focusable; otherwise PageDown etc. could not scroll it.
        function ownsListKeys(event: KeyboardEvent) {
            return !(event.target as Element).closest?.('input, textarea, select, [contenteditable="true"], .modal-backdrop, ' +
                '[role="dialog"], [role="listbox"], [role="menu"], [role="tablist"], .file-row-acl-expand-wrap, .acl-panel')
                && !document.querySelector('.modal-backdrop')
                && !!document.querySelector(selector); // not while loading or on the error view
        }

        // Smooth for type-ahead only; see fileMarquee.revealRow.
        function revealRow(result: KaimoListNavigationResult | null | undefined, smooth = false) {
            window.fileMarquee.revealRow(selector, result, smooth);
        }

        // Arrows, Home/End and PageUp/PageDown move the selection (Shift extends it),
        // Enter opens it, Backspace and Alt+Up go one level up. Page-level like
        // Escape/Ctrl+A: the list element is re-created on every folder load and
        // focus often sits on a toolbar button or body.
        document.addEventListener('keydown', async event => {
            const parent = event.altKey && event.key === 'ArrowUp' && !event.shiftKey;
            const key = parent ? 'Backspace' : event.key;
            if (!['ArrowUp', 'ArrowDown', 'Home', 'End', 'PageUp', 'PageDown', 'Enter', 'Backspace'].includes(key)) return;
            if (event.ctrlKey || event.metaKey || (event.altKey && !parent)) return;
            // Enter/Backspace act once per press, so holding them never cascades.
            if (event.repeat && (key === 'Enter' || key === 'Backspace')) return;
            // A focused button or link activates itself on Enter.
            if (key === 'Enter' && (event.target as Element).closest?.('button, a')) return;
            if (!ownsListKeys(event)) return;
            event.preventDefault();

            const viewportHeight = window.fileMarquee.viewportHeight(selector);
            revealRow(await invoke<KaimoListNavigationResult | null>('OnListNavigationKey', key, event.shiftKey, viewportHeight));
        }, options);

        // Type-ahead: typing the start of a name selects the matching entry. Letters
        // typed within a short pause form one prefix, like Windows Explorer.
        let typeAhead = '';
        let typeAheadTimer = 0;
        document.addEventListener('keydown', async event => {
            if (event.key.length === 1 && !event.ctrlKey && !event.metaKey && !event.altKey) {
                if (event.key === ' ' && typeAhead === '') return;
                if (!ownsListKeys(event)) return;
                event.preventDefault();
                typeAhead += event.key;
                clearTimeout(typeAheadTimer);
                typeAheadTimer = window.setTimeout(() => { typeAhead = ''; }, 1000);
                revealRow(await invoke<KaimoListNavigationResult | null>('SelectByTypeAhead', typeAhead), true);
            }
        }, options);

        // Alt+Enter opens the properties of the selection.
        document.addEventListener('keydown', event => {
            if (!event.altKey || event.key !== 'Enter' || event.ctrlKey || event.metaKey || event.shiftKey) return;
            if (event.repeat || !ownsListKeys(event)) return;
            event.preventDefault();
            void invoke('OpenPropertiesFromShortcut');
        }, options);

        // The context-menu key and Shift+F10 open the file context menu next to the
        // selected row. The browser follows up with a native contextmenu event on
        // the focused element; that one is swallowed so only one menu opens.
        let keyboardMenuUntil = 0;
        document.addEventListener('keydown', event => {
            if (event.key !== 'ContextMenu' && !(event.shiftKey && event.key === 'F10')) return;
            if (event.ctrlKey || event.metaKey || event.altKey || event.repeat || !ownsListKeys(event)) return;
            event.preventDefault();
            keyboardMenuUntil = performance.now() + 1000;
            const anchor = document.querySelector(`${selector} .file-row--selected`) ?? document.querySelector(selector)!;
            const rect = anchor.getBoundingClientRect();
            void invoke('OpenContextMenuFromShortcut', rect.left + 40, rect.top + Math.min(rect.height / 2, 40));
        }, options);
        window.addEventListener('contextmenu', event => {
            if (performance.now() > keyboardMenuUntil) return;
            keyboardMenuUntil = 0;
            event.preventDefault();
            event.stopImmediatePropagation();
        }, { ...options, capture: true });

        // F5 reloads the open folder instead of the whole page (Ctrl/Shift+F5 still
        // reload the page). Dialogs keep the page from reloading under them.
        document.addEventListener('keydown', event => {
            if (event.key !== 'F5' || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return;
            if (!document.querySelector(selector)) return;
            event.preventDefault();
            if (!event.repeat) void invoke('RefreshFromShortcut');
        }, options);
    }

    return { attach };
})();
