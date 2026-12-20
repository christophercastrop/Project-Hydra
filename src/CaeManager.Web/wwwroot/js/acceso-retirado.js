// Bloqueo al perder alcance con la página abierta (AccesoRetirado.razor): el título de la pestaña puede nombrar lo que se
// estaba viendo, y el foco se quedaría en un control que ya no se ve.
export function bloquear(titulo, bloqueo) {
    document.title = titulo;
    bloqueo?.focus();
}
