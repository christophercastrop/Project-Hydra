// Descarga en dos pasos de wwwroot/js/descarga-pdf-unido.js: el fichero llega primero y solo se guarda cuando se pide y la
// sección que lo pidió sigue en el documento. La ejecuta DescargaDeFicheroJsTests (node --test).
import { test, mock } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const fuente = readFileSync(fileURLToPath(new URL('../../../src/CaeManager.Web/wwwroot/js/descarga-pdf-unido.js', import.meta.url)), 'utf8');
const { prepararFichero, prepararPdf } = await import('data:text/javascript,' + encodeURIComponent(fuente));

function navegador() {
    const blobs = new Map();
    const guardados = [];
    let siguiente = 0;
    mock.method(URL, 'createObjectURL', (blob) => { const url = 'blob:' + ++siguiente; blobs.set(url, blob); return url; });
    mock.method(URL, 'revokeObjectURL', () => {});
    globalThis.document = {
        createElement: () => ({
            style: {},
            click() { guardados.push({ nombre: this.download, blob: blobs.get(this.href) }); },
            remove() {},
        }),
        body: { appendChild() {} },
    };
    return guardados;
}

const referencia = (texto) => ({ arrayBuffer: async () => new TextEncoder().encode(texto).buffer });

test('el fichero retenido no se guarda hasta que se pide, ni si su sección ya no está en el documento', async () => {
    const guardados = navegador();
    const fichero = await prepararFichero(referencia('Lucía'), 'text/plain; charset=utf-8');
    assert.equal(guardados.length, 0);

    fichero.descargar('evacuacion.txt', { isConnected: false });
    fichero.descargar('evacuacion.txt', null);
    assert.equal(guardados.length, 0);

    fichero.descargar('evacuacion.txt', { isConnected: true });
    assert.equal(guardados.length, 1);
    assert.equal(guardados[0].nombre, 'evacuacion.txt');
    assert.equal(guardados[0].blob.type, 'text/plain; charset=utf-8');
    assert.equal(await guardados[0].blob.text(), 'Lucía');
});

test('un PDF y un TXT preparados a la vez conservan cada uno su contenido y su tipo', async () => {
    const guardados = navegador();
    const [pdf, texto] = await Promise.all([
        prepararPdf(referencia('%PDF')),
        prepararFichero(referencia('lista'), 'text/plain; charset=utf-8'),
    ]);

    texto.descargar('evacuacion.txt', { isConnected: true });
    pdf.descargarPdf('unido.pdf', { isConnected: true });

    assert.deepEqual(guardados.map(g => [g.nombre, g.blob.type]),
        [['evacuacion.txt', 'text/plain; charset=utf-8'], ['unido.pdf', 'application/pdf']]);
    assert.deepEqual(await Promise.all(guardados.map(g => g.blob.text())), ['lista', '%PDF']);
});
