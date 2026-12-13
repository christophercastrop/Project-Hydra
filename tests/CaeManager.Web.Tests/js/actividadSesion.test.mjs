import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const codigo = readFileSync(new URL('../../../src/CaeManager.Web/wwwroot/js/actividad-sesion.js', import.meta.url), 'utf8');

test('el clic de envío puede dejar una señal en vuelo cuando el formulario navega', () => {
    const eventos = new Map();
    const peticiones = [];
    const pendientes = [];
    vm.runInNewContext(codigo, {
        document: { addEventListener: (tipo, escuchar) => eventos.set(tipo, escuchar) },
        performance: { now: () => 0 },
        setTimeout: (enviar, espera) => pendientes.push({ enviar, espera }),
        fetch: (ruta, opciones) => {
            peticiones.push({ ruta, ...opciones });
            return new Promise(() => {});
        }
    });

    eventos.get('click')({ isTrusted: true, target: { type: 'submit' } });
    eventos.get('submit')({ isTrusted: true });
    assert.deepEqual(peticiones, [{
        ruta: '/sesion/actividad', method: 'POST', credentials: 'same-origin', redirect: 'manual', keepalive: true
    }]);
    assert.equal(pendientes.length, 1);
    assert.equal(pendientes[0].espera, 60000);
});
