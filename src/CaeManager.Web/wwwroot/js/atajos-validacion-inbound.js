// Atajos de teclado de la pantalla «Validación» de Inbound (tarjeta 8): Espacio/V validar, R rechazar,
// I marcar incompleto, J/K siguiente y anterior, ? ver los atajos y Esc cancelar.
// Mismo motivo que atajos-lista.js: Blazor no captura keydown de document sin interop. La tecla se ignora si el
// foco está en un campo donde se escribe (salvo Esc) y Espacio/Intro se dejan al botón que tenga el foco.
import { hayDialogoModalAbierto } from './atajos-contexto.js';

const TECLAS = new Set([' ', 'v', 'r', 'i', 'j', 'k', '?', 'Escape', 'Enter']);

const TIPOS_INPUT_NO_TEXTO = new Set([
    'checkbox', 'radio', 'button', 'submit', 'reset', 'range', 'color', 'file', 'image'
]);

const SELECTOR_INTERACTIVO = 'button, a[href], select, summary, input, ' +
    '[role="button"], [role="link"], [role="menuitem"], [role="tab"], [role="checkbox"], [role="option"]';

export function registrarAtajosValidacion(dotNetRef) {
    const manejador = async (evento) => {
        // Una tecla mantenida (repeat) no repite el veredicto, y con un diálogo modal abierto solo Escape pasa.
        if (evento.repeat || evento.ctrlKey || evento.metaKey || evento.altKey || evento.defaultPrevented || evento.isComposing) return;
        const tecla = evento.key.length === 1 ? evento.key.toLowerCase() : evento.key;
        if (!TECLAS.has(tecla)) return;
        if (tecla !== 'Escape' && hayDialogoModalAbierto()) return;

        const activo = document.activeElement;
        const enCampoEditable = activo && (
            activo.tagName === 'TEXTAREA' || activo.tagName === 'SELECT' || activo.isContentEditable ||
            (activo.tagName === 'INPUT' && !TIPOS_INPUT_NO_TEXTO.has(activo.type))
        );
        if (enCampoEditable && tecla !== 'Escape') return;

        const enElementoInteractivo = activo && activo !== document.body && activo.matches?.(SELECTOR_INTERACTIVO);
        if ((tecla === ' ' || tecla === 'Enter') && enElementoInteractivo) return;

        // Se mira al pulsar: cuando la pantalla reciba la tecla, el diálogo ya puede haberse cerrado con ella.
        const nombre = tecla === ' ' ? 'Espacio'
            : tecla === 'Escape' && hayDialogoModalAbierto() ? 'EscapeEnDialogo' : tecla;

        evento.preventDefault();
        await dotNetRef.invokeMethodAsync('RecibirAtajo', nombre);
    };

    document.addEventListener('keydown', manejador);

    return {
        dispose: () => document.removeEventListener('keydown', manejador)
    };
}
