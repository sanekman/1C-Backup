(() => {
    const root = document.documentElement;
    const key = 'onecbackup.server.theme:' + new URL(document.baseURI).pathname;
    const system = window.matchMedia ? window.matchMedia('(prefers-color-scheme: dark)') : null;
    let selected = null;
    try {
        const stored = localStorage.getItem(key);
        if (stored === 'light' || stored === 'dark') selected = stored;
    } catch { /* Theme switching also works when browser storage is unavailable. */ }
    function apply(theme) {
        root.dataset.theme = theme;
        document.querySelectorAll('[data-theme-toggle]').forEach(button => {
            const showLight = theme === 'dark';
            button.textContent = showLight ? '\u2600\uFE0E' : '☾';
            button.title = showLight ? 'Включить светлую тему' : 'Включить тёмную тему';
            button.setAttribute('aria-label', button.title);
            button.hidden = false;
        });
    }
    const current = () => selected || (system?.matches ? 'dark' : 'light');
    apply(current()); // Runs before the stylesheet to avoid a flash of the other theme.
    document.addEventListener('DOMContentLoaded', () => apply(current()));
    document.addEventListener('click', event => {
        if (!(event.target instanceof Element) || !event.target.closest('[data-theme-toggle]')) return;
        selected = root.dataset.theme === 'dark' ? 'light' : 'dark';
        try { localStorage.setItem(key, selected); } catch { }
        apply(selected);
    });
    system?.addEventListener('change', () => { if (!selected) apply(current()); });
})();

(() => {
    const root = document.documentElement;
    const key = 'onecbackup.server.menu:' + new URL(document.baseURI).pathname;
    const narrow = matchMedia('(max-width: 900px)');
    let collapsed = false;
    try { collapsed = localStorage.getItem(key) === 'collapsed'; } catch { }
    function display(open) {
        root.dataset.menu = open ? 'open' : 'closed';
        const toggle = document.querySelector('[data-menu-toggle]');
        if (toggle) {
            toggle.hidden = false;
            toggle.setAttribute('aria-expanded', String(open));
            toggle.title = open ? 'Свернуть меню' : 'Развернуть меню';
        }
    }
    function restore() {
        const open = !narrow.matches && !collapsed;
        if (!open && document.activeElement?.closest('#console-menu')) {
            document.querySelector('[data-menu-toggle]')?.focus();
        }
        display(open);
    }
    restore();
    narrow.addEventListener('change', restore);
    document.addEventListener('DOMContentLoaded', () => {
        const toggle = document.querySelector('[data-menu-toggle]');
        if (!toggle) return;
        restore();
        toggle.addEventListener('click', () => {
            const open = root.dataset.menu === 'closed';
            display(open);
            if (open && narrow.matches) {
                const nav = document.getElementById('console-menu');
                (nav.querySelector('[aria-current]') || nav.querySelector('a'))?.focus();
            }
            if (!narrow.matches) {
                collapsed = !open;
                try { localStorage.setItem(key, open ? 'open' : 'collapsed'); } catch { }
            }
        });
        document.addEventListener('keydown', event => {
            if (event.key === 'Escape' && narrow.matches && root.dataset.menu === 'open') {
                display(false);
                toggle.focus();
            }
        });
    });
})();
