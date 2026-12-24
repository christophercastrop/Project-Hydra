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
function escenaTeclado(t) {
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
    const suscripcion = registrarAtajosValidacion({ invokeMethodAsync: (_, tecla) => acciones.push(tecla) });
    const emitir = async (tipo, datos) => {
        const evento = { ...datos, defaultPrevented: false, preventDefault() { evento.defaultPrevented = true; } };
        for (const o of [...oyentes].filter((x) => x.tipo === tipo).sort((a, b) => b.captura - a.captura))
            await o.manejar(evento);
        return evento;
    };
    return { acciones, emitir, oyentes, suscripcion };
}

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
