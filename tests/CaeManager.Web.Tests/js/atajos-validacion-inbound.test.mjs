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
