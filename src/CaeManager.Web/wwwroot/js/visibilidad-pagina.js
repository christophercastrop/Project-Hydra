// Dice si la pestaña está oculta (Page Visibility). Lo consulta CampanaAvisos antes de cada refresco
// periódico para no leer la base de datos de un circuito que nadie está mirando. Solo lee: no escucha
// eventos ni guarda estado.
export function estaOculta() {
    return document.visibilityState === 'hidden';
}
