// Atajos de teclado de la pantalla «Validación» de Inbound (tarjeta 8): Espacio/V validar, R rechazar,
// I marcar incompleto, J/K siguiente y anterior, ? ver los atajos y Esc cancelar.
// Mismo motivo que atajos-lista.js: Blazor no captura keydown de document sin interop. La tecla se ignora si el
// foco está en un campo donde se escribe (salvo Esc) y Espacio/Intro se dejan al botón que tenga el foco.
import { hayDialogoModalAbierto } from './atajos-contexto.js';

const TECLAS = new Set([' ', 'v', 'r', 'i', 'j', 'k', '?', 'Escape', 'Enter', '1', '2', '3', '4', '5', '6', '7']);
const VENTANA_PREFIJO_GLOBAL_MS = 900; // Misma ventana que en atajos-globales.js.

const TIPOS_INPUT_NO_TEXTO = new Set([
    'checkbox', 'radio', 'button', 'submit', 'reset', 'range', 'color', 'file', 'image'
]);

const SELECTOR_INTERACTIVO = 'button, a[href], select, summary, input, ' +
    '[role="button"], [role="link"], [role="menuitem"], [role="tab"], [role="checkbox"], [role="option"]';

const SELECTOR_PULSABLE = 'button, a[href], [role="button"]';

// Validar no siempre se deshace: una tecla mantenida no pulsa ningún botón, ni el que abre la confirmación ni el que
// recibe el foco al abrirse. Se corta en captura la repetición, y el soltar Espacio sobre un botón que no vio la pulsación
// (hay navegadores que hacen clic al soltar).
function frenarTeclaMantenida() {
    let espacioPulsadoEn = null;
    const pulsable = (elemento) => !!elemento?.closest?.(SELECTOR_PULSABLE);
    // El botón que confirma no se pulsa con Espacio: el diálogo abre con el foco en él, y pulsarlo dos veces (una abre,
    // otra confirma) validaría sin haber leído la confirmación. Se confirma con Intro o con un clic.
    const confirma = (elemento) => !!elemento?.closest?.('[data-confirma]');

    const alPulsar = (evento) => {
        if (evento.key !== ' ' && evento.key !== 'Enter') return;
        if (evento.key === ' ' && confirma(evento.target)) {
            evento.preventDefault();
            return;
        }
        if (evento.repeat) {
            if (pulsable(evento.target)) evento.preventDefault();
            return;
        }
        if (evento.key === ' ') espacioPulsadoEn = evento.target;
    };

    const alSoltar = (evento) => {
        if (evento.key !== ' ') return;
        if (confirma(evento.target) || (pulsable(evento.target) && espacioPulsadoEn !== evento.target)) evento.preventDefault();
        espacioPulsadoEn = null;
    };

    document.addEventListener('keydown', alPulsar, true);
    document.addEventListener('keyup', alSoltar, true);

    return () => {
        document.removeEventListener('keydown', alPulsar, true);
        document.removeEventListener('keyup', alSoltar, true);
    };
}

const esCampoDeTexto = (elemento) => !!elemento && (
    elemento.tagName === 'TEXTAREA' || elemento.tagName === 'SELECT' || elemento.isContentEditable ||
    (elemento.tagName === 'INPUT' && !TIPOS_INPUT_NO_TEXTO.has(elemento.type))
);

// Lo que se espera al foco como mucho: si no llega (el servidor no lo pidió), los atajos vuelven a funcionar.
const ESPERA_MAXIMA_DEL_FOCO_MS = 5000;

// Elegir un motivo del rechazo o abrir el buscador de «Pendientes» lleva el foco a un campo de texto, pero lo trae el servidor
// y tarda una ida y vuelta. Lo que se teclea entretanto es texto para ese campo, no un atajo ni una pulsación del botón que
// tenga el foco: se guarda aquí y se escribe al llegar el foco. Escape, Tab o pulsar en otro sitio lo descartan.
function retenerHastaElTexto() {
    let retenido = null;
    const soltar = () => { retenido = null; };
    const retener = (evento) => {
        const este = retenido = { texto: '', desde: evento.timeStamp };
        return () => { if (retenido === este) soltar(); };
    };

    const alPulsarTecla = (evento) => {
        if (!retenido) return;
        if (evento.key === 'Escape' || evento.key === 'Tab' || esCampoDeTexto(document.activeElement)
            || evento.timeStamp - retenido.desde > ESPERA_MAXIMA_DEL_FOCO_MS) {
            soltar();
            return;
        }
        const conModificador = (evento.ctrlKey || evento.metaKey || evento.altKey) && !evento.getModifierState?.('AltGraph');
        const escribe = evento.key.length === 1 && !conModificador;
        const borra = evento.key === 'Backspace';
        if (!escribe && !borra && evento.key !== 'Enter') return;
        evento.preventDefault();
        evento.stopImmediatePropagation();
        if (borra) retenido.texto = retenido.texto.slice(0, -1);
        else if (escribe && !evento.repeat) retenido.texto += evento.key;
    };

    const alHacerClic = (evento) => {
        if (evento.target?.closest?.('[data-lleva-al-texto]')) retener(evento);
    };

    const alEnfocar = ({ target: campo }) => {
        if (!retenido || !esCampoDeTexto(campo)) return;
        const { texto } = retenido;
        soltar();
        if (!texto || !campo.setRangeText) return;
        const fin = campo.value.length;
        const cabe = campo.maxLength >= 0 ? Math.max(0, campo.maxLength - fin) : texto.length;
        campo.setRangeText(texto.slice(0, cabe), fin, fin, 'end');
        campo.dispatchEvent(new Event('input', { bubbles: true }));
    };

    document.addEventListener('keydown', alPulsarTecla, true);
    document.addEventListener('pointerdown', soltar, true);
    document.addEventListener('click', alHacerClic, true);
    document.addEventListener('focusin', alEnfocar, true);

    return {
        retener,
        dispose: () => {
            document.removeEventListener('keydown', alPulsarTecla, true);
            document.removeEventListener('pointerdown', soltar, true);
            document.removeEventListener('click', alHacerClic, true);
            document.removeEventListener('focusin', alEnfocar, true);
        }
    };
}

// Abrir o cerrar un formulario cambia los botones de la decisión de sitio: el segundo clic de un doble clic caería en otro.
const ESPERA_ENTRE_CLICS_MS = 600;

function frenarDobleClic() {
    let ultimo = null;
    const olvidar = () => { ultimo = null; };

    const alHacerClic = (evento) => {
        // Un clic sin pulsación (detail 0) es Intro o Espacio sobre el botón: ahí nada se mueve bajo el puntero.
        if (evento.detail === 0) return;
        if (!evento.target?.closest?.('.vd-botones')) {
            olvidar();
            return;
        }
        if (ultimo !== null && evento.timeStamp - ultimo < ESPERA_ENTRE_CLICS_MS) {
            evento.preventDefault();
            evento.stopImmediatePropagation();
            return;
        }
        ultimo = evento.timeStamp;
    };

    document.addEventListener('click', alHacerClic, true);
    // Quien ya ha escrito en el formulario no está terminando un doble clic.
    document.addEventListener('input', olvidar, true);

    return () => {
        document.removeEventListener('click', alHacerClic, true);
        document.removeEventListener('input', olvidar, true);
    };
}

const alEnfocarElTexto = ({ target: campo }) => {
    if (campo?.matches?.('.vd-formulario textarea')) dejarALaVista(campo);
};

export function enfocarAlFinal(id) {
    const campo = document.getElementById(id);
    if (!campo) return;
    campo.focus();
    campo.setSelectionRange(campo.value.length, campo.value.length);
    dejarALaVista(campo);
}

// Los avisos de lo recién registrado van pegados arriba y los botones de la decisión, abajo: el alto de unos y otros cambia.
const HUECO_PX = 8;
const alto = (selector) => document.querySelector(selector)?.offsetHeight ?? 0;

function dejarALaVista(campo) {
    campo.style.scrollMarginTop = `${alto('.vd-avisos') + HUECO_PX}px`;
    campo.style.scrollMarginBottom = `${alto('.vd-botones') + HUECO_PX}px`;
    campo.scrollIntoView({ block: 'nearest' });
}

export function llevarAlFormulario(id) {
    const formulario = document.getElementById(id);
    if (!formulario) return;
    formulario.focus({ preventScroll: true });
    formulario.style.scrollMarginTop = `${alto('.vd-avisos') + HUECO_PX}px`;
    formulario.scrollIntoView({ block: 'start' });
}

export function registrarAtajosValidacion(dotNetRef) {
    // Va antes que los demás oyentes de captura: lo que se retiene no les llega.
    const retencion = retenerHastaElTexto();
    let temporizadorPrefijo = null;
    const limpiarPrefijo = () => {
        if (temporizadorPrefijo !== null) clearTimeout(temporizadorPrefijo);
        temporizadorPrefijo = null;
    };

    const manejador = async (evento) => {
        // Si esta pantalla se registró primero, dejar la segunda tecla de navegación al oyente global.
        if (evento.ctrlKey || evento.metaKey || evento.altKey) return;
        const trasPrefijo = temporizadorPrefijo !== null;
        limpiarPrefijo();
        // Una tecla mantenida (repeat) no repite el veredicto, y con un diálogo modal abierto solo Escape pasa.
        if (evento.defaultPrevented || evento.isComposing) return;
        const tecla = evento.key.length === 1 ? evento.key.toLowerCase() : evento.key;
        if (!TECLAS.has(tecla) && evento.key !== 'g') return;
        if (tecla !== 'Escape' && hayDialogoModalAbierto()) return;
        // Escape dentro de un diálogo lo atiende el diálogo: si además llegara aquí, reabriría la pregunta que acaba de cerrar.
        if (tecla === 'Escape' && evento.target?.closest?.('[aria-modal="true"]')) return;

        const activo = document.activeElement;
        if (esCampoDeTexto(activo) && tecla !== 'Escape') return;
        if (evento.key === 'g') {
            // Como el atajo global, medir tiempo transcurrido aunque se ajuste el reloj del equipo.
            if (!trasPrefijo && activo?.tagName !== 'INPUT')
                temporizadorPrefijo = setTimeout(limpiarPrefijo, VENTANA_PREFIJO_GLOBAL_MS);
            return;
        }
        if (evento.repeat || (trasPrefijo && (tecla === 'v' || tecla === 'i'))) return;

        const enElementoInteractivo = activo && activo !== document.body && activo.matches?.(SELECTOR_INTERACTIVO);
        if ((tecla === ' ' || tecla === 'Enter') && enElementoInteractivo) return;

        // Se mira al pulsar: cuando la pantalla reciba la tecla, el diálogo ya puede haberse cerrado con ella.
        const nombre = tecla === ' ' ? 'Espacio'
            : tecla === 'Escape' && hayDialogoModalAbierto() ? 'EscapeEnDialogo' : tecla;

        evento.preventDefault();
        // Un número elige un motivo, y la llamada vuelve con el foco ya en el texto. Si no elegía nada, también se suelta.
        const soltar = /^\d$/.test(tecla) ? retencion.retener(evento) : null;
        try {
            await dotNetRef.invokeMethodAsync('RecibirAtajo', nombre);
        } finally {
            soltar?.();
        }
    };

    const soltarFreno = frenarTeclaMantenida();
    const soltarClics = frenarDobleClic();
    document.addEventListener('focusin', alEnfocarElTexto);
    document.addEventListener('keydown', manejador);

    return {
        dispose: () => {
            limpiarPrefijo();
            document.removeEventListener('keydown', manejador);
            soltarFreno();
            soltarClics();
            document.removeEventListener('focusin', alEnfocarElTexto);
            retencion.dispose();
        }
    };
}
