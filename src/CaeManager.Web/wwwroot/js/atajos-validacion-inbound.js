// Atajos de teclado de la pantalla «Validación» de Inbound (tarjeta 8): Espacio/V validar, R rechazar,
// I marcar incompleto, J/K siguiente y anterior, ? ver los atajos y Esc cancelar.
// Mismo motivo que atajos-lista.js: Blazor no captura keydown de document sin interop. La tecla se ignora si el
// foco está en un campo donde se escribe (salvo Esc) y Espacio/Intro se dejan al botón que tenga el foco.
import { hayDialogoModalAbierto } from './atajos-contexto.js';

const TECLAS = new Set([' ', 'v', 'r', 'i', 'j', 'k', '?', 'Escape', 'Enter', '1', '2', '3', '4', '5', '6', '7']);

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

export function enfocarAlFinal(id) {
    const campo = document.getElementById(id);
    if (!campo) return;
    campo.focus();
    campo.setSelectionRange(campo.value.length, campo.value.length);
}

export function registrarAtajosValidacion(dotNetRef) {
    const manejador = async (evento) => {
        // Una tecla mantenida (repeat) no repite el veredicto, y con un diálogo modal abierto solo Escape pasa.
        if (evento.repeat || evento.ctrlKey || evento.metaKey || evento.altKey || evento.defaultPrevented || evento.isComposing) return;
        const tecla = evento.key.length === 1 ? evento.key.toLowerCase() : evento.key;
        if (!TECLAS.has(tecla)) return;
        if (tecla !== 'Escape' && hayDialogoModalAbierto()) return;
        // Escape dentro de un diálogo lo atiende el diálogo: si además llegara aquí, reabriría la pregunta que acaba de cerrar.
        if (tecla === 'Escape' && evento.target?.closest?.('[aria-modal="true"]')) return;

        const activo = document.activeElement;
        const enCampoEditable = activo && (
            activo.tagName === 'TEXTAREA' || activo.tagName === 'SELECT' || activo.isContentEditable ||
            (activo.tagName === 'INPUT' && !TIPOS_INPUT_NO_TEXTO.has(activo.type))
        );
        if (enCampoEditable && tecla !== 'Escape') return;

        const enElementoInteractivo = activo && activo !== document.body && activo.matches?.(SELECTOR_INTERACTIVO);
        if ((tecla === ' ' || tecla === 'Enter') && enElementoInteractivo) return;

        evento.preventDefault();
        await dotNetRef.invokeMethodAsync('RecibirAtajo', tecla === ' ' ? 'Espacio' : tecla);
    };

    const soltarFreno = frenarTeclaMantenida();
    document.addEventListener('keydown', manejador);

    return {
        dispose: () => {
            document.removeEventListener('keydown', manejador);
            soltarFreno();
        }
    };
}
