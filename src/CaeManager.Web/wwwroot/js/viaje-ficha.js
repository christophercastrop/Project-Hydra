// De la fila a la ficha (07 § 6, DDL-084): al abrir una ficha 360 con el botón 360 de su fila, la superficie de la
// fila, el nombre y el estado viajan a la cabecera de la ficha; al volver al listado hacen el camino inverso.
//
// Marcado que lo activa (sin él, la navegación es la de siempre):
//   data-viaje="fila"    en la fila; dentro lleva su enlace a.boton-360-pagina, que dice de qué ficha es.
//   data-viaje="ficha"   en la cabecera de la ficha (lo pone CabeceraIdentidad).
//   data-viaja="nombre" y data-viaja="estado"   en las piezas comunes, dentro de las dos.
//
// Por qué medir y animar, y no document.startViewTransition: las fichas cargan sin prerender, así que entre el
// clic y la cabecera hay una petición, un circuito y varias consultas. View Transitions congela la pantalla
// anterior hasta que existe el destino: el movimiento esperaría a los datos. Aquí la navegación sigue su curso;
// solo se recuerda dónde estaba la fila y, si la cabecera llega antes de PLAZO_MS, viaja desde allí.
//
// Nada se clona ni se oculta con estilos que haya que deshacer: son animaciones sin relleno sobre los elementos
// reales y sobre un ::before decorativo (base.css), y al terminar, cancelarse o fallar queda la página tal cual.
// En memoria solo hay la ruta de la ficha y su geometría.
(function () {
    'use strict';

    const PLAZO_MS = 1000;
    const EN_CURSO = 'data-viaje-en-curso';
    const FICHA = '[data-viaje="ficha"]';
    const FILA = '[data-viaje="fila"]';
    const ENLACE = 'a.boton-360-pagina';
    const reducir = window.matchMedia('(prefers-reduced-motion: reduce)');

    let rutaVista = location.pathname; // en popstate, location ya es la del destino
    let pendiente = null;              // { destino, ruta, origen, limite }
    let curso = null;                  // { superficie, animaciones }
    const observador = new MutationObserver(sinRomper(buscarDestino));

    // Un fallo del movimiento nunca llega a la navegación ni deja nada a medias.
    function sinRomper(accion) {
        return function (argumento) {
            try { accion(argumento); } catch { try { cancelar(); } catch { /* sin viaje */ } }
        };
    }

    function cancelar() {
        observador.disconnect();
        pendiente = null;
        if (!curso) return;
        const { superficie, animaciones } = curso;
        curso = null;
        superficie.removeAttribute(EN_CURSO);
        animaciones.forEach(function (a) { a.cancel(); });
    }

    function pieza(superficie, nombre) { return superficie.querySelector('[data-viaja="' + nombre + '"]'); }

    /** Geometría y aspecto de la superficie y sus piezas; null si no está a la vista (viajaría desde o hacia fuera). */
    function medir(superficie) {
        const r = superficie.getBoundingClientRect();
        if (r.width === 0 || r.bottom <= 0 || r.top >= window.innerHeight) return null;
        const s = getComputedStyle(superficie);
        const medida = {
            r: r, fondo: s.backgroundColor, imagen: s.backgroundImage, tamano: s.backgroundSize,
            sitio: s.backgroundPosition, radio: s.borderRadius, piezas: {}
        };
        ['nombre', 'estado'].forEach(function (k) {
            const n = pieza(superficie, k);
            if (n) medida.piezas[k] = { r: n.getBoundingClientRect(), letra: parseFloat(getComputedStyle(n).fontSize) };
        });
        return medida;
    }

    function preparar(superficie, destino, ruta) {
        const origen = medir(superficie);
        if (!origen) return;
        pendiente = { destino: destino, ruta: ruta, origen: origen, limite: performance.now() + PLAZO_MS };
        observador.observe(document.body, { childList: true, subtree: true });
    }

    function filaDe(ruta) {
        const enlace = Array.from(document.querySelectorAll(FILA + ' ' + ENLACE)).find(function (a) { return a.pathname === ruta; });
        return enlace ? enlace.closest(FILA) : null;
    }

    function buscarDestino(mutaciones) {
        if (!pendiente) return;
        if (performance.now() > pendiente.limite) { cancelar(); return; }
        const { destino, ruta, origen } = pendiente;
        const superficie = destino === 'fila' ? filaDe(ruta) : location.pathname === ruta ? document.querySelector(FICHA) : null;
        if (!superficie) return;
        cancelar();
        const nuevos = new Set();
        mutaciones.forEach(function (m) { m.addedNodes.forEach(function (n) { nuevos.add(n); }); });
        viajar(origen, superficie, nuevos);
    }

    function token(nombre) { return getComputedStyle(document.documentElement).getPropertyValue(nombre).trim(); }
    function milisegundos(nombre) {
        const valor = token(nombre);
        return parseFloat(valor) * (valor.endsWith('ms') ? 1 : 1000);
    }

    function viajar(a, superficie, nuevos) {
        const b = medir(superficie);
        if (!b || reducir.matches) return;
        const viaje = { duration: milisegundos('--motion-transition'), easing: token('--ease-fluid') };
        const aparicion = { duration: milisegundos('--motion-base'), easing: token('--ease-standard') };
        const animaciones = [];
        const este = curso = { superficie: superficie, animaciones: animaciones };
        superficie.setAttribute(EN_CURSO, '');

        // La superficie tiene el tamaño final y solo se transforma, para ir al mismo paso que el nombre y el estado.
        const caja = {
            left: -superficie.clientLeft + 'px', top: -superficie.clientTop + 'px', width: b.r.width + 'px', height: b.r.height + 'px',
            borderRadius: b.radio, backgroundImage: b.imagen, backgroundSize: b.tamano, backgroundPosition: b.sitio
        };
        const desde = 'translate(' + (a.r.left - b.r.left) + 'px,' + (a.r.top - b.r.top) + 'px) scale(' + a.r.width / b.r.width + ',' + a.r.height / b.r.height + ')';
        animaciones.push(superficie.animate(
            [{ ...caja, transform: desde, backgroundColor: a.fondo }, { ...caja, transform: 'none', backgroundColor: b.fondo }],
            { ...viaje, pseudoElement: '::before' }));
        animaciones[0].onfinish = function () { if (curso === este) cancelar(); };
        const hueco = { backgroundColor: 'transparent', backgroundImage: 'none', borderColor: 'transparent' };
        animaciones.push(superficie.animate([hueco, hueco], viaje));

        const piezas = [superficie];
        Object.keys(b.piezas).forEach(function (k) {
            const n = pieza(superficie, k), hasta = b.piezas[k], origen = a.piezas[k];
            if (!origen) return; // sin pareja al otro lado: aparece con lo demás
            piezas.push(n);
            const x = origen.r.left - hasta.r.left, y = (origen.r.top + origen.r.height / 2) - (hasta.r.top + hasta.r.height / 2);
            animaciones.push(n.animate([
                { transformOrigin: 'left center', transform: 'translate(' + x + 'px,' + y + 'px) scale(' + origen.letra / hasta.letra + ')' },
                { transformOrigin: 'left center', transform: 'none' }], viaje));
        });

        // Lo que no viaja y acaba de entrar aparece con un fundido. Lo que ya estaba en pantalla (migas, filtros) no parpadea.
        const raiz = superficie.closest('.contenedor-pagina') || superficie;
        let raizNueva = false;
        for (let n = raiz; n; n = n.parentElement) raizNueva = raizNueva || nuevos.has(n);
        (function aparecer(nodo, nuevo) {
            Array.from(nodo.children).forEach(function (hijo) {
                const esNuevo = nuevo || nuevos.has(hijo);
                if (hijo !== superficie && piezas.includes(hijo)) return;
                if (piezas.some(function (p) { return hijo.contains(p); })) aparecer(hijo, esNuevo);
                else if (esNuevo) animaciones.push(hijo.animate([{ opacity: 0 }, { opacity: 1 }], aparicion));
            });
        })(raiz, raizNueva);
    }

    // En captura: se mide antes de que Blazor atienda el clic. El enlace no se toca, y Ctrl, Mayús o el botón
    // central siguen abriendo otra pestaña. Desde la ficha se mide en cada clic porque se puede volver por las
    // migas, por el menú o por cualquier enlace; si ese clic no lleva al listado, el recuerdo caduca solo.
    document.addEventListener('click', sinRomper(function (evento) {
        cancelar();
        if (evento.button !== 0 || evento.ctrlKey || evento.metaKey || evento.shiftKey || evento.altKey || reducir.matches) return;
        const ficha = document.querySelector(FICHA);
        if (ficha) { preparar(ficha, 'fila', location.pathname); return; }
        const enlace = evento.target.closest(FILA + ' ' + ENLACE);
        if (enlace && (!enlace.target || enlace.target === '_self')) preparar(enlace.closest(FILA), 'ficha', enlace.pathname);
    }), true);

    // «Atrás» del navegador: la ficha sigue en pantalla, pero location ya es la del listado.
    window.addEventListener('popstate', sinRomper(function () {
        cancelar();
        const ficha = reducir.matches ? null : document.querySelector(FICHA);
        if (ficha) preparar(ficha, 'fila', rutaVista);
    }));
    window.Blazor?.addEventListener?.('enhancedload', function () { rutaVista = location.pathname; });
})();
