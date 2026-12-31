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

const rutaModulo = nombre => new URL('../../../src/CaeManager.Web/wwwroot/js/' + nombre, import.meta.url);
const modulo = 'data:text/javascript,' + encodeURIComponent(readFileSync(rutaModulo('descarga-archivo.js'), 'utf8'));
const { descargar } = await import(modulo);

for (const aceptar of [false, true]) {
    test('la descarga con firma dudosa ' + (aceptar ? 'repite con la referencia' : 'se cancela antes de recibir el ZIP'), async () => {
        const guardados = navegador();
        const peticiones = [];
        const preguntas = [];
        globalThis.window = { confirm: aviso => { preguntas.push(aviso); return aceptar; } };
        globalThis.fetch = async (ruta, opciones) => {
            peticiones.push([ruta, opciones.headers?.['X-Confirmar-Firmas']]);
            return peticiones.length === 1
                ? new Response('Falta verificar la firma externa', { status: 409, headers: { 'X-Revision-Firmas': 'actual' } })
                : new Response('zip');
        };
        const ruta = '/empresas/123/paquete-documental.zip?cliente=456';
        const resultado = await descargar(ruta, 'empresa.zip');
        assert.deepEqual(preguntas, ['Falta verificar la firma externa']);
        assert.deepEqual(peticiones, aceptar ? [[ruta, undefined], [ruta, 'actual']] : [[ruta, undefined]]);
        assert.equal(resultado.ok, aceptar);
        assert.equal(guardados.length, aceptar ? 1 : 0);
    });
}

test('los enlaces download al PDF y al ZIP de Visita muestran la pregunta en vez de guardar el aviso', async () => {
    const guardados = navegador();
    let alPulsar;
    document.addEventListener = (_, fn) => { alPulsar = fn; };
    globalThis.location = { origin: 'https://talveg.test' };
    const preguntas = [];
    globalThis.window = { confirm: motivo => { preguntas.push(motivo); return false; }, alert: () => {} };
    globalThis.fetch = async () => new Response('Varias firmas', { status: 409, headers: { 'X-Revision-Firmas': 'actual' } });
    const enlaces = readFileSync(rutaModulo('descargas-con-firma.js'), 'utf8')
        .replace("'./descarga-archivo.js'", JSON.stringify(modulo));
    await import('data:text/javascript,' + encodeURIComponent(enlaces));
    for (const pathname of ['/documentos/abc/archivo', '/visitas/def/paquete-documental.zip', '/otro']) {
        let interceptado = false;
        const enlace = { origin: location.origin, pathname, search: '' };
        await alPulsar({ target: { closest: () => enlace }, preventDefault() { interceptado = true; } });
        assert.equal(interceptado, pathname !== '/otro');
    }
    assert.deepEqual(preguntas, ['Varias firmas', 'Varias firmas']);
    assert.equal(guardados.length, 0);
});

const fuenteZip = readFileSync(rutaModulo('exportacion-completa.js'), 'utf8');
const { descargar: descargarZip } = await import('data:text/javascript,' + encodeURIComponent(fuenteZip));
const zip = () => ({ stream: async () => new Blob(['zip']).stream() });

test('la exportación completa solo confirma el enlace tras ofrecer todos los bytes', async t => {
    const enlaces = navegador();
    t.mock.method(globalThis, 'setTimeout', fn => fn());
    assert.equal(await descargarZip(zip(), 'datos.zip', 3, { isConnected: true }), true);
    assert.equal(enlaces.length, 1);
    assert.equal(enlaces[0].nombre, 'datos.zip');
    assert.equal(enlaces[0].blob.size, 3);
});

test('la exportación completa informa de una vista retirada y no ofrece el enlace', async () => {
    const enlaces = navegador();
    assert.equal(await descargarZip(zip(), 'datos.zip', 3, { isConnected: false }), false);
    assert.equal(enlaces.length, 0);
});

test('un ZIP truncado o un error de lectura impide ofrecer el enlace', async () => {
    const enlaces = navegador();
    await assert.rejects(descargarZip(zip(), 'datos.zip', 4, { isConnected: true }), /ZIP incompleto/);
    const roto = { stream: async () => new ReadableStream({
        start(control) {
            control.enqueue(new Uint8Array([1]));
            control.error(new Error('lectura fallida'));
        },
    }) };
    await assert.rejects(descargarZip(roto, 'datos.zip', 3, { isConnected: true }), /lectura fallida/);
    assert.equal(enlaces.length, 0);
});
