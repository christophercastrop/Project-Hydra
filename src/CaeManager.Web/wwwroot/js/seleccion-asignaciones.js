// El estado intermedio de una casilla nativa es una propiedad del DOM.
export function sincronizarCabecera(casilla) {
    if (casilla) casilla.indeterminate = casilla.getAttribute("aria-checked") === "mixed";
}
