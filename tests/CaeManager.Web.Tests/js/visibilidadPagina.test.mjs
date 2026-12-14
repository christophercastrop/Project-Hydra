import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const ruta = new URL('../../../src/CaeManager.Web/wwwroot/js/visibilidad-pagina.js', import.meta.url);
const codigo = readFileSync(ruta, 'utf8').replaceAll('export function ', 'function ');

function puedeRefrescar(estado, ...elementos) {
    const document = {
        visibilityState: estado,
        querySelectorAll(selector) {
            const selectores = selector.split(',').map(s => s.trim());
            return elementos.filter(e => selectores.includes(e.selector));
        },
    };
    return vm.runInNewContext(codigo + '\npuedeRefrescarListado()', {
        document, getComputedStyle: elemento => elemento,
    });
}

function panel(selector, visibility = 'visible', conCaja = true) {
    return { selector, visibility, getClientRects: () => conCaja ? [{}] : [] };
}

for (const selector of ['dialog[open]', '[role="dialog"]', '[role="alertdialog"]', '[role="menu"]', '.workspace-panel']) {
    test(`un elemento visible ${selector} impide refrescar aunque otro esté oculto`, () => {
        assert.equal(puedeRefrescar('visible', panel('.workspace-panel', 'hidden'), panel(selector)), false);
    });
}

test('solo se refresca la pestaña visible y los paneles cerrados no la bloquean', () => {
    assert.equal(puedeRefrescar('hidden'), false);
    assert.equal(puedeRefrescar('visible'), true);
    assert.equal(puedeRefrescar('visible', panel('.workspace-panel', 'hidden'), panel('[role="menu"]', 'visible', false)), true);
});
