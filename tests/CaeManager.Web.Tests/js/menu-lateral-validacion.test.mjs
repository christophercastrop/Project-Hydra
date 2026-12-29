import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createContext, runInContext } from 'node:vm';

const cola = '/inbound/validacion';
const ficha = cola + '/00000000-0000-0000-0000-000000000001';

function menu(pathname, preferencia) {
    const eventos = {};
    const escrituras = [];
    let compacto = false;
    const contexto = createContext({
        location: { pathname },
        localStorage: {
            getItem: clave => clave === 'hydra-menu-compacto' ? preferencia : null,
            setItem(clave, valor) {
                escrituras.push([clave, valor]);
                if (clave === 'hydra-menu-compacto') preferencia = valor;
            },
        },
        window: { addEventListener() {}, Blazor: { addEventListener: (k, f) => eventos[k] = f } },
        document: {
            documentElement: {
                setAttribute(k) { if (k === 'data-menu-compacto') compacto = true; },
                toggleAttribute(k, v) { if (k === 'data-menu-compacto') compacto = v; },
            },
            querySelectorAll: () => [],
            addEventListener: (k, f) => eventos[k] = f,
        },
        MutationObserver: class { observe() {} },
        setTimeout() {},
    });
    function cargar(nombre) {
        const url = new URL('../../../src/CaeManager.Web/wwwroot/js/' + nombre, import.meta.url);
        runInContext(readFileSync(url, 'utf8'), contexto);
    }
    cargar('menu-lateral-inicio.js');
    const inicial = compacto;
    cargar('menu-lateral.js');
    return {
        inicial, escrituras,
        get compacto() { return compacto; },
        pulsar() { eventos.click({ target: { closest: s => s === '[data-menu-compactar]' } }); },
        ir(ruta) { contexto.location.pathname = ruta; eventos.enhancedload(); },
    };
}

test('la ficha nace compacta sin parpadeo ni escrituras y recupera el menú ancho al salir', () => {
    const m = menu(ficha, '0');
    assert.equal(m.inicial, true);
    assert.equal(m.compacto, true);
    m.pulsar();
    assert.equal(m.compacto, false);
    m.ir(ficha.slice(0, -1) + '2');
    assert.equal(m.compacto, false);
    m.ir(cola);
    assert.equal(m.compacto, false);
    m.ir(ficha);
    assert.equal(m.compacto, true);
    m.ir(cola);
    assert.equal(m.compacto, false);
    assert.deepEqual(m.escrituras, []);
    m.pulsar();
    assert.deepEqual(m.escrituras, [['hydra-menu-compacto', '1']]);
});

test('las otras formas del GUID también abren la ficha sin guardar el cambio de ancho', () => {
    const id = ficha.split('/').at(-1);
    const hexadecimal = '{0x00000000,0x0000,0x0000,{0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x01}}';
    for (const forma of [id.replaceAll('-', ''), '(' + id + ')', '%7B' + id + '%7D', encodeURIComponent(hexadecimal)]) {
        const m = menu(cola + '/' + forma, '0');
        assert.equal(m.inicial, true);
        assert.equal(m.compacto, true);
        m.pulsar();
        assert.deepEqual(m.escrituras, []);
        assert.equal(m.compacto, false);
        m.ir(cola);
        assert.equal(m.compacto, false);
    }
});

test('ampliar la ficha no cambia la preferencia compacta al salir', () => {
    const m = menu(ficha + '/', '1');
    m.pulsar();
    assert.equal(m.compacto, false);
    m.ir(cola);
    assert.equal(m.compacto, true);
    assert.deepEqual(m.escrituras, []);
});

test('la cola y otras rutas mantienen la preferencia también en el primer pintado', () => {
    for (const ruta of [cola, cola + '/', cola + '/otro', cola + '/%zz', ficha + '/otra']) {
        const m = menu(ruta, '0');
        assert.equal(m.inicial, false);
        assert.equal(m.compacto, false);
    }
});
