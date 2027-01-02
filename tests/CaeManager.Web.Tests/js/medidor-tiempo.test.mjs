import { test } from 'node:test';
import assert from 'node:assert/strict';
import { iniciar, detener, marcarInteraccion } from '../../../src/CaeManager.Web/wwwroot/js/medidor-tiempo.js';

function montar(t, oculto = false) {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const avisos = [];
    const documento = Object.assign(new EventTarget(), { hidden: oculto, hasFocus: () => !documento.hidden });
    const ventana = Object.assign(new EventTarget(), { setTimeout, clearTimeout });
    const originales = [globalThis.window, globalThis.document];
    globalThis.document = documento;
    globalThis.window = ventana;
    t.after(() => {
        detener('hilo');
        [globalThis.window, globalThis.document] = originales;
    });
    iniciar('hilo', { invokeMethodAsync: (...args) => avisos.push(args) }, 10, 4);
    return avisos;
}

test('La primera pausa no necesita una acción previa y una interacción inicia otra cuenta completa', (t) => {
    const avisos = montar(t);
    t.mock.timers.tick(9999);
    assert.deepEqual(avisos, []);
    t.mock.timers.tick(1);
    assert.deepEqual(avisos, [['EnPausaPorEntorno', 'inactividad', 4]]);
    marcarInteraccion('hilo');
    assert.deepEqual(avisos[1], ['ReanudadoPorEntorno', null, 4]);
    t.mock.timers.tick(9000);
    marcarInteraccion('hilo');
    t.mock.timers.tick(9000);
    assert.equal(avisos.length, 2);
    t.mock.timers.tick(1000);
    assert.deepEqual(avisos[2], ['EnPausaPorEntorno', 'inactividad', 4]);
});

test('Una acción tardía tras perder el foco no reanuda el tramo inactivo', (t) => {
    const avisos = montar(t);
    t.mock.timers.tick(10000);
    window.dispatchEvent(new Event('blur'));
    marcarInteraccion('hilo');
    assert.equal(avisos.some(([metodo]) => metodo === 'ReanudadoPorEntorno'), false);
    window.dispatchEvent(new Event('focus'));
    assert.deepEqual(avisos.at(-1), ['ReanudadoPorEntorno', null, 4]);
    detener('hilo');
    t.mock.timers.tick(10000);
    assert.deepEqual(avisos.at(-1), ['ReanudadoPorEntorno', null, 4]);
});

test('Mientras la pestaña está oculta ni el foco ni una acción inician el contador', (t) => {
    const avisos = montar(t, true);
    window.dispatchEvent(new Event('focus'));
    marcarInteraccion('hilo');
    t.mock.timers.tick(10000);
    assert.deepEqual(avisos, [['EnPausaPorEntorno', 'oculta', 4]]);
    document.hidden = false;
    document.dispatchEvent(new Event('visibilitychange'));
    assert.deepEqual(avisos.at(-1), ['ReanudadoPorEntorno', null, 4]);
});
