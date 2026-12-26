// Pruebas del módulo wwwroot/js/editorPlantilla.js sin navegador: un DOM mínimo a mano.
// Lo que fijan: al pulsar una caja el foco pasa a ella (así el campo del panel que se estaba
// escribiendo confirma antes en la caja anterior), y solo un arrastre real envía la posición.
import { test, beforeEach } from 'node:test';
import assert from 'node:assert/strict';
import { iniciar } from '../../../src/CaeManager.Web/wwwroot/js/editorPlantilla.js';

let oyentes;
let llamadas;
let caja;

const pulsar = (tipo, clientX, clientY) =>
    oyentes[tipo]({ target: caja, clientX, clientY, pointerId: 1, preventDefault() {} });

beforeEach(() => {
    oyentes = {};
    llamadas = [];
    globalThis.document = { getElementById: () => ({ addEventListener: (tipo, f) => { oyentes[tipo] = f; } }) };
    caja = {
        dataset: { idLocal: '7', editable: 'true' },
        style: {},
        parentElement: { clientWidth: 595, clientHeight: 842 },
        offsetLeft: 32, offsetTop: 40, offsetWidth: 200, offsetHeight: 20,
        enfocada: 0,
        closest: selector => selector === '.editor-plantilla-caja' ? caja : null,
        focus: () => { caja.enfocada++; },
        setPointerCapture() {},
    };
    iniciar({ invokeMethodAsync: (...args) => llamadas.push(args) }, 'lienzo');
});

test('al pulsar una caja el foco pasa a ella', () => {
    pulsar('pointerdown', 100, 100);
    assert.equal(caja.enfocada, 1);
});

test('una caja de una versión confirmada no toma el foco ni se mueve', () => {
    caja.dataset.editable = 'false';
    pulsar('pointerdown', 100, 100);
    pulsar('pointermove', 120, 100);
    pulsar('pointerup', 120, 100);
    assert.equal(caja.enfocada, 0);
    assert.deepEqual([caja.style, llamadas], [{}, []]);
});

test('pulsar sin mover no envía la posición', () => {
    pulsar('pointerdown', 100, 100);
    pulsar('pointermove', 100, 100);
    pulsar('pointerup', 100, 100);
    assert.deepEqual([caja.style, llamadas], [{}, []]);
});

test('arrastrar mueve la caja y envía la posición una vez', () => {
    pulsar('pointerdown', 100, 100);
    pulsar('pointermove', 110, 95);
    assert.deepEqual(caja.style, { left: '42px', top: '35px' });
    pulsar('pointerup', 110, 95);
    assert.deepEqual(llamadas, [['ActualizarPosicionAsync', 7, 32, 40, 200, 20]]);
});
