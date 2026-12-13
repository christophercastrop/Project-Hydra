// Dice si la pestaña está oculta (Page Visibility). Lo consulta CampanaAvisos antes de cada refresco
// periódico para no leer la base de datos de un circuito que nadie está mirando. Solo lee: no escucha
// eventos ni guarda estado.
export function estaOculta() {
    return document.visibilityState === 'hidden';
}

// Los paneles de la cabecera siguen montados al cerrarse, con visibility: hidden.
export function puedeRefrescarListado() {
    if (estaOculta()) return false;
    const paneles = document.querySelectorAll('dialog[open], [role="dialog"], [role="alertdialog"], [role="menu"], .workspace-panel');
    for (const panel of paneles) {
        if (panel.getClientRects().length && getComputedStyle(panel).visibility === 'visible') return false;
    }
    return true;
}
