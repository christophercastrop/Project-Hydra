// Reloj visible del medidor de gestión (R-12 del inventario de rendimiento).
//
// El servidor ya no repinta el cronómetro cada segundo: en cada render (cambio de
// estado, pausa, acción completada) manda la base en segundos, si corre y el tope
// del tramo, y este módulo avanza los segundos en el navegador con un reloj
// monotónico (performance.now), sin depender del reloj de pared del cliente.
//
// Lo que se pinta es lo mismo que cuenta el componente: base + segundos del tramo
// en curso, limitado al tope por tramo. No escucha ningún evento de periférico ni
// de ciclo de vida: la señal de actividad sigue siendo la de medidor-tiempo.js.

const relojes = new Map();

export function sincronizar(elemento, segundosBase, corriendo, segundosTope) {
    if (!elemento) return;
    detener(elemento);

    const inicio = performance.now();
    const pintar = () => {
        if (!elemento.isConnected) {
            detener(elemento);
            return;
        }

        const transcurridos = corriendo ? Math.floor((performance.now() - inicio) / 1000) : 0;
        const segundos = Math.min(segundosBase + transcurridos, segundosTope);
        const texto = formatear(segundos);
        // Se escribe en el mismo nodo de texto que Blazor pintó: así su siguiente diff lo sigue encontrando.
        const nodo = elemento.firstChild;
        if (nodo && nodo.nodeType === Node.TEXT_NODE && nodo.nodeValue !== texto) nodo.nodeValue = texto;
        // En el tope del tramo el contador ya no avanza (el servidor tampoco lo cuenta): no hace falta seguir mirando.
        if (segundos >= segundosTope) detener(elemento);
    };

    pintar();
    if (corriendo && segundosBase < segundosTope) relojes.set(elemento, window.setInterval(pintar, 250));
}

export function detener(elemento) {
    if (!elemento) return;
    const intervalo = relojes.get(elemento);
    if (intervalo === undefined) return;
    window.clearInterval(intervalo);
    relojes.delete(elemento);
}

// Mismo formato que MedidorTiempoGestion.TextoTiempo: «mm:ss» por debajo de la hora, «Nh mmm» desde la hora.
export function formatear(totalSegundos) {
    const dos = (n) => String(n).padStart(2, '0');
    const horas = Math.floor(totalSegundos / 3600);
    const minutos = Math.floor((totalSegundos % 3600) / 60);
    return horas >= 1 ? `${horas}h ${dos(minutos)}m` : `${dos(minutos)}:${dos(totalSegundos % 60)}`;
}
