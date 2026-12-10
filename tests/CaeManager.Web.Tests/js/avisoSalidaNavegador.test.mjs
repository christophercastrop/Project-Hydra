// Pruebas de src/CaeManager.Web/wwwroot/js/aviso-salida-navegador.js sin navegador: un historial, una Navigation API y un
// circuito falsos. Lo que fijan: con la pregunta de «cambios sin guardar» abierta, un segundo «atrás»/«adelante» (en el
// mismo sentido o en el contrario) se deshace y NO sustituye al recorrido que espera la respuesta, de modo que «Salir y
// descartar» repite el primero; y cerrada la pregunta con «Seguir editando», el recorrido siguiente sí pasa a ser el que
// se repite. bUnit no ejecuta JavaScript y el E2E con Playwright solo corre en CI.
// Las ejecuta AvisoSalidaNavegadorJsTests (dotnet test) con el Node de la máquina, sin dependencias.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';

const ruta = fileURLToPath(new URL('../../../src/CaeManager.Web/wwwroot/js/aviso-salida-navegador.js', import.meta.url));
const fuente = readFileSync(ruta, 'utf8');

const asentar = async () => { for (let i = 0; i < 12; i++) await new Promise(r => setImmediate(r)); };

/** Un navegador mínimo: historial con entradas, Navigation API, popstate y el script cargado el primero. */
function navegador(urls, indiceInicial) {
    const entradas = urls.map(url => ({ url }));
    let indice = indiceInicial;
    const oyentes = { popstate: [] };
    const oyentesNavigation = [];
    const ctx = {
        URL, console,
        PopStateEvent: class { constructor(tipo, init) { this.type = tipo; this.state = init?.state; } },
        HTMLAnchorElement: class { },
        SVGAElement: class { },
        MouseEvent: class { },
        // Sin esperas reales de 4 s que mantengan vivo el proceso de la prueba.
        setTimeout: (f, ms) => { const t = setTimeout(f, ms); t.unref?.(); return t; },
        addEventListener(tipo, f) { (oyentes[tipo] ??= []).push(f); },
        dispatchEvent(evento) {
            let detenido = false;
            evento.stopImmediatePropagation = () => { detenido = true; };
            for (const f of [...(oyentes[evento.type] ?? [])]) {
                if (detenido) break;
                f(evento);
            }
        },
    };
    ctx.window = ctx;
    ctx.document = { baseURI: 'http://localhost/', addEventListener() { } };
    ctx.location = { get href() { return entradas[indice].url; } };
    ctx.navigation = {
        addEventListener(tipo, f) { if (tipo === 'currententrychange') oyentesNavigation.push(f); },
        get currentEntry() { return { index: indice, url: entradas[indice].url }; },
    };

    const recorrer = delta => setImmediate(() => {
        const destino = indice + delta;
        if (destino < 0 || destino >= entradas.length) return;
        const desde = { url: entradas[indice].url, index: indice };
        indice = destino;
        for (const f of oyentesNavigation) f({ navigationType: 'traverse', from: desde });
        ctx.dispatchEvent({ type: 'popstate', state: null });
    });
    ctx.history = { state: null, go: recorrer, replaceState() { } };

    vm.createContext(ctx);
    vm.runInContext(fuente, ctx);

    // Lo que Blazor ve: se registra después del script, que tiene que ser el primero en popstate.
    const popstateQueLlegaAlResto = [];
    ctx.addEventListener('popstate', () => popstateQueLlegaAlResto.push(ctx.location.href), true);

    return {
        ctx,
        // El usuario pulsa «atrás» (-1) o «adelante» (+1).
        usuario: recorrer,
        get url() { return ctx.location.href; },
        popstateQueLlegaAlResto,
    };
}

/** El lado del servidor: AvisoCambiosSinGuardar + SalidaDelNavegador, con cambios sin guardar. */
function circuito(nav) {
    const estado = { preguntando: false, consultas: 0, destinos: [] };
    estado.referencia = {
        invokeMethodAsync(metodo, ...args) {
            if (metodo === 'HayPreguntaAbierta') return Promise.resolve(estado.preguntando);
            assert.equal(metodo, 'ConsultarSalida');
            estado.consultas++;
            estado.destinos.push(args[0]);
            if (estado.preguntando) return Promise.resolve(true); // «con una pregunta ya abierta tampoco navega»
            estado.preguntando = true;
            return Promise.resolve(true);
        },
    };
    estado.seguirEditando = () => { estado.preguntando = false; };
    estado.descartar = () => { estado.preguntando = false; nav.ctx.talvegAvisoSalida.reanudar(); };
    nav.ctx.talvegAvisoSalida.conectar(estado.referencia);
    return estado;
}

const P = 'http://localhost/anterior', V = 'http://localhost/vista', N = 'http://localhost/siguiente';

test('un «adelante» con la pregunta abierta no sustituye al «atrás» que espera: descartar repite el «atrás»', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav);

    nav.usuario(-1);
    await asentar();
    assert.equal(nav.url, V, 'el «atrás» detenido se deshace');
    assert.equal(servidor.preguntando, true);

    nav.usuario(+1);
    await asentar();
    assert.equal(nav.url, V, 'el «adelante» con la pregunta abierta también se deshace');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [], 'Blazor no ve ninguno de los dos');

    servidor.descartar();
    await asentar();
    assert.equal(nav.url, P, 'salir y descartar repite el primer movimiento, no el segundo');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P], 'Blazor ve el recorrido repetido, una sola vez');
});

test('un segundo «atrás» con la pregunta abierta tampoco cambia lo que se repite', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav);

    nav.usuario(+1);
    await asentar();
    nav.usuario(-1);
    await asentar();
    assert.equal(nav.url, V);

    servidor.descartar();
    await asentar();
    assert.equal(nav.url, N, 'se repite el «adelante» que abrió la pregunta');
});

test('tras «Seguir editando», el recorrido siguiente es el que se repite al descartar', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav);

    nav.usuario(-1);
    await asentar();
    servidor.seguirEditando();
    assert.equal(nav.url, V);

    nav.usuario(+1);
    await asentar();
    assert.equal(nav.url, V);
    assert.equal(servidor.preguntando, true, 'el nuevo recorrido abre una pregunta nueva');

    servidor.descartar();
    await asentar();
    assert.equal(nav.url, N, 'se repite el «adelante», no el «atrás» cuya pregunta se cerró');
});

test('sin pregunta abierta y sin cambios, el recorrido llega a Blazor y no queda nada pendiente', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav);
    servidor.referencia.invokeMethodAsync = () => Promise.resolve(false);

    nav.usuario(-1);
    await asentar();
    assert.equal(nav.url, P);
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P]);

    nav.ctx.talvegAvisoSalida.reanudar();
    await asentar();
    assert.equal(nav.url, P, 'reanudar sin recorrido detenido no se mueve');
});
