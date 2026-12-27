// Pruebas de src/CaeManager.Web/wwwroot/js/lista-sin-conexion.js y de cómo le cede el aviso ReconnectModal.razor.js, con un
// document y un Blazor falsos: al caer la conexión se enseña la copia de la lista y se esconde la zona con acciones; la zona
// normal solo vuelve con una lista leída después; sin la marca de la página, el diálogo de reconexión se comporta como siempre.
// Las ejecuta ListaSinConexionJsTests (dotnet test) con el Node de la máquina, sin dependencias.
import { test, mock } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const leer = (ruta) => readFileSync(fileURLToPath(new URL('../../../src/CaeManager.Web/' + ruta, import.meta.url)), 'utf8');
const fuente = leer('wwwroot/js/lista-sin-conexion.js');
const { vigilar } = await import('data:text/javascript,' + encodeURIComponent(fuente));
const dialogoFuente = leer('Components/Layout/ReconnectModal.razor.js');

function emisor(extra = {}) {
    const oyentes = {};
    return Object.assign({
        oyentes,
        addEventListener(tipo, f) { (oyentes[tipo] ??= []).push(f); },
        removeEventListener(tipo, f) { oyentes[tipo] = (oyentes[tipo] ?? []).filter(o => o !== f); },
        emitir(tipo, evento = {}) { for (const f of [...(oyentes[tipo] ?? [])]) f(evento); },
    }, extra);
}

const asentar = async () => { for (let i = 0; i < 10; i++) await Promise.resolve(); };

let vigilante;
const fecha = (dias = 0) => new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Madrid' }).format(Date.now() - dias * 86_400_000);
const TITULO = { hoy: 'Dentro a las 08:10 · 2', ayer: 'Dentro ayer a las 08:10 · 2', otro: 'Dentro el 22/12/2026 a las 08:10 · 2' };
const AL_VOLVER = 'AlVolverLaConexionAsync';
function escena(respuestas = [], leida = fecha()) {
    const dias = Object.keys(TITULO).map(dia => ({ dataset: { dia, fecha: leida, titulo: TITULO[dia] }, hidden: false }));
    const cuando = ['perdida', 'rechazada', 'rechazada'].map(c => ({ dataset: { cuando: c }, hidden: false }));
    const con = { hidden: false };
    const sin = emisor({ hidden: true, dataset: {}, querySelectorAll: (s) => s === '[data-dia]' ? dias : cuando, querySelector: () => dias.find(d => !d.hidden) });
    const raiz = {
        isConnected: true,
        dataset: {},
        querySelector: (s) => s.includes('con-conexion') ? con : sin,
    };
    const dialogo = emisor();
    const llamadas = [];
    const pagina = {
        invokeMethodAsync(metodo) {
            llamadas.push(metodo);
            assert.equal(metodo, AL_VOLVER);
            const r = respuestas.shift();
            return r instanceof Error ? Promise.reject(r) : Promise.resolve(r);
        },
    };
    globalThis.document = { title: 'Dentro ahora', getElementById: () => dialogo };
    globalThis.window = emisor();
    globalThis.location = { href: 'https://talveg.test/dentro', recargas: 0, reload() { this.recargas++; } };
    globalThis.fetch = () => Promise.resolve({ ok: true });
    globalThis.Blazor = { intentos: 0, reconnect() { this.intentos++; return Promise.reject(new Error('sin red')); }, resumeCircuit: () => Promise.resolve(false) };
    vigilante = vigilar(raiz, pagina);
    return {
        raiz, con, sin, dialogo, llamadas, pagina, vigilante, respuestas,
        blazor: (state) => dialogo.emitir('components-reconnect-state-changed', { detail: { state } }),
        pulsarRecargar: () => sin.emitir('click', { target: { closest: (s) => s.includes('recargar-lista') ? {} : null } }),
        visibles: () => cuando.filter(c => !c.hidden).map(c => c.dataset.cuando),
        enCopia: () => con.hidden && !sin.hidden,
        normal: () => !con.hidden && sin.hidden,
    };
}

function conReloj(nombre, prueba) {
    test(nombre, async () => {
        mock.timers.enable({ apis: ['setTimeout', 'Date'], now: Date.parse('2026-12-24T09:00:00Z') });
        // El reloj falso se reutiliza: una espera viva de una prueba descuadraría la siguiente.
        try { await prueba(); } finally { vigilante?.dejar(); mock.timers.reset(); }
    });
}

conReloj('al caer la conexión enseña la copia, esconde las acciones y el título deja de decir «ahora»', () => {
    const e = escena();
    assert.equal(e.raiz.dataset.avisoSinConexion, 'propio');
    assert.ok(e.normal());

    e.blazor('show');

    assert.ok(e.enCopia());
    assert.deepEqual(e.visibles(), ['perdida']);
    assert.equal(document.title, TITULO.hoy);
    assert.deepEqual(e.llamadas, [], 'sin conexión no se pide nada');
});

conReloj('al volver, la zona normal espera a la lista nueva', async () => {
    let responder;
    const e = escena([new Promise(r => { responder = r; })]);
    e.blazor('show');
    e.blazor('hide');
    await asentar();
    assert.deepEqual(e.llamadas, [AL_VOLVER]);
    assert.ok(e.enCopia(), 'con la conexión de vuelta pero sin lista nueva no se puede registrar una salida');

    responder(true);
    await asentar();
    assert.ok(e.normal());
    assert.equal(document.title, 'Dentro ahora');
});

conReloj('si la lista no se puede leer al volver, sigue la copia y lo reintenta', async () => {
    const e = escena([false, new Error('fallo'), true]);
    e.blazor('show');
    e.blazor('hide');
    await asentar();
    assert.ok(e.enCopia());
    mock.timers.tick(10_000);
    await asentar();
    assert.ok(e.enCopia());
    mock.timers.tick(10_000);
    await asentar();
    assert.ok(e.normal());
    assert.deepEqual(e.llamadas, [AL_VOLVER, AL_VOLVER, AL_VOLVER]);
});

conReloj('una respuesta que llega tras otra caída no devuelve las acciones', async () => {
    let responder;
    const e = escena([new Promise(r => { responder = r; })]);
    e.blazor('show');
    e.blazor('hide');
    e.blazor('show');
    responder(true);
    await asentar();
    assert.deepEqual(e.llamadas, [AL_VOLVER]);
    assert.ok(e.enCopia());
});

conReloj('cuando Blazor deja de reintentar, lo sigue intentando la página', async () => {
    const e = escena();
    e.blazor('show');
    e.blazor('failed');
    for (let i = 1; i <= 3; i++) {
        mock.timers.tick(10_000);
        await asentar();
        assert.equal(Blazor.intentos, i);
        assert.ok(e.enCopia());
    }
});

conReloj('si el servidor ya no conoce la página, la copia sigue y solo se ofrece recargar', async () => {
    const e = escena();
    e.blazor('show');
    e.blazor('rejected');
    assert.ok(e.enCopia());
    assert.deepEqual(e.visibles(), ['rechazada', 'rechazada']);

    e.sin.emitir('click', { target: { closest: () => null } });
    await asentar();
    assert.equal(location.recargas, 0);
    e.pulsarRecargar();
    await asentar();
    assert.equal(location.recargas, 1);

    window.emitir('online');
    await asentar();
    assert.ok(e.enCopia());
    assert.deepEqual(e.llamadas, []);
});

for (const [caso, respuesta] of [
    ['sin red', () => Promise.reject(new Error('sin red'))],
    ['con el servidor en error', () => Promise.resolve({ ok: false, type: 'basic' })],
]) {
    conReloj(`${caso} no se recarga: la lista se perdería`, async () => {
        const e = escena();
        e.blazor('rejected');
        globalThis.fetch = respuesta;
        e.pulsarRecargar();
        await asentar();
        assert.equal(location.recargas, 0);
        assert.ok(e.enCopia());
        assert.deepEqual(e.visibles(), ['perdida']);

        globalThis.fetch = () => Promise.resolve({ ok: false, type: 'opaqueredirect' });
        mock.timers.tick(10_000);
        await asentar();
        assert.deepEqual(e.visibles(), ['rechazada', 'rechazada'], 'cuando responde, se vuelve a ofrecer');
        assert.equal(location.recargas, 0, 'no recarga por su cuenta');
        e.pulsarRecargar();
        await asentar();
        assert.equal(location.recargas, 1);
    });
}

conReloj('si la red se cae otra vez con la página ya rechazada, deja de ofrecer recargar', async () => {
    const e = escena();
    e.blazor('rejected');
    window.emitir('offline');
    assert.ok(e.enCopia());
    assert.deepEqual(e.visibles(), ['perdida']);
    mock.timers.tick(10_000);
    await asentar();
    assert.deepEqual(e.visibles(), ['rechazada', 'rechazada']);
    assert.equal(location.recargas, 0);
});

test('no usa ningún almacén del navegador', () => {
    assert.doesNotMatch(fuente, /localStorage|sessionStorage|indexedDB|caches|cookie|serviceWorker/);
});

conReloj('reconectar a mano y que el servidor lo rechace también lleva a recargar', async () => {
    const e = escena();
    Blazor.reconnect = () => Promise.resolve(false);
    e.blazor('show');
    e.blazor('failed');
    mock.timers.tick(10_000);
    await asentar();
    assert.deepEqual(e.visibles(), ['rechazada', 'rechazada']);
});

conReloj('un corte que solo nota el navegador no deja la página atascada en la copia', async () => {
    const e = escena([true, true]);
    window.emitir('offline');
    assert.ok(e.enCopia());
    window.emitir('online');
    await asentar();
    assert.ok(e.normal());

    window.emitir('offline');
    mock.timers.tick(10_000);
    await asentar();
    assert.ok(e.normal(), 'si el servidor contesta, había conexión');
});

conReloj('al dejar la página se desengancha y no toca el título de la siguiente', async () => {
    const e = escena([true]);
    e.blazor('show');
    document.title = 'Otra página';
    e.vigilante.dejar();
    assert.equal(document.title, 'Otra página');
    assert.equal('avisoSinConexion' in e.raiz.dataset, false);
    e.blazor('hide');
    window.emitir('offline');
    mock.timers.tick(60_000);
    await asentar();
    assert.deepEqual(e.llamadas, []);
});

conReloj('si Blazor monta la página de nuevo, la vigilancia anterior se retira y la zona normal vuelve', () => {
    const e = escena();
    e.blazor('show');
    vigilar(e.raiz, e.pagina);
    assert.ok(e.normal());
    assert.equal(e.raiz.dataset.avisoSinConexion, 'propio');
    assert.equal(e.dialogo.oyentes['components-reconnect-state-changed'].length, 1);
});

conReloj('una retirada tardía de la vigilancia anterior no quita la marca de la nueva', () => {
    const e = escena();
    const nueva = vigilar(e.raiz, e.pagina);
    e.vigilante.dejar();
    assert.equal(e.raiz.dataset.avisoSinConexion, 'propio');
    nueva.dejar();
    assert.equal('avisoSinConexion' in e.raiz.dataset, false);
});

for (const [dias, dia] of [[0, 'hoy'], [1, 'ayer'], [2, 'otro'], [-1, 'otro']]) {
    conReloj(`con una lista de hace ${dias} días dice «${dia}»`, () => {
        const e = escena([], fecha(dias));
        e.blazor('show');
        assert.equal(document.title, TITULO[dia]);
    });
}

conReloj('si llega la medianoche peninsular con la copia a la vista, «hoy» pasa a «ayer»', async () => {
    const e = escena([true]);
    e.blazor('show');
    mock.timers.tick(14 * 3_600_000 - 60_000); // las 23:59 en hora peninsular
    assert.equal(document.title, TITULO.hoy);
    mock.timers.tick(120_000);
    assert.equal(document.title, TITULO.ayer);
    e.blazor('hide');
    await asentar();
    assert.equal(document.title, 'Dentro ahora');
});

let copias = 0;
async function abrirDialogo(conMarca) {
    const dialogo = emisor({
        open: false,
        aperturas: 0,
        showModal() { this.open = true; this.aperturas++; },
        close() { this.open = false; },
        classList: { add() {}, remove() {}, replace() {} },
        style: { display: '', removeProperty(p) { this[p] = ''; } },
    });
    globalThis.document = emisor({
        getElementById: (id) => id === 'components-reconnect-modal' ? dialogo : emisor(),
        querySelector: (s) => s === '[data-aviso-sin-conexion="propio"]' && conMarca.valor ? {} : null,
    });
    // El módulo se engancha al cargarse: cada prueba necesita su copia.
    await import('data:text/javascript,' + encodeURIComponent(dialogoFuente + `\n// copia ${++copias}`));
    return { dialogo, blazor: (state) => dialogo.emitir('components-reconnect-state-changed', { detail: { state } }) };
}

test('sin la marca, el diálogo de reconexión se abre y se cierra como siempre', async () => {
    const { dialogo, blazor } = await abrirDialogo({ valor: false });
    blazor('show');
    assert.ok(dialogo.open);
    assert.equal(dialogo.style.display, '');
    blazor('hide');
    assert.equal(dialogo.open, false);
    blazor('failed');
    assert.equal(document.oyentes.visibilitychange.length, 1);
    blazor('rejected');
    assert.ok(dialogo.open);
});

test('con la marca no se abre ni se ve, y en la página siguiente vuelve a hacerlo', async () => {
    const marca = { valor: true };
    const { dialogo, blazor } = await abrirDialogo(marca);
    for (const estado of ['show', 'retrying', 'failed', 'rejected', 'hide']) {
        blazor(estado);
        assert.equal(dialogo.aperturas, 0, estado);
        assert.equal(dialogo.style.display, 'none', estado);
    }

    marca.valor = false;
    blazor('show');
    assert.ok(dialogo.open);
    assert.equal(dialogo.style.display, '');
});
