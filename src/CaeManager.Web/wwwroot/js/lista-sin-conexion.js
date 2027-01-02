// «Dentro ahora» de portería durante un corte de conexión. Sin conexión el servidor no puede pintar nada, así que aquí solo se
// cambia de zona: se esconde la normal (buscador y botones incluidos) y se enseña la copia de la última lista, que ya está en la
// página sin ninguna acción. No se guarda nada en el navegador: al recargar o cerrar la página, la copia desaparece.
//
// Mientras vigila, la raíz lleva data-aviso-sin-conexion="propio" y ReconnectModal.razor.js no abre su diálogo, que la taparía.
// Si este módulo no llega a cargarse, no hay marca y sale el diálogo de siempre.
const REINTENTO_MS = 10_000;
const PLAZO_DEL_SERVIDOR_MS = 10_000;

const REVISAR_DIA_MS = 60_000;
const OCULTA_SIN_FIAR_MS = 120_000; // tras tanto rato sin verse, la conexión pudo morir sin que aún se sepa

// El día de la lista, en hora peninsular, visto desde ahora. Con el reloj del aparato atrasado sale «otro», que dice la fecha.
const formatoDia = new Intl.DateTimeFormat("en-CA", { timeZone: "Europe/Madrid", year: "numeric", month: "2-digit", day: "2-digit" });
function diaDe(fecha) {
    const hoy = formatoDia.format(Date.now());
    if (fecha === hoy) return "hoy";
    return fecha === new Date(Date.parse(hoy) - 86_400_000).toISOString().slice(0, 10) ? "ayer" : "otro";
}

// Si Blazor reanuda la página en el servidor, la monta de nuevo y vuelve a llamar a «vigilar»: la vigilancia anterior sobra.
let vigente = null;

export function vigilar(raiz, pagina) {
    vigente?.dejar();
    const dialogo = document.getElementById("components-reconnect-modal");
    const conConexion = raiz.querySelector('[data-zona="con-conexion"]');
    const sinConexion = raiz.querySelector('[data-zona="sin-conexion"]');

    let dejada = false;
    // conectada, actualizando (al volver a verse tras un rato), perdida (sin red) o rechazada (hay red, pero el servidor ya no
    // conoce esta página). Salvo «conectada», todas enseñan la copia.
    let estado = "conectada";
    let caida = false;        // Blazor ha dado la conexión por perdida
    let turno = 0;            // solo cuenta la respuesta a la última petición de lista
    let reintento = null;
    let cambioDeDia = null;
    let tituloAnterior = null;
    let tituloPuesto = null;
    let vigiaTitulo = null;
    let ocultaDesde = document.visibilityState === "hidden" ? Date.now() : null;

    function mostrar(nuevo) {
        estado = nuevo;
        const enCopia = nuevo !== "conectada";
        for (const texto of sinConexion.querySelectorAll("[data-cuando]")) texto.hidden = texto.dataset.cuando !== nuevo;
        conConexion.hidden = enCopia;
        sinConexion.hidden = !enCopia;
        clearTimeout(cambioDeDia);
        if (enCopia) {
            ponerDia();
            vigilarTitulo();
        } else devolverTitulo();
    }

    // La copia puede seguir a la vista pasada la medianoche: «hoy» pasa a «ayer», también en el título de la pestaña, que
    // tampoco puede seguir diciendo «ahora».
    function ponerDia() {
        if (!raiz.isConnected) return dejar();
        clearTimeout(cambioDeDia);
        for (const texto of sinConexion.querySelectorAll("[data-dia]")) texto.hidden = texto.dataset.dia !== diaDe(texto.dataset.fecha);
        // Con la copia a la vista manda su título. Lo que escriba entre tanto una respuesta que llega tarde se guarda para
        // devolverlo cuando vuelva la zona normal.
        if (document.title !== tituloPuesto) tituloAnterior = document.title;
        document.title = sinConexion.querySelector("[data-titulo]:not([hidden])").dataset.titulo;
        // Se guarda como lo devuelve el navegador, que junta los espacios: comparado con lo escrito podría no coincidir nunca.
        tituloPuesto = document.title;
        vigiaTitulo?.takeRecords(); // lo que acaba de escribir este módulo no es un cambio de la aplicación
        cambioDeDia = setTimeout(ponerDia, REVISAR_DIA_MS);
    }

    function tocaElTitulo(cambio) {
        return [cambio.target, cambio.target.parentNode, ...(cambio.addedNodes ?? [])].some(nodo => nodo?.nodeName === "TITLE");
    }

    function vigilarTitulo() {
        if (dejada || vigiaTitulo || typeof MutationObserver !== "function") return;
        vigiaTitulo = new MutationObserver((cambios) => {
            if (!cambios.some(tocaElTitulo)) return;
            // Aunque sea el mismo texto que el de la copia, es el que hay que devolver al volver.
            tituloAnterior = document.title;
            ponerDia();
        });
        vigiaTitulo.observe(document.head, { childList: true, subtree: true, characterData: true });
    }

    function devolverTitulo() {
        vigiaTitulo?.disconnect();
        vigiaTitulo = null;
        // Si otra página ya ha puesto el suyo, se respeta.
        if (tituloAnterior !== null && document.title === tituloPuesto) document.title = tituloAnterior;
        tituloAnterior = tituloPuesto = null;
    }

    function programar(que) {
        clearTimeout(reintento);
        reintento = setTimeout(que, REINTENTO_MS);
    }

    function perder() {
        turno++;
        clearTimeout(reintento);
        mostrar("perdida");
    }

    // La zona normal solo vuelve con una lista leída después del corte: nadie registra una salida sobre la anterior.
    async function volver() {
        if (!raiz.isConnected) return dejar();
        const mio = ++turno;
        clearTimeout(reintento);
        let actualizada = false;
        try {
            actualizada = await pagina.invokeMethodAsync("AlVolverLaConexionAsync", estado !== "actualizando");
        } catch {
            // Se reintenta abajo.
        }
        if (mio !== turno) return;
        if (!actualizada) return programar(volver);
        mostrar("conectada");
        // Blazor puede haber pedido el foco mientras la zona seguía oculta.
        // Respeta a quien ya está usando otro control.
        if (document.activeElement === document.body)
            conConexion.querySelector('[data-pieza="presentes-resultado"]')?.focus();
    }

    // Blazor deja de reintentar a los pocos minutos y la copia puede estar a la vista mucho más. Si lo consigue, avisa con «hide».
    async function reconectar() {
        try {
            if (await Blazor.reconnect() || await Blazor.resumeCircuit()) return;
            if (caida) rechazar();
        } catch {
            if (caida) programar(reconectar);
        }
    }

    function rechazar() {
        turno++;
        clearTimeout(reintento);
        mostrar("rechazada");
    }

    function alCambiarBlazor(evento) {
        if (!raiz.isConnected) return dejar();
        const nuevo = evento.detail.state;
        if (nuevo === "hide") {
            caida = false;
            if (estado !== "conectada") volver();
            return;
        }
        caida = true;
        if (nuevo === "rejected") return rechazar();
        if (estado === "conectada" || estado === "actualizando" || nuevo === "show") perder();
        if (nuevo === "failed" || nuevo === "paused" || nuevo === "resume-failed") programar(reconectar);
    }

    // Recargar sin red borraría la lista: antes se pide esta misma página, que con el servidor caído o en un despliegue no responde
    // bien. Una redirección también vale: es la que lleva a iniciar sesión.
    async function elServidorResponde() {
        try {
            const respuesta = await fetch(location.href, { cache: "no-store", redirect: "manual", signal: AbortSignal.timeout(PLAZO_DEL_SERVIDOR_MS) });
            return respuesta.ok || respuesta.type === "opaqueredirect";
        } catch {
            return false;
        }
    }

    async function cuandoRespondaElServidor(seguir) {
        if (!raiz.isConnected) return dejar();
        const mio = ++turno;
        clearTimeout(reintento);
        const responde = await elServidorResponde();
        if (mio !== turno) return;
        if (responde) return seguir();
        esperarAlServidor();
    }

    function esperarAlServidor() {
        perder();
        programar(() => cuandoRespondaElServidor(rechazar));
    }

    // El navegador puede saberlo antes que Blazor. Si Blazor no llega a perder la conexión, tampoco avisará de que ha vuelto.
    function alPerderRed() {
        if (!raiz.isConnected) return dejar();
        if (estado === "rechazada") return esperarAlServidor();
        if (caida) return;
        perder();
        programar(volver);
    }

    function alVolverRed() {
        if (!raiz.isConnected) return dejar();
        if (!caida && estado === "perdida") volver();
    }

    // La pestaña vuelve a verse (el aparato se desbloquea, se cambia de aplicación): se relee sin esperar al siguiente ciclo. Con
    // la conexión caída no se pide nada: la copia sigue a la vista y «volver» leerá la lista.
    async function alCambiarVisibilidad() {
        if (!raiz.isConnected) return dejar();
        if (document.visibilityState !== "visible") {
            ocultaDesde ??= Date.now();
            return;
        }
        const oculta = ocultaDesde === null ? 0 : Date.now() - ocultaDesde;
        ocultaDesde = null;
        if (estado !== "conectada") {
            // La respuesta que se espera puede ser de antes de este rato: se pide otra y aquella ya no cuenta.
            if (!caida && estado !== "rechazada" && (oculta < 0 || oculta >= OCULTA_SIN_FIAR_MS)) return volver();
            return;
        }
        // Tras un rato largo, o si la hora del aparato ha retrocedido y no se sabe cuánto, la lista que se ve no vale hasta que
        // llegue otra: mientras, la copia con su aviso y sin acciones.
        if (oculta < 0 || oculta >= OCULTA_SIN_FIAR_MS) {
            mostrar("actualizando");
            return volver();
        }
        try {
            await pagina.invokeMethodAsync("AlVolverAVerseAsync");
        } catch {
            // Si la conexión se ha perdido sin que se sepa aún, lo atiende el aviso de Blazor.
        }
    }

    function alPulsar(evento) {
        if (evento.target.closest('[data-accion="recargar-lista"]')) cuandoRespondaElServidor(() => location.reload());
    }

    // Una sola vez: la página que se desecha puede volver a llamar cuando otra vigilancia ya ha marcado la misma raíz.
    function dejar() {
        if (dejada) return;
        dejada = true;
        caida = false;
        turno++;
        clearTimeout(reintento);
        clearTimeout(cambioDeDia);
        delete raiz.dataset.avisoSinConexion;
        dialogo?.removeEventListener("components-reconnect-state-changed", alCambiarBlazor);
        window.removeEventListener("offline", alPerderRed);
        window.removeEventListener("online", alVolverRed);
        document.removeEventListener("visibilitychange", alCambiarVisibilidad);
        sinConexion.removeEventListener("click", alPulsar);
        devolverTitulo();
        // El módulo no retiene la raíz de una página ya desechada.
        if (vigente?.dejar === dejar) vigente = null;
    }

    dialogo?.addEventListener("components-reconnect-state-changed", alCambiarBlazor);
    window.addEventListener("offline", alPerderRed);
    window.addEventListener("online", alVolverRed);
    document.addEventListener("visibilitychange", alCambiarVisibilidad);
    sinConexion.addEventListener("click", alPulsar);
    raiz.dataset.avisoSinConexion = "propio";

    mostrar("conectada");
    vigente = { dejar };
    return vigente;
}
