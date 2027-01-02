// Pruebas de src/CaeManager.Web/wwwroot/js/lista-sin-conexion.js y de cómo le cede el aviso ReconnectModal.razor.js, con un
// document y un Blazor falsos: al caer la conexión se enseña la copia de la lista y se esconde la zona con acciones; la zona
// normal solo vuelve con una lista leída después; sin la marca de la página, el diálogo de reconexión se comporta como siempre.
// Las ejecuta ListaSinConexionJsTests (dotnet test) con el Node de la máquina, sin dependencias.
import { test, mock } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { setFlagsFromString } from 'node:v8';
import { runInNewContext } from 'node:vm';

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
const AL_VERSE = 'AlVolverAVerseAsync';
function escena(respuestas = [], leida = fecha()) {
    const dias = Object.keys(TITULO).map(dia => ({ dataset: { dia, fecha: leida, titulo: TITULO[dia] }, hidden: false }));
    const cuando = ['perdida', 'actualizando', 'rechazada', 'rechazada'].map(c => ({ dataset: { cuando: c }, hidden: false }));
    const con = { hidden: false, querySelector: () => null };
    const sin = emisor({ hidden: true, dataset: {}, querySelectorAll: (s) => s === '[data-dia]' ? dias : cuando, querySelector: () => dias.find(d => !d.hidden) });
    const raiz = {
        isConnected: true,
        dataset: {},
        querySelector: (s) => s.includes('con-conexion') ? con : sin,
    };
    const dialogo = emisor();
    const llamadas = [];
    const cortes = []; // lo que se le dice a la página en cada vuelta: si hubo corte
    const pagina = {
        invokeMethodAsync(metodo, ...datos) {
            llamadas.push(metodo);
            if (metodo === AL_VOLVER) cortes.push(...datos);
            if (metodo === AL_VERSE) return Promise.resolve();
            assert.equal(metodo, AL_VOLVER);
            const r = respuestas.shift();
            return r instanceof Error ? Promise.reject(r) : Promise.resolve(r);
        },
    };
    globalThis.document = emisor({ title: 'Dentro ahora', visibilityState: 'visible', getElementById: () => dialogo });
    globalThis.window = emisor();
    globalThis.location = { href: 'https://talveg.test/dentro', recargas: 0, reload() { this.recargas++; } };
    globalThis.fetch = () => Promise.resolve({ ok: true });
    globalThis.Blazor = { intentos: 0, reconnect() { this.intentos++; return Promise.reject(new Error('sin red')); }, resumeCircuit: () => Promise.resolve(false) };
    vigilante = vigilar(raiz, pagina);
    return {
        raiz, con, sin, dialogo, llamadas, cortes, pagina, vigilante, respuestas,
        blazor: (state) => dialogo.emitir('components-reconnect-state-changed', { detail: { state } }),
        verse: (estado) => { document.visibilityState = estado; document.emitir('visibilitychange'); },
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
    assert.deepEqual(e.cortes, [true]);
    assert.ok(e.enCopia(), 'con la conexión de vuelta pero sin lista nueva no se puede registrar una salida');

    responder(true);
    await asentar();
    assert.ok(e.normal());
    assert.equal(document.title, 'Dentro ahora');
});

conReloj('el resultado de una salida durante el corte recibe el foco solo al volver a ser visible', async () => {
    const e = escena([true, true]);
    document.activeElement = document.body = {};
    let focos = 0;
    e.con.querySelector = selector => {
        assert.equal(selector, '[data-pieza="presentes-resultado"]');
        return { focus() { assert.ok(e.normal()); focos++; } };
    };
    e.blazor('show');
    assert.equal(focos, 0);
    e.blazor('hide');
    await asentar();
    assert.equal(focos, 1);
    e.blazor('show');
    document.activeElement = {};
    e.blazor('hide');
    await asentar();
    assert.equal(focos, 1, 'no roba el foco de otro control');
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

conReloj('al volver a verse la pestaña pide la lista en el acto; oculta, con la conexión caída o ya dejada, no', async () => {
    const e = escena();
    e.verse('hidden');
    await asentar();
    assert.deepEqual(e.llamadas, []);

    e.verse('visible');
    await asentar();
    assert.deepEqual(e.llamadas, [AL_VERSE]);

    e.blazor('show');
    e.verse('visible');
    await asentar();
    assert.deepEqual(e.llamadas, [AL_VERSE], 'sin conexión no se pide nada');

    e.vigilante.dejar();
    assert.equal(document.oyentes.visibilitychange.length, 0);
});

conReloj('con la página ya rechazada, volver a verse la pestaña no pide nada', async () => {
    const e = escena();
    e.blazor('show');
    e.blazor('rejected');
    e.verse('hidden');
    e.verse('visible');
    await asentar();
    assert.deepEqual(e.llamadas, []);
});

// Un título como el del navegador (al leerlo junta los espacios) y un MutationObserver que solo se entera si vigila la cabecera.
// Los avisos se entregan aparte, como hace el navegador, y con tope: un vigía que se avise a sí mismo no llega a parar.
function conVigia(prueba) {
    return async () => {
        let vigia = null;
        let pendientes = [];
        globalThis.MutationObserver = class {
            constructor(aviso) { this.aviso = aviso; }
            observe(nodo) { this.nodo = nodo; vigia = this; }
            disconnect() { if (vigia === this) vigia = null; pendientes = []; }
            takeRecords() { return pendientes.splice(0); }
        };
        const entregar = () => {
            for (let vuelta = 0; pendientes.length; vuelta++) {
                assert.ok(vuelta < 20, 'el vigía del título se llama a sí mismo sin fin');
                vigia?.aviso(pendientes.splice(0));
            }
        };
        const preparar = (respuestas) => {
            const e = escena(respuestas);
            let titulo = 'Dentro ahora — TALVEG';
            document.head = { nodeName: 'HEAD' };
            Object.defineProperty(document, 'title', {
                get: () => titulo,
                set: (valor) => {
                    titulo = valor.replace(/\s+/g, ' ').trim();
                    if (vigia?.nodo === document.head) pendientes.push({ target: { nodeName: 'TITLE' }, addedNodes: [] });
                },
            });
            const escribir = (valor) => { document.title = valor; entregar(); };
            return { ...e, escribir, entregar, vigilando: () => vigia !== null };
        };
        try {
            await prueba(preparar);
        } finally {
            delete globalThis.MutationObserver;
        }
    };
}

conReloj('un título escrito tarde con la copia a la vista no dice «ahora», y al volver se devuelve el último', conVigia(async (preparar) => {
    const e = preparar([true]);
    e.blazor('show');
    e.escribir('Dentro ahora — Planta Norte');
    assert.equal(document.title, TITULO.hoy);
    assert.ok(e.vigilando());

    e.blazor('hide');
    await asentar();
    assert.equal(document.title, 'Dentro ahora — Planta Norte');
    assert.equal(e.vigilando(), false, 'con la zona normal el título vuelve a ser de la aplicación');
}));

conReloj('si la aplicación escribe el mismo título que el de la copia, ese es el que queda al volver', conVigia(async (preparar) => {
    const e = preparar([true]);
    e.blazor('show');
    e.escribir(TITULO.hoy);
    e.blazor('hide');
    await asentar();
    assert.equal(document.title, TITULO.hoy);
}));

conReloj('tras reescribirse el título varias veces, el de la copia no reaparece al volver', conVigia(async (preparar) => {
    const e = preparar([true]);
    e.blazor('show');
    e.escribir('Dentro ahora — una');
    e.escribir('Dentro ahora — otra');
    e.blazor('hide');
    await asentar();
    // En tramos y dejando asentar las promesas, como en el navegador.
    for (let t = 0; t < 1_200; t++) {
        mock.timers.tick(100);
        await asentar();
    }
    assert.equal(document.title, 'Dentro ahora — otra');
}));

conReloj('un título de la copia con dos espacios seguidos no deja la pestaña dando vueltas', conVigia(async (preparar) => {
    const e = preparar([true]);
    e.raiz.querySelector('[data-zona="sin-conexion"]').querySelector().dataset.titulo = 'Dentro  a las 08:10';
    e.blazor('show');
    e.escribir('Dentro ahora — una');
    e.entregar();
    assert.equal(document.title, 'Dentro a las 08:10');

    e.blazor('hide');
    await asentar();
    assert.equal(document.title, 'Dentro ahora — una');
}));

conReloj('al despertar tras dos minutos oculta, se enseña la copia con su aviso hasta que llega la lista', async () => {
    let responder;
    const e = escena([new Promise(r => { responder = r; })]);
    e.verse('hidden');
    mock.timers.tick(120_000);
    e.verse('visible');
    assert.ok(e.enCopia(), 'con la conexión quizá muerta no se ofrece registrar salidas');
    assert.deepEqual(e.visibles(), ['actualizando'], 'no consta que la conexión se haya perdido');
    assert.equal(document.title, TITULO.hoy);
    assert.deepEqual(e.llamadas, [AL_VOLVER]);
    assert.deepEqual(e.cortes, [false], 'la página no puede decir «Conexión recuperada»');

    responder(true);
    await asentar();
    assert.ok(e.normal());
});

for (const estado of ['show', 'failed', 'paused']) {
    conReloj(`si al despertar resulta que la conexión se había perdido (${estado}), se dice, y al volver también`, async () => {
        const e = escena([new Promise(() => {}), true]);
        e.verse('hidden');
        mock.timers.tick(120_000);
        e.verse('visible');
        e.blazor(estado);
        assert.deepEqual(e.visibles(), ['perdida']);

        e.blazor('hide');
        await asentar();
        assert.ok(e.normal());
        assert.deepEqual(e.cortes, [false, true]);
    });
}

conReloj('si la primera lectura al despertar falla, sigue actualizando y lo reintenta', async () => {
    const e = escena([false, true]);
    e.verse('hidden');
    mock.timers.tick(120_000);
    e.verse('visible');
    await asentar();
    assert.deepEqual(e.visibles(), ['actualizando']);

    mock.timers.tick(10_000);
    await asentar();
    assert.ok(e.normal());
    assert.deepEqual(e.cortes, [false, false]);
});

conReloj('si se vuelve a ocultar un rato largo antes de que llegue la lista, la respuesta de entonces ya no vale', async () => {
    const responder = [];
    const pendiente = () => new Promise(r => { responder.push(r); });
    const e = escena([pendiente(), pendiente()]);
    e.verse('hidden');
    mock.timers.tick(120_000);
    e.verse('visible');
    e.verse('hidden');
    mock.timers.tick(600_000);
    e.verse('visible');

    responder[0](true);
    await asentar();
    assert.ok(e.enCopia(), 'esa lista es de hace diez minutos');
    assert.deepEqual(e.llamadas, [AL_VOLVER, AL_VOLVER]);
    assert.deepEqual(e.cortes, [false, false]);

    responder[1](true);
    await asentar();
    assert.ok(e.normal());
});

conReloj('con la conexión caída o tras un rato corto oculta, volver a verse no pide otra lista', async () => {
    const e = escena([new Promise(() => {})]);
    e.verse('hidden');
    mock.timers.tick(120_000);
    e.verse('visible');
    e.verse('hidden');
    mock.timers.tick(5_000);
    e.verse('visible');
    assert.deepEqual(e.llamadas, [AL_VOLVER]);

    e.blazor('show');
    e.verse('hidden');
    mock.timers.tick(600_000);
    e.verse('visible');
    await asentar();
    assert.deepEqual(e.llamadas, [AL_VOLVER]);
    assert.deepEqual(e.visibles(), ['perdida']);
});

conReloj('un rato largo oculta no cuenta para la vez siguiente', async () => {
    const e = escena([true]);
    e.verse('hidden');
    mock.timers.tick(120_000);
    e.verse('visible');
    await asentar();
    e.verse('hidden');
    mock.timers.tick(5_000);
    e.verse('visible');
    await asentar();
    assert.ok(e.normal());
    assert.deepEqual(e.llamadas, [AL_VOLVER, AL_VERSE]);
});

conReloj('si la hora del aparato retrocede mientras está oculta, tampoco se fía de la lista', async () => {
    const e = escena([new Promise(() => {})]);
    e.verse('hidden');
    mock.timers.setTime(Date.now() - 3_600_000);
    e.verse('visible');
    assert.ok(e.enCopia());
    assert.deepEqual(e.visibles(), ['actualizando']);
});

conReloj('oculta menos de dos minutos, la página sigue a la vista mientras se relee', async () => {
    const e = escena();
    e.verse('hidden');
    mock.timers.tick(119_000);
    e.verse('visible');
    await asentar();
    assert.ok(e.normal());
    assert.deepEqual(e.llamadas, [AL_VERSE]);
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

conReloj('una vigilancia dejada no retiene la raíz de su página', async () => {
    setFlagsFromString('--expose_gc');
    const recoger = runInNewContext('gc');
    const raiz = (() => { const e = escena(); e.vigilante.dejar(); return new WeakRef(e.raiz); })();
    vigilante = undefined;
    await new Promise(seguir => setImmediate(seguir));
    recoger();
    assert.equal(raiz.deref(), undefined);
});
