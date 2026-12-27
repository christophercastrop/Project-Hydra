// «Dentro ahora» de portería durante un corte de conexión. Sin conexión el servidor no puede pintar nada, así que aquí solo se
// cambia de zona: se esconde la normal (buscador y botones incluidos) y se enseña la copia de la última lista, que ya está en la
// página sin ninguna acción. No se guarda nada en el navegador: al recargar o cerrar la página, la copia desaparece.
//
// Mientras vigila, la raíz lleva data-aviso-sin-conexion="propio" y ReconnectModal.razor.js no abre su diálogo, que la taparía.
// Si este módulo no llega a cargarse, no hay marca y sale el diálogo de siempre.
const REINTENTO_MS = 10_000;
const PLAZO_DEL_SERVIDOR_MS = 10_000;

const REVISAR_DIA_MS = 60_000;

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
    let estado = "conectada"; // conectada, perdida (sin red) o rechazada (hay red, pero el servidor ya no conoce esta página)
    let caida = false;        // Blazor ha dado la conexión por perdida
    let turno = 0;            // solo cuenta la respuesta a la última petición de lista
    let reintento = null;
    let cambioDeDia = null;
    let tituloAnterior = null;
    let tituloPuesto = null;

    function mostrar(nuevo) {
        estado = nuevo;
        const sinRed = nuevo !== "conectada";
        for (const texto of sinConexion.querySelectorAll("[data-cuando]")) texto.hidden = texto.dataset.cuando !== nuevo;
        conConexion.hidden = sinRed;
        sinConexion.hidden = !sinRed;
        clearTimeout(cambioDeDia);
        if (sinRed) ponerDia();
        else devolverTitulo();
    }

    // La copia puede seguir a la vista pasada la medianoche: «hoy» pasa a «ayer», también en el título de la pestaña, que
    // tampoco puede seguir diciendo «ahora».
    function ponerDia() {
        for (const texto of sinConexion.querySelectorAll("[data-dia]")) texto.hidden = texto.dataset.dia !== diaDe(texto.dataset.fecha);
        if (tituloAnterior === null || document.title === tituloPuesto) {
            tituloAnterior ??= document.title;
            tituloPuesto = document.title = sinConexion.querySelector("[data-titulo]:not([hidden])").dataset.titulo;
        }
        cambioDeDia = setTimeout(ponerDia, REVISAR_DIA_MS);
    }

    function devolverTitulo() {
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
            actualizada = await pagina.invokeMethodAsync("AlVolverLaConexionAsync");
        } catch {
            // Se reintenta abajo.
        }
        if (mio !== turno) return;
        if (actualizada) mostrar("conectada");
        else programar(volver);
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
        if (estado === "conectada" || nuevo === "show") perder();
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
        sinConexion.removeEventListener("click", alPulsar);
        devolverTitulo();
    }

    dialogo?.addEventListener("components-reconnect-state-changed", alCambiarBlazor);
    window.addEventListener("offline", alPerderRed);
    window.addEventListener("online", alVolverRed);
    sinConexion.addEventListener("click", alPulsar);
    raiz.dataset.avisoSinConexion = "propio";

    mostrar("conectada");
    vigente = { dejar };
    return vigente;
}
