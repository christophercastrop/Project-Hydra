// Lleva al aviso de cambios sin guardar (AvisoCambiosSinGuardar.razor) las dos
// navegaciones que el NavigationLock de Blazor no ve en esta aplicación: el
// clic en un enlace interno y «atrás»/«adelante» del navegador.
//
// Por qué no las ve (medido en blazor.web.js de .NET 10): el Router no es
// interactivo (cada página lleva su @rendermode), así que esas dos
// navegaciones las atiende la navegación mejorada en el cliente — pide la
// página nueva y la funde en el documento — sin avisar antes al circuito. Solo
// el NavigateTo que lanza el servidor consulta al NavigationLock. Sin esto, una
// edición a medias se perdía sin preguntar.
//
// Qué hace: antes de que Blazor atienda el clic o el popstate, pregunta al
// circuito (SalidaDelNavegador.ConsultarSalida). Si ningún aviso tiene nada que
// perder, la navegación sigue por el camino de siempre. Si alguno la detiene,
// él enseña la pregunta y aquí:
//   - el clic simplemente no ocurre: «Salir y descartar» navega desde el servidor;
//   - el recorrido del historial se deshace (la barra de direcciones vuelve a
//     la URL de la vista que sigue en pantalla) y «Salir y descartar» lo repite.
//
// Los recorridos del historial son una máquina de estados con un solo estado a la vez
// (la tabla de transiciones está en la PR #441 y la fijan las pruebas de Node):
//   libre         — nada en curso. Un popstate de otra página se detiene y se consulta.
//   consultando   — un recorrido espera la respuesta del circuito (lleva su id). Los popstate que llegan se
//                   sostienen (solo cuenta el último) y no se consultan; confirmar se anota para cuando llegue.
//   preguntando   — el circuito abrió la pregunta por este recorrido. «Seguir editando» no avisa aquí: otro popstate
//                   se consulta de nuevo y el circuito dice si la pregunta sigue abierta (ResultadoConsultaSalida).
//   reanudando    — confirmado: se camina hacia la entrada de destino; solo el popstate de ESA clave llega a Blazor.
// Las respuestas del circuito llevan el id de su consulta: la de otra consulta se descarta, nunca deshace nada.
// Los saltos del historial van de uno en uno, hacia una ENTRADA concreta (su clave); cada llegada que este fichero
// provoca se espera por su clave, y cualquier otra se trata como un movimiento nuevo del usuario.
//
// Deshacer un recorrido exige saber a qué entrada volver. Lo dice la Navigation API
// (Chromium, Safari 26.2+, Firefox 147+). Sin ella no se puede saber, y la URL de la
// vista se reescribe sobre la entrada de destino: la edición se conserva igual, a costa
// de esa entrada del historial.
//
// Sin circuito (página estática, circuito caído) no hay a quién preguntar ni
// formulario interactivo que perder: todo pasa como si este fichero no existiera.
(function () {
    'use strict';

    const ESPERA_MAXIMA_MS = 4000;
    const ESPERA_MOVIMIENTO_MS = 2000;

    // Lo que contesta SalidaDelNavegador.ConsultarSalida (ResultadoConsultaSalida).
    const SIGUE = 0, DETENIDA = 1, YA_PREGUNTABA = 2;
    const LIBRE = { tipo: 'libre' };

    let guardia = null;          // DotNetObjectReference del circuito que contestó por última vez
    let ultimoRecorrido = null;  // { desde, desdeKey, destinoKey } del recorrido que precede al popstate (Navigation API)
    let urlDeLaVista = location.href; // respaldo sin Navigation API: la última URL que Blazor terminó de cargar
    let estado = LIBRE;
    let consultas = 0;           // id de la última consulta de un recorrido
    let despachando = false;     // el popstate que se entrega ahora a Blazor es el sintético de este fichero
    let dejarPasarClic = false;
    let objetivo = null;         // el salto que este fichero lanzó y aún no llegó: { clave, tipo: 'deshacer' | 'reanudar' }
    let siguiente = null;        // el que se lanza cuando llegue ese (el último que se pidió manda)

    if (window.navigation && typeof window.navigation.addEventListener === 'function') {
        window.navigation.addEventListener('currententrychange', function (evento) {
            ultimoRecorrido = evento.navigationType === 'traverse' && evento.from && evento.from.index >= 0
                ? { desde: evento.from.url, desdeKey: evento.from.key, destinoKey: window.navigation.currentEntry.key }
                : null;
        });
    }

    // Este fichero se carga antes que blazor.web.js (ver más abajo): window.Blazor aún no existe, y se engancha
    // la primera vez que un aviso se presenta.
    let cargaEnganchada = false;
    const engancharCarga = function () {
        if (cargaEnganchada || !window.Blazor || typeof window.Blazor.addEventListener !== 'function') return;
        cargaEnganchada = true;
        window.Blazor.addEventListener('enhancedload', function () {
            urlDeLaVista = location.href;
            // Otra página: la pregunta de la anterior ya no tiene a qué volver. La misma, no: sigue abierta.
            if (estado.tipo === 'preguntando' && !mismaPagina(estado.vista.url, location.href)) estado = LIBRE;
        });
    };

    const mismaPagina = function (a, b) {
        const ua = new URL(a), ub = new URL(b);
        return ua.origin === ub.origin && ua.pathname === ub.pathname && ua.search === ub.search;
    };

    const esInterna = function (url) {
        const base = document.baseURI.substring(0, document.baseURI.lastIndexOf('/'));
        const siguiente = url.charAt(base.length);
        return url.startsWith(base) && (siguiente === '' || siguiente === '/' || siguiente === '?' || siguiente === '#');
    };

    // Devuelve SIGUE, DETENIDA o YA_PREGUNTABA. Un circuito que no contesta (o rechaza) responde SIGUE: no detiene nada.
    // Una sola espera por navegación.
    const consultar = function (destino, esRecorrido) {
        const circuito = guardia;
        if (!circuito) return Promise.resolve(SIGUE);
        const espera = new Promise(function (resolver) { setTimeout(function () { resolver(SIGUE); }, ESPERA_MAXIMA_MS); });
        // Un rechazo (circuito caído, o un fallo al consultar) no detiene esta navegación, pero tampoco apaga las
        // siguientes: un circuito muerto rechaza enseguida cada vez.
        const respuesta = circuito.invokeMethodAsync('ConsultarSalida', destino, esRecorrido)
            .then(function (resultado) {
                // El enum viaja como número; si algún día se configura para viajar como texto, también se entiende.
                if (resultado === 'Detenida') return DETENIDA;
                if (resultado === 'YaPreguntaba') return YA_PREGUNTABA;
                return Number(resultado) === DETENIDA || Number(resultado) === YA_PREGUNTABA ? Number(resultado) : SIGUE;
            })
            .catch(function () { return SIGUE; });
        return Promise.race([respuesta, espera]);
    };

    const enlaceDe = function (evento) {
        const camino = evento.composedPath ? evento.composedPath() : [];
        for (let i = 0; i < camino.length; i++) {
            if (camino[i] instanceof HTMLAnchorElement || camino[i] instanceof SVGAElement) return camino[i];
        }
        return null;
    };

    // Los mismos enlaces que la navegación mejorada intercepta; los demás (otra pestaña, descarga, fuera de
    // la aplicación, data-enhance-nav="false") cargan un documento y los cubre el aviso del propio navegador.
    document.addEventListener('click', function (evento) {
        if (dejarPasarClic || !guardia) return;
        if (evento.button !== 0 || evento.ctrlKey || evento.shiftKey || evento.altKey || evento.metaKey || evento.defaultPrevented) return;
        const enlace = enlaceDe(evento);
        if (!enlace || !enlace.hasAttribute('href') || enlace.hasAttribute('download')) return;
        const destinoDelMarco = enlace.getAttribute('target');
        if (destinoDelMarco && destinoDelMarco !== '_self') return;
        const sinMejora = enlace.closest('[data-enhance-nav]');
        if (sinMejora) {
            const valor = sinMejora.getAttribute('data-enhance-nav');
            if (valor !== '' && valor.toLowerCase() !== 'true') return;
        }
        const destino = enlace.href;
        if (typeof destino !== 'string' || !esInterna(destino) || mismaPagina(destino, location.href)) return;
        // Un fichero (exportar.xlsx, plantilla.xlsx) se descarga sin abandonar la página: no hay nada que preguntar.
        if (/\.[a-z0-9]{2,5}$/i.test(new URL(destino).pathname)) return;

        // El clic se retira entero: si la navegación sigue, se repite tal cual y sus manejadores corren una sola vez.
        evento.preventDefault();
        evento.stopImmediatePropagation();
        consultar(destino, false).then(function (resultado) {
            if (resultado !== SIGUE) return;
            if (!enlace.isConnected) {
                window.Blazor.navigateTo(destino);
                return;
            }
            dejarPasarClic = true;
            try {
                enlace.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, composed: true, view: window }));
            } finally {
                dejarPasarClic = false;
            }
        });
    }, true);

    // Entrega a Blazor el popstate que no llegó a ver (él lee la URL del navegador al recibirlo).
    const entregar = function (estadoDelHistorial) {
        despachando = true;
        try {
            window.dispatchEvent(new PopStateEvent('popstate', { state: estadoDelHistorial }));
        } finally {
            despachando = false;
        }
    };

    // Los saltos del historial van de uno en uno: el siguiente no se lanza hasta que llegó el anterior (o venció la espera).
    // Cada salto es hacia una ENTRADA, no un número de pasos: con Navigation API (traverseTo) se resuelve al ejecutarse, así
    // que repetirlo es inofensivo aunque el usuario haya movido el historial entretanto.
    const terminarObjetivo = function () {
        objetivo = null;
        if (siguiente) {
            const s = siguiente;
            siguiente = null;
            moverA(s.clave, s.tipo);
        }
    };
    const moverA = function (clave, tipo) {
        const nav = window.navigation;
        if (!nav || typeof nav.entries !== 'function') return;
        if (objetivo) {
            siguiente = objetivo.clave === clave && objetivo.tipo === tipo ? null : { clave: clave, tipo: tipo };
            return;
        }
        if (nav.currentEntry.key === clave) {
            // Ya está ahí: no habrá popstate. Blazor aún no ha visto la llegada de un recorrido confirmado.
            if (tipo === 'reanudar' && estado.tipo === 'reanudando' && estado.mov.destinoKey === clave) {
                const mov = estado.mov;
                estado = LIBRE;
                entregar(mov.estado);
            }
            return;
        }
        const entrada = nav.entries().find(function (e) { return e.key === clave; });
        if (!entrada) {
            if (tipo === 'reanudar' && estado.tipo === 'reanudando') estado = LIBRE;
            return;
        }
        const este = { clave: clave, tipo: tipo };
        objetivo = este;
        setTimeout(function () {
            // La llegada no vino: no se queda esperada (llegaría un popstate ajeno a tomarla por suya).
            if (objetivo !== este) return;
            if (tipo === 'reanudar' && estado.tipo === 'reanudando' && estado.mov.destinoKey === clave) estado = LIBRE;
            terminarObjetivo();
        }, ESPERA_MOVIMIENTO_MS);
        if (typeof nav.traverseTo === 'function') {
            const salto = nav.traverseTo(clave);
            const sinError = function () { };
            if (salto && salto.committed && salto.committed.catch) salto.committed.catch(sinError);
            if (salto && salto.finished && salto.finished.catch) salto.finished.catch(sinError);
        } else {
            history.go(entrada.index - nav.currentEntry.index);
        }
    };
    // Vuelve a la vista desde la que salió el recorrido.
    const deshacerHasta = function (vista) {
        if (vista.key == null) {
            // Sin Navigation API: la entrada de destino pasa a decir la vista que sigue en pantalla.
            history.replaceState(history.state, '', vista.url);
            return;
        }
        moverA(vista.key, 'deshacer');
    };

    const reanudarHacia = function (mov) {
        estado = { tipo: 'reanudando', mov: mov };
        if (mov.destinoKey == null) {
            window.Blazor.navigateTo(mov.destino, { replaceHistoryEntry: true });
            estado = LIBRE;
            return;
        }
        moverA(mov.destinoKey, 'reanudar');
    };

    const iniciarConsulta = function (mov, previo, vista) {
        const id = ++consultas;
        estado = { tipo: 'consultando', id: id, mov: mov, previo: previo, vista: vista, sostenido: null, confirmado: false };
        consultar(mov.destino, true).then(function (resultado) { alResponder(id, resultado); });
    };

    const alResponder = function (id, resultado) {
        const e = estado;
        // Otra consulta u otro estado: la respuesta se descarta, nunca deshace ni deja pasar nada.
        if (e.tipo !== 'consultando' || e.id !== id) return;

        if (resultado === SIGUE) {
            // Nada que perder (y la pregunta anterior, si la había, ya no existe). Si llegó otro recorrido mientras tanto,
            // se consulta ese: la decisión es por destino. Si fue una vuelta a la vista, no hay nada que entregar.
            if (e.sostenido && e.sostenido.mov) iniciarConsulta(e.sostenido.mov, null, e.vista);
            else {
                estado = LIBRE;
                if (!e.sostenido) entregar(e.mov.estado);
            }
            return;
        }

        deshacerHasta(e.vista);
        if (resultado === DETENIDA) {
            // Este recorrido abrió la pregunta: si ya se confirmó (la confirmación pudo adelantarse a la respuesta), se repite.
            if (e.confirmado) reanudarHacia(e.mov);
            else estado = { tipo: 'preguntando', mov: e.mov, vista: e.vista };
            return;
        }
        // YA_PREGUNTABA: la pregunta abierta es la de antes, no la de este movimiento.
        if (e.confirmado && e.previo) reanudarHacia(e.previo.mov);
        else estado = e.previo || LIBRE;
    };

    // Tiene que ser el PRIMER oyente de popstate de window: corren en el orden en que se registraron (medido: con
    // window como destino el modo captura no adelanta a nadie), y los de Blazor avisan al circuito del cambio de URL
    // en cuanto lo ven — una ficha del Context Workspace se cerraba, con lo escrito, antes de poder preguntar. Por
    // eso App.razor carga este fichero antes que blazor.web.js.
    window.addEventListener('popstate', function (evento) {
        if (despachando) return;
        const recorrido = ultimoRecorrido;
        ultimoRecorrido = null;
        const clave = recorrido ? recorrido.destinoKey : null;

        // La llegada que este fichero provocó se reconoce por su clave: la de deshacer no llega a Blazor, la del recorrido
        // confirmado sí. Cualquier otra es un movimiento nuevo del usuario.
        if (clave != null && objetivo && clave === objetivo.clave) {
            const tipo = objetivo.tipo;
            if (tipo === 'deshacer') evento.stopImmediatePropagation();
            else if (estado.tipo === 'reanudando') estado = LIBRE;
            terminarObjetivo();
            return;
        }

        if (!guardia) return;

        const destino = location.href;
        const nuevo = function (vista) { return { destino: destino, destinoKey: clave, estado: evento.state, vista: vista }; };
        if (estado.tipo === 'consultando') {
            // Un solo recorrido consulta a la vez: este se sostiene (el último manda) y se decide cuando conteste el circuito.
            evento.stopImmediatePropagation();
            estado.sostenido = mismaPagina(estado.vista.url, destino) ? { vuelta: true } : { mov: nuevo(estado.vista) };
            return;
        }
        if (estado.tipo === 'reanudando') {
            // Solo llega a Blazor el popstate de la clave objetivo; los demás se deshacen hacia ella.
            evento.stopImmediatePropagation();
            moverA(estado.mov.destinoKey, 'reanudar');
            return;
        }

        const vista = estado.tipo === 'preguntando'
            ? estado.vista
            : { url: recorrido ? recorrido.desde : urlDeLaVista, key: recorrido ? recorrido.desdeKey : null };
        // Solo cambia el fragmento (o vuelve a la vista): nada se desmonta, y Blazor lo resuelve con un desplazamiento.
        if (mismaPagina(vista.url, destino)) return;

        evento.stopImmediatePropagation();
        iniciarConsulta(nuevo(vista), estado.tipo === 'preguntando' ? estado : null, vista);
    }, true);

    window.talvegAvisoSalida = {
        // Lo llama cada aviso al montarse: a partir de aquí hay circuito al que preguntar.
        conectar: function (referencia) {
            guardia = referencia;
            engancharCarga();
        },
        // «Salir y descartar» tras un recorrido detenido: se repite, ya sin consultar.
        reanudar: function () {
            if (estado.tipo === 'preguntando') reanudarHacia(estado.mov);
            // La confirmación puede adelantarse a la respuesta que registra el recorrido: se aplica al llegar.
            else if (estado.tipo === 'consultando') estado.confirmado = true;
        }
    };
})();
