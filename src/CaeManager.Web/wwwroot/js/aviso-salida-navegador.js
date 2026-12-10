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
// Un solo recorrido decide a la vez, y la pregunta abierta tiene un solo dueño:
//   - mientras un recorrido espera la respuesta del circuito (`enVuelo`), los
//     «atrás»/«adelante» que llegan se deshacen sin consultar y lo anulan;
//   - la respuesta del circuito es una de tres (ResultadoConsultaSalida) y la decide el
//     servidor de una vez, sin que este fichero la adivine: «sigue» (nada que perder),
//     «detenida» (esta navegación abrió la pregunta: su recorrido es `esperando`) y «ya
//     preguntaba» (había una pregunta abierta, o un descarte a medias: el recorrido se
//     deshace y `esperando` no cambia). «Seguir editando» cierra la pregunta sin avisar
//     aquí, y por eso un `esperando` viejo no bloquea nada: la siguiente consulta dice
//     si la pregunta sigue abierta;
//   - un recorrido que se repite o se deshace se dirige a una ENTRADA concreta del
//     historial (su clave), calculando los saltos en el momento de moverse, y los
//     movimientos se encadenan: nunca se mueve con otro a medio hacer;
//   - al repetir el recorrido («Salir y descartar») sube la `epoca`: las respuestas de
//     consultas anteriores ya no deshacen ni dejan pasar nada.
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

    let guardia = null;          // DotNetObjectReference del circuito que contestó por última vez
    let ultimoRecorrido = null;  // { desde, desdeKey, destinoKey } del recorrido que precede al popstate (Navigation API)
    let urlDeLaVista = location.href; // respaldo sin Navigation API: la última URL que Blazor terminó de cargar
    let esperando = null;        // el recorrido que abrió la pregunta que sigue (o seguía) abierta, por si «Salir y descartar» lo repite
    let enVuelo = null;          // el recorrido cuya consulta al circuito aún no ha vuelto
    let epoca = 0;               // sube al repetir el recorrido: lo consultado antes ya no vale
    let tragarPopstate = 0;      // los popstate de deshacer un recorrido no son una navegación
    let dejarPasarPopstate = 0;  // los popstate que emite este fichero no se vuelven a consultar
    let despachando = false;     // el popstate que se está entregando a Blazor ahora mismo es el sintético de este fichero
    let dejarPasarClic = false;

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
            // Otra página: lo que esperara una pregunta de la anterior ya no tiene a qué volver. La misma, no: la pregunta sigue abierta.
            if (esperando && !mismaPagina(esperando.desde, location.href)) esperando = null;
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

    // Los movimientos del historial van de uno en uno: el salto se calcula cuando le toca, contra la entrada en la que
    // está el navegador entonces, y el siguiente no empieza hasta que el popstate del anterior llegó (o venció la espera).
    let cadena = Promise.resolve();
    let movimiento = null;       // el que espera su popstate
    const terminarMovimiento = function () {
        const actual = movimiento;
        movimiento = null;
        if (actual) {
            actual.consumido = true;
            actual.resolver();
        }
    };
    const moverA = function (clave, dejaPasar) {
        cadena = cadena.then(function () {
            if (!window.navigation || typeof window.navigation.entries !== 'function') return null;
            const objetivo = window.navigation.entries().find(function (e) { return e.key === clave; });
            if (!objetivo) return null;
            const salto = objetivo.index - window.navigation.currentEntry.index;
            if (salto === 0) return null;
            return new Promise(function (resolver) {
                const este = { consumido: false, resolver: resolver };
                movimiento = este;
                if (dejaPasar) dejarPasarPopstate++; else tragarPopstate++;
                setTimeout(function () {
                    if (este.consumido) return;
                    // El popstate no llegó: su cuenta no puede quedarse puesta, o se tragaría o dejaría pasar uno ajeno.
                    if (dejaPasar) dejarPasarPopstate = Math.max(0, dejarPasarPopstate - 1);
                    else tragarPopstate = Math.max(0, tragarPopstate - 1);
                    if (movimiento === este) movimiento = null;
                    resolver();
                }, ESPERA_MOVIMIENTO_MS);
                history.go(salto);
            });
        });
    };

    // Vuelve a la vista desde la que salió el recorrido.
    const deshacer = function (recorrido) {
        if (recorrido.desdeKey == null) {
            // Sin Navigation API: la entrada de destino pasa a decir la vista que sigue en pantalla.
            history.replaceState(history.state, '', recorrido.desde);
            return;
        }
        moverA(recorrido.desdeKey, false);
    };

    // Tiene que ser el PRIMER oyente de popstate de window: corren en el orden en que se registraron (medido: con
    // window como destino el modo captura no adelanta a nadie), y los de Blazor avisan al circuito del cambio de URL
    // en cuanto lo ven — una ficha del Context Workspace se cerraba, con lo escrito, antes de poder preguntar. Por
    // eso App.razor carga este fichero antes que blazor.web.js.
    window.addEventListener('popstate', function (evento) {
        if (tragarPopstate > 0) {
            tragarPopstate--;
            ultimoRecorrido = null;
            evento.stopImmediatePropagation();
            terminarMovimiento();
            return;
        }
        const recorrido = ultimoRecorrido;
        ultimoRecorrido = null;
        if (dejarPasarPopstate > 0) {
            dejarPasarPopstate--;
            if (!despachando) terminarMovimiento();
            return;
        }
        if (!guardia) return;

        const destino = location.href;
        // La vista de la que sale el recorrido: con una pregunta abierta, la que dejó el primero (los siguientes parten de ahí).
        const desde = esperando ? esperando.desde : (recorrido ? recorrido.desde : urlDeLaVista);
        // Solo cambia el fragmento: nada se desmonta, y Blazor lo resuelve con un desplazamiento.
        if (mismaPagina(desde, destino)) return;

        evento.stopImmediatePropagation();
        const estado = evento.state;
        const este = {
            destino: destino,
            desde: desde,
            desdeKey: esperando ? esperando.desdeKey : (recorrido ? recorrido.desdeKey : null),
            destinoKey: recorrido ? recorrido.destinoKey : null,
            anulado: false
        };

        // Un solo recorrido en vuelo: el que llega mientras otro espera al circuito no consulta, se deshace, y deja sin
        // efecto al primero (el usuario ya no está donde lo pidió).
        if (enVuelo) {
            enVuelo.anulado = true;
            deshacer(enVuelo);
            return;
        }

        enVuelo = este;
        const epocaAlConsultar = epoca;
        consultar(destino, true).then(function (resultado) {
            if (enVuelo === este) enVuelo = null;
            // Entre medias se repitió un recorrido confirmado: ese manda, esta respuesta ya no deshace ni deja pasar nada.
            if (epocaAlConsultar !== epoca) return;
            if (resultado === DETENIDA) {
                esperando = este;
                deshacer(este);
                return;
            }
            if (resultado === YA_PREGUNTABA) {
                // La pregunta abierta sigue siendo la del recorrido que la abrió.
                deshacer(este);
                return;
            }
            // Nada que perder: ninguna pregunta sigue abierta, y el `esperando` que quedara (cerrado con «Seguir editando») ya no espera a nadie.
            esperando = null;
            if (este.anulado) return;
            // Nadie la detiene: Blazor recibe el popstate que no llegó a ver.
            dejarPasarPopstate++;
            despachando = true;
            try {
                window.dispatchEvent(new PopStateEvent('popstate', { state: estado }));
            } finally {
                despachando = false;
            }
        });
    }, true);

    window.talvegAvisoSalida = {
        // Lo llama cada aviso al montarse: a partir de aquí hay circuito al que preguntar.
        conectar: function (referencia) {
            guardia = referencia;
            engancharCarga();
        },
        // «Salir y descartar» tras un recorrido detenido: se repite, ya sin consultar.
        reanudar: function () {
            const recorrido = esperando;
            esperando = null;
            epoca++;
            if (!recorrido) return;
            if (recorrido.destinoKey != null) {
                moverA(recorrido.destinoKey, true);
                return;
            }
            window.Blazor.navigateTo(recorrido.destino, { replaceHistoryEntry: true });
        }
    };
})();
