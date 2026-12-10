// Pruebas de src/CaeManager.Web/wwwroot/js/aviso-salida-navegador.js sin navegador: un historial, una Navigation API y un
// circuito falsos. Lo que fijan, con consultas al circuito que NO se resuelven enseguida (es donde estaban las carreras):
//   - con la pregunta de «cambios sin guardar» abierta, un segundo «atrás»/«adelante» (en el mismo sentido o en el
//     contrario) se deshace y NO sustituye al recorrido que espera: «Salir y descartar» repite el primero;
//   - dos recorridos antes de que conteste el primero: solo se consulta uno, el otro se deshace sin consultar;
//   - «Salir y descartar» con una consulta aún en vuelo (con y sin Navigation API) y el hueco del descarte a medias en
//     el servidor: lo que contesta el circuito después ya no deshace nada ni cambia el destino confirmado;
//   - tras «Seguir editando», el recorrido siguiente es el que se repite; con el circuito mudo, una sola espera por navegación.
// bUnit no ejecuta JavaScript y el E2E con Playwright solo corre en CI.
// Las ejecuta AvisoSalidaNavegadorJsTests (dotnet test) con el Node de la máquina, sin dependencias.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';

const ruta = fileURLToPath(new URL('../../../src/CaeManager.Web/wwwroot/js/aviso-salida-navegador.js', import.meta.url));
const fuente = readFileSync(ruta, 'utf8');

const asentar = async () => { for (let i = 0; i < 40; i++) await new Promise(r => setImmediate(r)); };

const SIGUE = 0, DETENIDA = 1, YA_PREGUNTABA = 2;

/**
 * Un navegador mínimo: historial con entradas, Navigation API (opcional), popstate y el script cargado el primero.
 * Los saltos del historial son asíncronos, de uno en uno, y se calculan contra la entrada en la que está el navegador
 * cuando les toca, como el real. Los temporizadores del script no corren solos: la prueba los vence.
 */
function navegador(urls, indiceInicial, { navigationApi = true } = {}) {
    const entradas = urls.map((url, i) => ({ url, key: 'k' + i }));
    let indice = indiceInicial;
    const oyentes = { popstate: [] };
    const oyentesNavigation = [];
    const temporizadores = [];
    const registro = { replaceState: [], navigateTo: [] };
    const ctx = {
        URL, console,
        PopStateEvent: class { constructor(tipo, init) { this.type = tipo; this.state = init?.state; } },
        HTMLAnchorElement: class { },
        SVGAElement: class { },
        MouseEvent: class { },
        setTimeout: (f, ms) => { temporizadores.push({ f, ms, vencido: false }); return temporizadores.length; },
        addEventListener(tipo, f) { (oyentes[tipo] ??= []).push(f); },
        dispatchEvent(evento) {
            let detenido = false;
            evento.stopImmediatePropagation = () => { detenido = true; };
            for (const f of [...(oyentes[evento.type] ?? [])]) {
                if (detenido) break;
                f(evento);
            }
        },
        Blazor: { navigateTo(url, opciones) { registro.navigateTo.push({ url, opciones }); } },
    };
    ctx.window = ctx;
    ctx.document = { baseURI: 'http://localhost/', addEventListener() { } };
    ctx.location = { get href() { return entradas[indice].url; } };
    if (navigationApi) {
        ctx.navigation = {
            addEventListener(tipo, f) { if (tipo === 'currententrychange') oyentesNavigation.push(f); },
            get currentEntry() { return { key: entradas[indice].key, index: indice, url: entradas[indice].url }; },
            entries() { return entradas.map((e, i) => ({ key: e.key, index: i, url: e.url })); },
        };
    }

    // Una sola cola de saltos (el navegador no hace dos a la vez); cada uno se resuelve al llegarle el turno.
    let cola = Promise.resolve();
    const recorrer = delta => {
        cola = cola.then(() => new Promise(resolver => setImmediate(() => {
            const destino = indice + delta;
            if (destino >= 0 && destino < entradas.length) {
                const desde = { url: entradas[indice].url, index: indice, key: entradas[indice].key };
                indice = destino;
                for (const f of oyentesNavigation) f({ navigationType: 'traverse', from: desde });
                ctx.dispatchEvent({ type: 'popstate', state: null });
            }
            resolver();
        })));
    };
    ctx.history = {
        state: null,
        go: recorrer,
        replaceState(estado, titulo, url) { registro.replaceState.push(url); entradas[indice].url = url; },
    };

    vm.createContext(ctx);
    vm.runInContext(fuente, ctx);

    // Lo que Blazor ve: se registra después del script, que tiene que ser el primero en popstate.
    const popstateQueLlegaAlResto = [];
    ctx.addEventListener('popstate', () => popstateQueLlegaAlResto.push(ctx.location.href), true);

    return {
        ctx,
        registro,
        // El usuario pulsa «atrás» (-1) o «adelante» (+1).
        usuario: recorrer,
        get url() { return ctx.location.href; },
        popstateQueLlegaAlResto,
        // Vence los temporizadores de esa duración que aún no lo hicieron.
        vencer(ms) { for (const t of temporizadores) if (t.ms === ms && !t.vencido) { t.vencido = true; t.f(); } },
        temporizadoresDe: ms => temporizadores.filter(t => t.ms === ms).length,
    };
}

/**
 * El lado del servidor (AvisoCambiosSinGuardar + SalidaDelNavegador): decide en el momento de recibir la consulta, en orden,
 * y la respuesta puede retenerse hasta liberar(), como una red lenta.
 */
function circuito(nav, { hayCambios = true } = {}) {
    const servidor = {
        hayCambios,
        preguntando: false,
        descartando: false,
        retener: false,
        consultas: [],
        retenidas: [],
        mudo: false,
    };
    servidor.referencia = {
        invokeMethodAsync(metodo, ...args) {
            assert.equal(metodo, 'ConsultarSalida');
            servidor.consultas.push(args[0]);
            if (servidor.mudo) return new Promise(() => { });
            let resultado;
            if (servidor.preguntando || servidor.descartando) resultado = YA_PREGUNTABA;
            else if (servidor.hayCambios) { servidor.preguntando = true; resultado = DETENIDA; }
            else resultado = SIGUE;
            if (!servidor.retener) return Promise.resolve(resultado);
            return new Promise(resolver => servidor.retenidas.push(() => resolver(resultado)));
        },
    };
    servidor.liberar = () => { const r = servidor.retenidas.splice(0); r.forEach(f => f()); };
    servidor.seguirEditando = () => { servidor.preguntando = false; };
    // «Salir y descartar» en dos tiempos: el componente baja la pregunta y aún tarda en repetir el recorrido.
    servidor.empezarDescarte = () => { servidor.preguntando = false; servidor.descartando = true; };
    servidor.terminarDescarte = () => { servidor.descartando = false; nav.ctx.talvegAvisoSalida.reanudar(); };
    servidor.descartar = () => { servidor.empezarDescarte(); servidor.terminarDescarte(); };
    nav.ctx.talvegAvisoSalida.conectar(servidor.referencia);
    return servidor;
}

const PP = 'http://localhost/mas-anterior', P = 'http://localhost/anterior', V = 'http://localhost/vista', N = 'http://localhost/siguiente';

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

test('sin cambios, el recorrido llega a Blazor y no queda nada pendiente', async () => {
    const nav = navegador([P, V, N], 1);
    circuito(nav, { hayCambios: false });

    nav.usuario(-1);
    await asentar();
    assert.equal(nav.url, P);
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P]);

    nav.ctx.talvegAvisoSalida.reanudar();
    await asentar();
    assert.equal(nav.url, P, 'reanudar sin recorrido detenido no se mueve');
});

test('carrera 1: dos recorridos antes de que conteste el primero consultan una sola vez y descartar repite el primero', async () => {
    const nav = navegador([PP, P, V, N], 2);
    const servidor = circuito(nav);
    servidor.retener = true;

    nav.usuario(-1);   // V -> P, consulta en vuelo
    nav.usuario(-1);   // P -> PP antes de que conteste
    await asentar();
    assert.equal(servidor.consultas.length, 1, 'el segundo no consulta: un solo recorrido en vuelo');
    assert.equal(nav.url, V, 'el segundo se deshace sin esperar a nadie');

    servidor.liberar();
    await asentar();
    assert.equal(nav.url, V);
    assert.equal(servidor.preguntando, true);
    assert.deepEqual(nav.popstateQueLlegaAlResto, []);

    servidor.descartar();
    await asentar();
    assert.equal(nav.url, P, 'se repite el primer «atrás», no el segundo');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P]);
});

test('carrera 1: «atrás» y «adelante» seguidos con la consulta en vuelo dejan la vista como estaba y descartar repite el «atrás»', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav);
    servidor.retener = true;

    nav.usuario(-1);
    nav.usuario(+1);
    await asentar();
    servidor.liberar();
    await asentar();
    assert.equal(nav.url, V);
    assert.equal(servidor.consultas.length, 1);

    servidor.descartar();
    await asentar();
    assert.equal(nav.url, P);
});

test('dos recorridos con la consulta en vuelo y nada que perder: ninguno llega a Blazor, la vista no se mueve', async () => {
    const nav = navegador([PP, P, V], 2);
    const servidor = circuito(nav, { hayCambios: false });
    servidor.retener = true;

    nav.usuario(-1);
    nav.usuario(-1);
    await asentar();
    servidor.liberar();
    await asentar();

    assert.equal(nav.url, V, 'el usuario fue y volvió: sigue en la vista');
    assert.deepEqual(nav.popstateQueLlegaAlResto, []);
});

test('carrera 2: «Salir y descartar» mientras el segundo recorrido espera al circuito repite el primero y la respuesta tardía no mueve nada', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav);

    nav.usuario(-1);
    await asentar();
    assert.equal(nav.url, V);

    servidor.retener = true;
    nav.usuario(+1);                 // consulta en vuelo: el servidor ya contestó «ya preguntaba»
    await asentar();
    assert.equal(servidor.consultas.length, 2);

    servidor.descartar();            // el usuario responde antes de que llegue la respuesta del segundo
    await asentar();
    assert.equal(nav.url, P, 'se repite el primer recorrido');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P]);

    servidor.liberar();              // llega tarde
    await asentar();
    assert.equal(nav.url, P, 'la respuesta tardía no deshace ni cambia el destino confirmado');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P]);
});

test('carrera 2 sin Navigation API: la respuesta tardía no restaura la URL de la vista después de la navegación confirmada', async () => {
    const nav = navegador([V, P, N], 0, { navigationApi: false });
    // Sin Navigation API el navegador no dice de dónde viene: se parte de la URL de la vista cargada al inicio.
    const servidor = circuito(nav);

    nav.usuario(+1);                 // V -> P: popstate sin recorrido conocido
    await asentar();
    assert.deepEqual(nav.registro.replaceState, [V], 'la entrada de destino pasa a decir la vista');
    assert.equal(servidor.preguntando, true);

    servidor.retener = true;
    nav.usuario(+1);                 // un segundo movimiento: consulta en vuelo, el servidor ya contestó «ya preguntaba»
    await asentar();
    servidor.descartar();            // «Salir y descartar» antes de que llegue
    await asentar();
    assert.deepEqual(nav.registro.navigateTo.map(n => n.url), [P], 'el servidor repite el recorrido detenido');
    const reescrituras = nav.registro.replaceState.length;

    servidor.liberar();
    await asentar();
    assert.equal(nav.registro.replaceState.length, reescrituras, 'la respuesta tardía no reescribe la URL después de navegar');
});

test('carrera 3: un recorrido que llega con el descarte a medias en el servidor no sustituye al confirmado', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav);

    nav.usuario(-1);
    await asentar();
    assert.equal(nav.url, V);

    servidor.empezarDescarte();      // la pregunta ya no se ve, pero AlDescartar aún no terminó
    nav.usuario(+1);
    await asentar();
    assert.equal(nav.url, V, 'el movimiento del hueco se deshace');

    servidor.terminarDescarte();
    await asentar();
    assert.equal(nav.url, P, 'se repite el recorrido confirmado, no el del hueco');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P]);
});

test('con el circuito mudo, una sola espera por navegación y el recorrido pasa al vencer', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav);

    nav.usuario(-1);
    await asentar();                 // pregunta abierta con un recorrido esperando
    servidor.mudo = true;

    nav.usuario(+1);
    await asentar();
    assert.equal(servidor.consultas.length, 2, 'una consulta por navegación, ninguna previa para saber si la pregunta sigue abierta');
    assert.equal(nav.temporizadoresDe(4000), 2, 'una sola espera de 4 s por navegación');

    nav.vencer(4000);
    await asentar();
    assert.deepEqual(nav.popstateQueLlegaAlResto, [N], 'vencida la espera, Blazor recibe el popstate una vez');
});

test('«Salir y descartar» con el deshacer del recorrido aún sin hacer: los movimientos se encadenan y se llega al destino confirmado', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav);
    servidor.retener = true;

    nav.usuario(-1);
    await new Promise(r => setImmediate(r));
    await new Promise(r => setImmediate(r)); // llega el popstate y la consulta queda en vuelo
    servidor.liberar();
    for (let i = 0; i < 10; i++) await Promise.resolve(); // la respuesta se atiende: el deshacer queda en cola, sin ejecutarse
    assert.equal(nav.url, P, 'el navegador aún no ha deshecho el recorrido');

    servidor.descartar();
    await asentar();
    assert.equal(nav.url, P, 'primero se deshace y después se repite, cada salto contra la entrada en la que está el navegador');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P], 'Blazor ve el recorrido confirmado una sola vez');
});