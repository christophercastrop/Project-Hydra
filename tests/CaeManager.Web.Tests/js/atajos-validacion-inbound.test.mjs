import { test } from 'node:test';
import assert from 'node:assert/strict';
import { registrarAtajosValidacion } from '../../../src/CaeManager.Web/wwwroot/js/atajos-validacion-inbound.js';

test('La tecla E queda libre, sin cambios de foco ni llamadas a Blazor', async (t) => {
    const acciones = [];
    let pulsar;
    const documentoAnterior = globalThis.document;
    globalThis.document = {
        addEventListener: (tipo, manejar) => { if (tipo === 'keydown') pulsar = manejar; },
        querySelectorAll: () => [],
        // Incluso si hay un campo disponible, el antiguo atajo no debe activarse.
        querySelector: () => ({ focus: () => acciones.push('foco'), select: () => acciones.push('selección') })
    };
    t.after(() => {
        if (documentoAnterior === undefined) delete globalThis.document;
        else globalThis.document = documentoAnterior;
    });
    registrarAtajosValidacion({ invokeMethodAsync: (_, tecla) => acciones.push(tecla) });
    const evento = key => ({ key, preventDefault: () => acciones.push('cancelada') });

    await pulsar(evento('e'));
    await pulsar(evento('E'));
    assert.deepEqual(acciones, []);
    await pulsar(evento('V'));
    assert.deepEqual(acciones, ['cancelada', 'v']);
});

// Un document falso que guarda los oyentes por fase, como el navegador: captura antes que el manejador de atajos.
function escenaTeclado(t, invocar) {
    const oyentes = [];
    const acciones = [];
    const documentoAnterior = globalThis.document;
    globalThis.document = {
        addEventListener: (tipo, manejar, captura) => oyentes.push({ tipo, manejar, captura: !!captura }),
        // Como el navegador: sin la misma fase no se quita nada.
        removeEventListener: (tipo, manejar, captura) => {
            const i = oyentes.findIndex((o) => o.tipo === tipo && o.manejar === manejar && o.captura === !!captura);
            if (i >= 0) oyentes.splice(i, 1);
        },
        querySelectorAll: () => [],
    };
    t.after(() => {
        if (documentoAnterior === undefined) delete globalThis.document;
        else globalThis.document = documentoAnterior;
    });
    const suscripcion = registrarAtajosValidacion({ invokeMethodAsync: invocar ?? ((_, tecla) => acciones.push(tecla)) });
    const emitir = async (tipo, datos) => {
        // Como el navegador, todos los oyentes corren seguidos: ninguno espera a lo que otro ha pedido al servidor.
        let parado = false;
        const respuestas = [];
        const evento = {
            timeStamp: 0, ...datos, defaultPrevented: false,
            preventDefault() { evento.defaultPrevented = true; },
            stopImmediatePropagation() { parado = true; },
        };
        for (const o of [...oyentes].filter((x) => x.tipo === tipo).sort((a, b) => b.captura - a.captura)) {
            if (parado) break;
            respuestas.push(o.manejar(evento));
        }
        await Promise.all(respuestas);
        return evento;
    };
    return { acciones, emitir, oyentes, suscripcion };
}

// El servidor contesta cuando la prueba quiere: entre la tecla y el foco pasa una ida y vuelta.
function servidorQueTarda(t) {
    const llamadas = [];
    const escena = escenaTeclado(t, (_, tecla) => new Promise((contestar) => llamadas.push({ tecla, contestar })));
    const teclear = async (texto) => {
        for (const key of texto) await escena.emitir('keydown', { key, target: campo() });
    };
    return { ...escena, llamadas, teclear, teclas: () => llamadas.map((l) => l.tecla) };
}

const areaDeTexto = (value, maxLength = -1) => {
    const area = {
        tagName: 'TEXTAREA', value, maxLength, entradas: 0, closest: () => null,
        setRangeText(texto, desde, hasta) { area.value = area.value.slice(0, desde) + texto + area.value.slice(hasta); },
        dispatchEvent(evento) { if (evento.type === 'input' && evento.bubbles) area.entradas++; },
    };
    return area;
};

const boton = () => {
    const b = { closest: (s) => (s.startsWith('button') ? b : null), matches: () => true };
    return b;
};
const campo = () => ({ closest: () => null });

test('Una tecla mantenida no pulsa ningún botón: se cancela la repetición de Espacio e Intro', async (t) => {
    const { acciones, emitir } = escenaTeclado(t);
    const validar = boton();
    globalThis.document.activeElement = validar;

    for (const key of [' ', 'Enter'])
        assert.equal((await emitir('keydown', { key, repeat: true, target: validar })).defaultPrevented, true, key);

    assert.equal((await emitir('keydown', { key: 'Enter', repeat: false, target: validar })).defaultPrevented, false,
        'la pulsación nueva sí confirma');
    assert.equal((await emitir('keydown', { key: ' ', repeat: true, target: campo() })).defaultPrevented, false,
        'escribiendo, la repetición es del campo');
    assert.deepEqual(acciones, []);
});

test('Soltar Espacio sobre un botón que no vio la pulsación no hace clic', async (t) => {
    const { emitir } = escenaTeclado(t);
    const abridor = boton();
    const enfocadoDespues = boton();

    await emitir('keydown', { key: ' ', repeat: false, target: abridor });
    assert.equal((await emitir('keyup', { key: ' ', target: enfocadoDespues })).defaultPrevented, true);

    await emitir('keydown', { key: ' ', repeat: false, target: enfocadoDespues });
    assert.equal((await emitir('keyup', { key: ' ', target: enfocadoDespues })).defaultPrevented, false);
});

test('Los números llegan a la pantalla, no desde un campo de texto, y al soltar la suscripción no queda ningún oyente', async (t) => {
    const { acciones, emitir, oyentes, suscripcion } = escenaTeclado(t);

    await emitir('keydown', { key: '3', target: campo() });
    globalThis.document.activeElement = { tagName: 'TEXTAREA' };
    await emitir('keydown', { key: '4', target: campo() });
    assert.deepEqual(acciones, ['3']);

    suscripcion.dispose();
    assert.equal(oyentes.length, 0);
});

test('Lo que se teclea tras un número, mientras llega el foco, no es un atajo: se escribe en el texto al llegar', async (t) => {
    const { emitir, llamadas, teclear, teclas } = servidorQueTarda(t);
    globalThis.document.activeElement = boton();

    const eleccion = emitir('keydown', { key: '5', target: campo() });
    await teclear('rvjk R5');
    await emitir('keydown', { key: 'r', repeat: true, target: campo() });
    const intro = await emitir('keydown', { key: 'Enter', ctrlKey: true, target: campo() });

    assert.deepEqual(teclas(), ['5'], 'ni rechazar, ni validar, ni cambiar de documento');
    assert.equal(intro.defaultPrevented, true, 'tampoco pulsa el botón que tenga el foco');

    const area = areaDeTexto('Falta la firma.');
    globalThis.document.activeElement = area;
    await emitir('focusin', { target: area });
    llamadas[0].contestar();
    await eleccion;

    assert.equal(area.value, 'Falta la firma.rvjk R5', 'no se pierde lo escrito ni se repite una tecla mantenida');
    assert.equal(area.entradas, 1, 'la pantalla se entera');
    assert.equal((await emitir('keydown', { key: 'v', target: area })).defaultPrevented, false, 'con el foco en el texto, escribe el campo');
});

test('Espacio, mientras llega el foco, no pulsa el botón enfocado ni al soltarlo', async (t) => {
    const { emitir, teclas } = servidorQueTarda(t);
    const enfocado = boton();
    globalThis.document.activeElement = enfocado;

    void emitir('keydown', { key: '5', target: enfocado });
    assert.equal((await emitir('keydown', { key: ' ', target: enfocado })).defaultPrevented, true);
    assert.equal((await emitir('keyup', { key: ' ', target: enfocado })).defaultPrevented, true);
    assert.deepEqual(teclas(), ['5']);
});

test('Lo mismo tras pulsar un botón que lleva a un campo de texto, y no tras los demás', async (t) => {
    const { emitir, teclear, teclas } = servidorQueTarda(t);
    const motivo = { closest: (s) => (s === '[data-lleva-al-texto]' ? motivo : null) };

    await emitir('click', { target: motivo });
    await teclear('vjkr');
    assert.deepEqual(teclas(), []);

    const buscador = { ...areaDeTexto(''), tagName: 'INPUT', type: 'search' };
    await emitir('focusin', { target: buscador });
    await emitir('click', { target: campo() });
    void teclear('v');
    assert.deepEqual(teclas(), ['v']);
});

test('Retroceso corrige lo retenido', async (t) => {
    const { emitir, teclear, teclas } = servidorQueTarda(t);
    const area = areaDeTexto('Falta ');

    void emitir('keydown', { key: '5', target: campo() });
    await teclear('fimr');
    for (const repeat of [false, true])
        assert.equal((await emitir('keydown', { key: 'Backspace', repeat, target: campo() })).defaultPrevented, true);
    await teclear('rma');
    await emitir('focusin', { target: area });

    assert.equal(area.value, 'Falta firma');
    assert.deepEqual(teclas(), ['5']);
});

test('Lo retenido no pasa del máximo del campo', async (t) => {
    const { emitir, teclear } = servidorQueTarda(t);
    const area = areaDeTexto('Falta', 7);

    void emitir('keydown', { key: '5', target: campo() });
    await teclear('abcd');
    await emitir('focusin', { target: area });

    assert.equal(area.value, 'Faltaab');
});

for (const [salida, salir] of [
    ['el número no elegía nada', async ({ llamadas }, eleccion) => { llamadas[0].contestar(); await eleccion; }],
    ['se pulsa Escape', ({ emitir }) => { void emitir('keydown', { key: 'Escape', target: campo() }); }],
    ['se pulsa Tab', ({ emitir }) => emitir('keydown', { key: 'Tab', target: campo() })],
    ['se pulsa en otro sitio', ({ emitir }) => emitir('pointerdown', { target: campo() })],
    ['el foco no llega', () => { }],
]) {
    test(`Los atajos vuelven, y lo retenido se descarta, si ${salida}`, async (t) => {
        const escena = servidorQueTarda(t);
        const eleccion = escena.emitir('keydown', { key: '3', target: campo() });
        await escena.teclear('r');

        await salir(escena, eleccion);
        void escena.emitir('keydown', { key: 'j', timeStamp: salida === 'el foco no llega' ? 5001 : 10, target: campo() });

        assert.equal(escena.teclas().at(-1), 'j');
        assert.ok(!escena.teclas().includes('r'));
        const area = areaDeTexto('');
        await escena.emitir('focusin', { target: area });
        assert.equal(area.value, '');
    });
}

test('Escape dentro de un diálogo lo atiende el diálogo', async (t) => {
    const { acciones, emitir } = escenaTeclado(t);

    await emitir('keydown', { key: 'Escape', target: { closest: (s) => (s === '[aria-modal="true"]' ? {} : null) } });

    assert.deepEqual(acciones, []);
});

test('Espacio no pulsa el botón que confirma, ni en una pulsación nueva; Intro sí', async (t) => {
    const { acciones, emitir } = escenaTeclado(t);
    const confirmar = { closest: (s) => (s === '[data-confirma]' || s.startsWith('button') ? confirmar : null), matches: () => true };
    globalThis.document.activeElement = confirmar;

    assert.equal((await emitir('keydown', { key: ' ', repeat: false, target: confirmar })).defaultPrevented, true);
    assert.equal((await emitir('keyup', { key: ' ', target: confirmar })).defaultPrevented, true);
    assert.equal((await emitir('keydown', { key: 'Enter', repeat: false, target: confirmar })).defaultPrevented, false);
    assert.deepEqual(acciones, []);
});

test('Escape con un diálogo modal abierto llega con su propio nombre', async (t) => {
    const teclas = [];
    let pulsar;
    let modales = [];
    const anteriores = { document: globalThis.document, getComputedStyle: globalThis.getComputedStyle };
    globalThis.document = {
        addEventListener: (tipo, manejar) => { if (tipo === 'keydown') pulsar = manejar; },
        querySelectorAll: () => modales
    };
    globalThis.getComputedStyle = () => ({ visibility: 'visible' });
    t.after(() => Object.assign(globalThis, anteriores));
    registrarAtajosValidacion({ invokeMethodAsync: (_, tecla) => teclas.push(tecla) });
    const evento = key => ({ key, preventDefault: () => {} });

    await pulsar(evento('Escape'));
    modales = [{ getClientRects: () => [1] }];
    await pulsar(evento('Escape'));
    await pulsar(evento('r'));

    assert.deepEqual(teclas, ['Escape', 'EscapeEnDialogo']);
});
