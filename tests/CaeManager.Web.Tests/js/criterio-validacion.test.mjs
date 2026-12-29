import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';

test('Ver todo solo aparece al recortar y se recalcula al cambiar el ancho o el documento', () => {
    let elemento, redimensionar, cambiar;
    const url = new URL('../../../src/CaeManager.Web/wwwroot/js/criterio-validacion.js', import.meta.url);
    runInNewContext(readFileSync(url, 'utf8'), {
        HTMLElement: class {},
        customElements: { define: (_, tipo) => elemento = new tipo() },
        ResizeObserver: class { observe() {} constructor(f) { redimensionar = f; } disconnect() { redimensionar = null; } },
        MutationObserver: class { observe() {} constructor(f) { cambiar = f; } disconnect() { cambiar = null; } },
    });
    let texto = { clientHeight: 20, scrollHeight: 20 };
    let cabe;
    elemento.querySelector = s => s === '.vd-recortado' ? texto : null;
    elemento.toggleAttribute = (k, v) => { if (k === 'data-cabe') cabe = v; };
    elemento.connectedCallback();
    assert.equal(cabe, true);
    texto = { clientHeight: 40, scrollHeight: 60 };
    redimensionar();
    assert.equal(cabe, false);
    texto.scrollHeight = 40;
    cambiar();
    assert.equal(cabe, true);
    texto = null;
    cambiar();
    assert.equal(cabe, false, 'al expandir se puede volver a plegar');
    elemento.disconnectedCallback();
    assert.equal(redimensionar, null);
    assert.equal(cambiar, null);
});
