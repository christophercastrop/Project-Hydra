// Solo se observa el listado mientras uno de sus controles tiene el foco.
// Al retirar el nodo, algunos navegadores no emiten focusout.
document.addEventListener('focusin', ({ target }) => {
    const listado = target.closest('[data-listado-refrescable]');
    if (!listado || target === listado) return;
    const enPanel = target.closest('[aria-modal="true"], [role="menu"]');

    const observador = new MutationObserver(() => {
        if (target.isConnected) return;
        observador.disconnect();
        // Al cerrar normalmente, el diálogo o el menú devuelve el foco a quien lo abrió.
        if (enPanel && listado.dataset.listadoRefrescable !== 'retirado') return;
        if (listado.isConnected && document.activeElement === document.body) listado.focus();
    });
    observador.observe(listado, { childList: true, subtree: true });
    target.addEventListener('focusout', () => {
        // Si se ha retirado el control, deja que el observador compruebe el destino.
        queueMicrotask(() => { if (target.isConnected) observador.disconnect(); });
    }, { once: true });
});
