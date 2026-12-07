// Global Ctrl+K / Cmd+K handler for the quick search palette.
// The component registers a .NET reference on first render and unregisters on dispose,
// so a logout/login cycle cannot leave a listener pointing at a dead renderer.
window.quickSearch = {
    _handler: null,
    _ref: null,
    register: function (dotnetRef) {
        window.quickSearch.unregister();
        window.quickSearch._ref = dotnetRef;
        window.quickSearch._handler = function (e) {
            var key = (e.key || '').toLowerCase();
            if ((e.ctrlKey || e.metaKey) && key === 'k') {
                e.preventDefault();
                try {
                    dotnetRef.invokeMethodAsync('ToggleFromShortcut');
                } catch (err) { /* renderer already gone */ }
            }
        };
        document.addEventListener('keydown', window.quickSearch._handler);
    },
    unregister: function () {
        if (window.quickSearch._handler) {
            document.removeEventListener('keydown', window.quickSearch._handler);
        }
        window.quickSearch._handler = null;
        window.quickSearch._ref = null;
    }
};
