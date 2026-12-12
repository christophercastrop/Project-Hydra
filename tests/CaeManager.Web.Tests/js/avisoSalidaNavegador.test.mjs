// Pruebas de src/CaeManager.Web/wwwroot/js/aviso-salida-navegador.js sin navegador: un historial, una Navigation API y un
// circuito falsos. Dos capas:
//   1. Casos con nombre, con consultas al circuito que NO se resuelven enseguida (es donde están las carreras): cada
//      hallazgo de la revisión de la PR #441 tiene el suyo.
//   2. Una exploración exhaustiva: TODOS los intercalados de hasta 4 eventos (5 con AVISO_EXPLORACION_LONGITUD=5) entre «atrás», «adelante», respuesta
//      retenida, empezar y terminar el descarte, «Seguir editando» y dejar que el navegador avance, con y sin cambios
//      sin guardar, comprobando invariantes en vez de secuencias elegidas a mano: la barra de direcciones coincide
//      con la ruta de Blazor al final, a Blazor solo llega lo confirmado (o lo que no tenía nada que perder) y cada
//      recorrido confirmado llega exactamente una vez.
// bUnit no ejecuta JavaScript y el E2E con Playwright solo corre en CI.
// Las ejecuta AvisoSalidaNavegadorJsTests (dotnet test) con el Node de la máquina, sin dependencias.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';

const ruta = fileURLToPath(new URL('../../../src/CaeManager.Web/wwwroot/js/aviso-salida-navegador.js', import.meta.url));
const fuente = readFileSync(ruta, 'utf8');

const asentar = async (vueltas = 40) => { for (let i = 0; i < vueltas; i++) await new Promise(r => setImmediate(r)); };

const SIGUE = 0, DETENIDA = 1, YA_PREGUNTABA = 2;

/**
 * Un navegador mínimo: historial con entradas, Navigation API (opcional), popstate y el script cargado el primero.
 * Los saltos del historial son asíncronos y de uno en uno; los relativos (history.go, los del usuario) se calculan
 * contra la entrada en la que está el navegador cuando les toca, como el real, y los absolutos (traverseTo) llegan a su
 * entrada pase lo que pase entretanto. Los temporizadores del script no corren solos: la prueba los vence.
 */
function navegador(urls, indiceInicial, { navigationApi = true } = {}) {
    const entradas = urls.map((url, i) => ({ url, key: 'k' + i }));
    let indice = indiceInicial;
    const oyentes = { popstate: [] };
    const oyentesNavigation = [];
    const temporizadores = [];
    const registro = { replaceState: [], navigateTo: [], eventos: [] };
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
        Blazor: { navigateTo(url, opciones) { registro.navigateTo.push({ url, opciones }); registro.eventos.push('navigateTo:' + url); } },
    };
    ctx.window = ctx;
    ctx.document = { baseURI: 'http://localhost/', addEventListener() { } };
    ctx.location = { get href() { return entradas[indice].url; } };

    // Una sola cola de saltos (el navegador no hace dos a la vez); cada uno se resuelve al llegarle el turno.
    let cola = Promise.resolve();
    const llegarA = destino => {
        const desde = { url: entradas[indice].url, index: indice, key: entradas[indice].key };
        indice = destino;
        for (const f of oyentesNavigation) f({ navigationType: 'traverse', from: desde });
        ctx.dispatchEvent({ type: 'popstate', state: null });
    };
    const encolar = calcularDestino => {
        cola = cola.then(() => new Promise(resolver => setImmediate(() => {
            const destino = calcularDestino();
            if (destino !== null && destino !== indice && destino >= 0 && destino < entradas.length) llegarA(destino);
            resolver();
        })));
        return cola;
    };
    const recorrer = delta => { encolar(() => indice + delta); };

    if (navigationApi) {
        ctx.navigation = {
            addEventListener(tipo, f) { if (tipo === 'currententrychange') oyentesNavigation.push(f); },
            get currentEntry() { return { key: entradas[indice].key, index: indice, url: entradas[indice].url }; },
            entries() { return entradas.map((e, i) => ({ key: e.key, index: i, url: e.url })); },
            traverseTo(key) {
                const hecho = encolar(() => { const i = entradas.findIndex(e => e.key === key); return i < 0 ? null : i; });
                return { committed: hecho, finished: hecho };
            },
        };
    }
    ctx.history = {
        state: null,
        go: recorrer,
        replaceState(estado, titulo, url) { registro.replaceState.push(url); registro.eventos.push('replaceState:' + url); entradas[indice].url = url; },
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
 * y la respuesta puede retenerse hasta liberar(), como una red lenta. «Salir y descartar» es en dos tiempos (el componente baja
 * la pregunta y aún tarda en repetir el recorrido) y la confirmación no espera a las respuestas retenidas: puede adelantarse a ellas.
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
        preguntaDestino: null,
        confirmados: [],
    };
    servidor.referencia = {
        invokeMethodAsync(metodo, ...args) {
            assert.equal(metodo, 'ConsultarSalida');
            servidor.consultas.push(args[0]);
            if (servidor.mudo) return new Promise(() => { });
            let resultado;
            if (servidor.preguntando || servidor.descartando) resultado = YA_PREGUNTABA;
            else if (servidor.hayCambios) { servidor.preguntando = true; servidor.preguntaDestino = args[0]; resultado = DETENIDA; }
            else resultado = SIGUE;
            if (!servidor.retener) return Promise.resolve(resultado);
            return new Promise(resolver => servidor.retenidas.push(() => resolver(resultado)));
        },
    };
    servidor.liberar = () => { const r = servidor.retenidas.splice(0); r.forEach(f => f()); };
    servidor.seguirEditando = () => { servidor.preguntando = false; };
    servidor.empezarDescarte = () => {
        if (!servidor.preguntando) return;
        servidor.preguntando = false;
        servidor.descartando = true;
        servidor.destinoConfirmado = servidor.preguntaDestino;
    };
    servidor.terminarDescarte = () => {
        if (!servidor.descartando) return;
        servidor.descartando = false;
        servidor.confirmados.push(servidor.destinoConfirmado);
        nav.ctx.talvegAvisoSalida.reanudar();
    };
    servidor.descartar = () => { servidor.empezarDescarte(); servidor.terminarDescarte(); };
    nav.ctx.talvegAvisoSalida.conectar(servidor.referencia);
    return servidor;
}

const PP = 'http://localhost/mas-anterior', P = 'http://localhost/anterior', V = 'http://localhost/vista', N = 'http://localhost/siguiente', NN = 'http://localhost/mas-siguiente';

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

test('sin cambios, el recorrido llega a Blazor y no queda nada esperando', async () => {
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

    servidor.liberar();
    await asentar();
    assert.equal(nav.url, V, 'detenido el primero, la barra vuelve a la vista desde donde esté');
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

test('dos «atrás» rápidos sin cambios llegan a Blazor como navegación hasta el último', async () => {
    const nav = navegador([PP, P, V], 2);
    const servidor = circuito(nav, { hayCambios: false });
    servidor.retener = true;

    nav.usuario(-1);
    nav.usuario(-1);
    await asentar();
    servidor.liberar();
    await asentar();
    servidor.liberar();
    await asentar();

    assert.equal(nav.url, PP, 'el usuario fue dos entradas atrás');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [PP], 'Blazor recibe la navegación al destino final, una sola vez');
});

test('«atrás» y «adelante» rápidos sin cambios vuelven a la vista sin que Blazor se entere', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav, { hayCambios: false });
    servidor.retener = true;

    nav.usuario(-1);
    nav.usuario(+1);
    await asentar();
    servidor.liberar();
    await asentar();

    assert.equal(nav.url, V);
    assert.deepEqual(nav.popstateQueLlegaAlResto, []);
});

test('carrera 2: confirmar mientras el segundo recorrido espera al circuito repite el primero cuando llega la respuesta', async () => {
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
    assert.deepEqual(nav.popstateQueLlegaAlResto, [], 'la confirmación espera a la respuesta: aún no se sabe qué pregunta era');

    servidor.liberar();
    await asentar();
    assert.equal(nav.url, P, 'se repite el primer recorrido, no el segundo');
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
    servidor.liberar();
    await asentar();
    assert.deepEqual(nav.registro.navigateTo.map(n => n.url), [P], 'el servidor repite el recorrido detenido');
    assert.match(nav.registro.eventos.at(-1), /^navigateTo:/, 'ninguna reescritura de la URL después de navegar');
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
    for (let i = 0; i < 10; i++) await Promise.resolve(); // la respuesta se atiende: el deshacer queda lanzado, sin ejecutarse
    assert.equal(nav.url, P, 'el navegador aún no ha deshecho el recorrido');

    servidor.descartar();
    await asentar();
    assert.equal(nav.url, P, 'primero se deshace y después se repite');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P], 'Blazor ve el recorrido confirmado una sola vez');
});

test('hallazgo 1 de la ronda 2: una consulta de antes de confirmar no deshace la navegación siguiente', async () => {
    const nav = navegador([PP, P, V, N], 2);
    const servidor = circuito(nav);

    nav.usuario(-1);                 // V -> P: pregunta abierta
    await asentar();
    servidor.retener = true;
    nav.usuario(+1);                 // consulta en vuelo (respuesta «ya preguntaba» retenida)
    await asentar();
    servidor.descartar();            // confirma el primer «atrás»
    servidor.liberar();
    await asentar();
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P], 'Blazor recibió el destino confirmado');

    servidor.retener = false;
    nav.usuario(-1);                 // otro «atrás» desde la vista nueva
    await asentar();
    assert.equal(nav.url, P, 'la barra sigue donde está Blazor: ninguna consulta antigua la devuelve a la vista original');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P]);
});

test('hallazgo 2 de la ronda 2: un popstate ajeno en cola no se hace pasar por el recorrido confirmado', async () => {
    const nav = navegador([PP, P, V, N], 2);
    const servidor = circuito(nav);

    nav.usuario(-1);                 // V -> P: pregunta abierta, deshecho
    await asentar();
    assert.equal(nav.url, V);

    nav.usuario(+1);                 // el usuario pulsa «adelante» justo antes de confirmar: aún en cola en el navegador
    servidor.descartar();
    await asentar();

    assert.equal(nav.url, P, 'se llega al destino confirmado');
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P], 'Blazor solo recibe el popstate de la clave confirmada');
});

test('hallazgo 3 de la ronda 2: confirmar antes de que llegue la primera respuesta no pierde el destino', async () => {
    const nav = navegador([P, V, N], 1);
    const servidor = circuito(nav);
    servidor.retener = true;

    nav.usuario(-1);
    await asentar();                 // la consulta está en vuelo y el servidor ya abrió la pregunta
    assert.equal(servidor.preguntando, true);

    servidor.descartar();            // la confirmación se adelanta a la respuesta
    await asentar();
    assert.deepEqual(nav.popstateQueLlegaAlResto, []);

    servidor.liberar();
    await asentar();
    assert.equal(nav.url, P);
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P], 'el recorrido se repite exactamente una vez');
});

test('hallazgo de cobertura de la ronda 2: con un recorrido esperando, «sigue» lo olvida y confirmar después no lo repite', async () => {
    const nav = navegador([PP, P, V, N], 2);
    const servidor = circuito(nav);

    nav.usuario(+1);                 // V -> N: pregunta abierta por el «adelante», deshecho
    await asentar();
    assert.equal(nav.url, V);
    servidor.seguirEditando();
    servidor.hayCambios = false;     // el usuario descartó a mano: ya no hay nada que perder

    nav.usuario(-1);                 // V -> P: «sigue» y llega a Blazor
    await asentar();
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P]);
    assert.equal(nav.url, P);

    // El «adelante» que esperaba ya se olvidó: confirmar ahora no mueve nada (si siguiera esperando, llevaría a N).
    nav.ctx.talvegAvisoSalida.reanudar();
    await asentar();
    assert.equal(nav.url, P);
    assert.deepEqual(nav.popstateQueLlegaAlResto, [P]);
});
// ───────────────────────────── Exploración exhaustiva de intercalados ─────────────────────────────

const VUELTAS = 20;
const LONGITUD = Number(process.env.AVISO_EXPLORACION_LONGITUD ?? 4);

const EVENTOS = {
    B: (nav) => nav.usuario(-1),                     // «atrás»
    F: (nav) => nav.usuario(+1),                     // «adelante»
    L: (nav, servidor) => servidor.liberar(),        // llega lo retenido
    E: (nav, servidor) => servidor.empezarDescarte(),// «Salir y descartar»: baja la pregunta
    Z: (nav, servidor) => servidor.terminarDescarte(),// el descarte termina y se repite el recorrido
    S: (nav, servidor) => servidor.seguirEditando(), // «Seguir editando»
    T: () => asentar(VUELTAS),                       // el navegador y el circuito avanzan
};

function secuencias(longitudMaxima) {
    const simbolos = Object.keys(EVENTOS);
    const todas = [''];
    let nivel = [''];
    for (let n = 1; n <= longitudMaxima; n++) {
        const siguiente = [];
        for (const base of nivel) for (const s of simbolos) siguiente.push(base + s);
        todas.push(...siguiente);
        nivel = siguiente;
    }
    return todas;
}

async function ejecutar(secuencia, hayCambios) {
    const nav = navegador([PP, P, V, N, NN], 2);
    const servidor = circuito(nav, { hayCambios });
    servidor.retener = true;
    for (const simbolo of secuencia) await EVENTOS[simbolo](nav, servidor);

    // Fin de la secuencia: todo llega, el descarte a medias termina y el navegador se asienta.
    for (const paso of ['asentar', 'liberar', 'terminar', 'liberar', 'liberar']) {
        await asentar(VUELTAS);
        if (paso === 'liberar') servidor.liberar();
        else if (paso === 'terminar') servidor.terminarDescarte();
    }
    await asentar(VUELTAS);
    return { nav, servidor };
}

function contar(lista) {
    const cuenta = {};
    for (const x of lista) cuenta[x] = (cuenta[x] ?? 0) + 1;
    return cuenta;
}

test('exploración: en todo intercalado de hasta 4 eventos (5 con AVISO_EXPLORACION_LONGITUD=5) con cambios, la barra coincide con Blazor y solo llega lo confirmado, una vez', async () => {
    const fallos = [];
    for (const secuencia of secuencias(LONGITUD)) {
        const { nav, servidor } = await ejecutar(secuencia, true);
        const rutaDeBlazor = nav.popstateQueLlegaAlResto.at(-1) ?? V;
        if (nav.url !== rutaDeBlazor)
            fallos.push(`${secuencia || '(vacía)'}: la barra dice ${nav.url} y Blazor ${rutaDeBlazor}`);
        else if (JSON.stringify(contar(nav.popstateQueLlegaAlResto)) !== JSON.stringify(contar(servidor.confirmados)))
            fallos.push(`${secuencia || '(vacía)'}: a Blazor llegó ${JSON.stringify(nav.popstateQueLlegaAlResto)} y se confirmó ${JSON.stringify(servidor.confirmados)}`);
    }
    assert.deepEqual(fallos.slice(0, 15), [], `${fallos.length} secuencias rompen un invariante`);
});

test('exploración: en todo intercalado de hasta 4 eventos (5 con AVISO_EXPLORACION_LONGITUD=5) sin cambios, la barra coincide con Blazor y solo llega a donde el usuario fue', async () => {
    const fallos = [];
    for (const secuencia of secuencias(LONGITUD)) {
        const { nav } = await ejecutar(secuencia, false);
        const rutaDeBlazor = nav.popstateQueLlegaAlResto.at(-1) ?? V;
        if (nav.url !== rutaDeBlazor)
            fallos.push(`${secuencia || '(vacía)'}: la barra dice ${nav.url} y Blazor ${rutaDeBlazor}`);
        else if (nav.popstateQueLlegaAlResto.some(u => ![PP, P, V, N, NN].includes(u)))
            fallos.push(`${secuencia || '(vacía)'}: a Blazor llegó una URL que el usuario no visitó: ${JSON.stringify(nav.popstateQueLlegaAlResto)}`);
    }
    assert.deepEqual(fallos.slice(0, 15), [], `${fallos.length} secuencias rompen un invariante`);
});
