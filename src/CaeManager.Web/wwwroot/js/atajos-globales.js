// Atajos globales tipo Linear (Fase D): "g" + letra navega, "n" crea aquí,
// "u" sube documentos, "?" abre el chuleta. Blazor no puede capturar keydown a nivel de document
// sin interop porque el foco puede estar en cualquier elemento — mismo
// motivo que atajos-lista.js y buscador-global.js. Registrado una sola vez
// en MainLayout, no por página.
// Debe coincidir exactamente con las claves de CatalogoAtajos.DestinosNavegacion
// (C# no puede leer este array ni viceversa — CatalogoAtajosSincronizadoConJsTests
// vigila el emparejamiento leyendo este fichero como texto).
import { hayDialogoModalAbierto } from './atajos-contexto.js';
import { registrarAtajosFicha } from './atajos-ficha.js';

const TECLAS_DESTINO = ['c', 'e', 't', 'd', 'a', 'b', 'p', 'i', 'v', 'm'];
const VENTANA_PREFIJO_MS = 900;

export function registrarAtajosGlobales(dotNetRef) {
    let prefijoActivo = false;
    let temporizador = null;

    const limpiarPrefijo = () => {
        prefijoActivo = false;
        if (temporizador) {
            clearTimeout(temporizador);
            temporizador = null;
        }
    };

    const manejador = (evento) => {
        if (evento.defaultPrevented || evento.isComposing || hayDialogoModalAbierto()) {
            limpiarPrefijo();
            return;
        }
        const activo = document.activeElement;
        const enCampoEditable = activo && (
            activo.tagName === 'INPUT' || activo.tagName === 'TEXTAREA' || activo.tagName === 'SELECT' ||
            activo.isContentEditable || activo.matches('[role="combobox"]')
        );
        if (enCampoEditable) {
            limpiarPrefijo();
            return;
        }

        // Ctrl/Cmd+K, atajos de lista (j/k/x/Enter) y cualquier combinación
        // con modificador quedan fuera — solo teclas sueltas.
        if (evento.ctrlKey || evento.metaKey || evento.altKey) return;

        const tecla = evento.key;

        if (prefijoActivo) {
            limpiarPrefijo();
            if (TECLAS_DESTINO.includes(tecla)) {
                evento.preventDefault();
                dotNetRef.invokeMethodAsync('IrA', tecla);
            }
            return;
        }

        if (tecla === 'g') {
            prefijoActivo = true;
            temporizador = setTimeout(limpiarPrefijo, VENTANA_PREFIJO_MS);
            return;
        }

        if (tecla === 'n') {
            evento.preventDefault();
            dotNetRef.invokeMethodAsync('CrearAqui');
            return;
        }

        // «u» abre la subida de documentos (Design, 2026-10-17). Como el resto de teclas sueltas, no actúa
        // con foco en un campo editable ni con un diálogo modal abierto (los dos casos salen más arriba).
        if (tecla === 'u') {
            evento.preventDefault();
            dotNetRef.invokeMethodAsync('IrASubir');
            return;
        }

        if (tecla === '?') {
            evento.preventDefault();
            dotNetRef.invokeMethodAsync('AlternarAyuda');
        }
    };

    // El botón ⌨ de la cabecera de listado (CabeceraListado) abre la misma chuleta que «?».
    const alHacerClic = (evento) => {
        if (evento.target.closest?.('[data-abrir-atajos]')) dotNetRef.invokeMethodAsync('AlternarAyuda');
    };

    document.addEventListener('keydown', manejador);
    document.addEventListener('click', alHacerClic);
    // Los atajos de las fichas 360 no necesitan C#: viajan con este registro, que es único.
    const atajosFicha = registrarAtajosFicha();

    return {
        dispose: () => {
            limpiarPrefijo();
            atajosFicha.dispose();
            document.removeEventListener('keydown', manejador);
            document.removeEventListener('click', alHacerClic);
        }
    };
}
