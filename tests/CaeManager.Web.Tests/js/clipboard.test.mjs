// Pruebas de src/CaeManager.Web/wwwroot/js/clipboard.js con un navegador falso que guarda el contenido final del
// portapapeles: cada escritura nativa queda pendiente hasta que la prueba la termina, en el orden que quiera.
// Las ejecuta ClipboardJsTests (dotnet test) con el Node de la máquina, sin dependencias.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const ruta = fileURLToPath(new URL('../../../src/CaeManager.Web/wwwroot/js/clipboard.js', import.meta.url));
const fuente = 'data:text/javascript,' + encodeURIComponent(readFileSync(ruta, 'utf8'));

// El contador de peticiones es estado del módulo: cada prueba carga el suyo.
let carga = 0;
async function cargar() {
    const { copiarAlPortapapeles } = await import(`${fuente}#${++carga}`);
    return copiarAlPortapapeles;
}

function navegador() {
    const estado = { portapapeles: '', escrituras: [], respaldos: 0 };
    let area = null;
    globalThis.HTMLElement = class {};
    globalThis.window = { isSecureContext: true, getSelection: () => null };
    Object.defineProperty(globalThis, 'navigator', {
        configurable: true,
        value: {
            clipboard: {
                writeText: texto => new Promise((resolver, rechazar) => estado.escrituras.push({
                    terminar: () => { estado.portapapeles = texto; resolver(); },
                    rechazar: () => rechazar(new Error('permiso denegado'))
                }))
            }
        }
    });
    globalThis.document = {
        activeElement: null,
        body: { appendChild: nodo => { area = nodo; } },
        createElement: () => ({ style: {}, focus() {}, select() {}, remove() {} }),
        execCommand: () => { estado.respaldos++; estado.portapapeles = area.value; return true; }
    };
    return estado;
}

test('una petición sola que el navegador rechaza usa el respaldo', async () => {
    const estado = navegador();
    const copiar = await cargar();

    const copia = copiar('A');
    estado.escrituras[0].rechazar();
    await copia;

    assert.equal(estado.respaldos, 1);
    assert.equal(estado.portapapeles, 'A');
});

test('el rechazo tardío de A no sobrescribe B, que ya había terminado', async () => {
    const estado = navegador();
    const copiar = await cargar();

    const copiaA = copiar('A');
    const copiaB = copiar('B');
    estado.escrituras[1].terminar();
    await copiaB;
    estado.escrituras[0].rechazar();

    await assert.rejects(copiaA, /petición de copia posterior/);
    assert.equal(estado.respaldos, 0);
    assert.equal(estado.portapapeles, 'B');
});

test('la petición posterior conserva su respaldo', async () => {
    const estado = navegador();
    const copiar = await cargar();

    const copiaA = copiar('A');
    const copiaB = copiar('B');
    estado.escrituras[0].rechazar();
    await assert.rejects(copiaA);
    estado.escrituras[1].rechazar();
    await copiaB;

    assert.equal(estado.respaldos, 1);
    assert.equal(estado.portapapeles, 'B');
});
