import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const codigo = readFileSync(new URL('../../../src/CaeManager.Web/wwwroot/js/foco-listado.js', import.meta.url), 'utf8');

function enfocarControl(enPanel = false) {
    let entrar, salir, observar;
    const document = { body: {}, addEventListener(tipo, fn) { if (tipo === 'focusin') entrar = fn; } };
    const listado = { isConnected: true, dataset: { listadoRefrescable: 'activo' }, focus() { document.activeElement = listado; } };
    const control = {
        isConnected: true,
        closest: selector => selector === '[data-listado-refrescable]' ? listado : enPanel,
        addEventListener(tipo, fn) { if (tipo === 'focusout') salir = fn; },
    };
    class MutationObserver {
        constructor(fn) { this.fn = fn; }
        observe(nodo, opciones) {
            assert.equal(nodo, listado);
            assert.ok(opciones.childList && opciones.subtree);
            observar = this.fn;
        }
        disconnect() { observar = null; }
    }
    vm.runInNewContext(codigo, { document, MutationObserver, queueMicrotask });
    document.activeElement = control;
    entrar({ target: control });
    return { document, listado, control, salir, cambio: () => observar?.() };
}

for (const emiteSalida of [true, false]) {
    test(`al retirar el control enfocado se enfoca el listado, con focusout = ${emiteSalida}`, async () => {
        const { document, listado, control, salir, cambio } = enfocarControl();
        cambio();
        assert.equal(document.activeElement, control);
        if (emiteSalida) salir();
        control.isConnected = false;
        document.activeElement = document.body;
        await Promise.resolve();
        cambio();
        assert.equal(document.activeElement, listado);
    });
}

test('el diálogo conserva su retorno de foco salvo si se retira el listado', () => {
    for (const retirado of [true, false]) {
        const { document, listado, control, cambio } = enfocarControl(true);
        document.activeElement = document.body;
        control.isConnected = false;
        if (retirado) listado.dataset.listadoRefrescable = 'retirado';
        cambio();
        assert.equal(document.activeElement, retirado ? listado : document.body);
    }
});

test('no roba el foco a otro control ni lo recupera tras una salida voluntaria', async () => {
    const { document, control, salir, cambio } = enfocarControl();
    const otro = {};
    document.activeElement = otro;
    salir();
    await Promise.resolve();
    control.isConnected = false;
    cambio();
    assert.equal(document.activeElement, otro);
    document.activeElement = document.body;
    cambio();
    assert.equal(document.activeElement, document.body);
});
