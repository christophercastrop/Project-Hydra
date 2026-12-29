import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const leer = ruta => readFileSync(new URL('../../../src/CaeManager.Web/Features/Inbound/' + ruta, import.meta.url), 'utf8');

const ficha = leer('Validacion/Pages/ValidacionDocumento.razor');
const css = leer('Validacion/Pages/ValidacionDocumento.razor.css');

test('Desde la apertura en móvil, la reserva final cubre el alto máximo de la barra fija', () => {
    const movil = css.split('@media (width < 1000px)')[1];
    const barra = movil.match(/\.vd-botones\s*\{([^}]*)\}/)[1];
    assert.match(barra, /position:\s*fixed/);
    assert.match(barra, /bottom:\s*0/);
    assert.match(barra, /max-height:\s*var\(--vd-reserva\)/);
    assert.match(movil, /\.vd:has\(\.vd-botones\)\s*\{[^}]*padding-bottom:\s*var\(--vd-reserva\)/);
    assert.ok(ficha.indexOf('class="vd-pie"') > ficha.indexOf('class="vd-botones"'));
});

test('El certificado coloca las ayudas en la zona desplazable antes de elegir la conclusión', () => {
    const zona = ficha.split('class="vd-decision-scroll"')[1].split('id="vd-conclusion"')[0];
    assert.ok(zona.includes('@MotivosDecision'));
});

test('La entidad conserva su ancho en la barra', () => {
    assert.match(css, /\.vd-entidad\s*\{[^}]*flex:\s*none/);
});

test('En escritorio el regreso a la decisión sigue disponible con el teclado', () => {
    const visor = leer('Validacion/Components/VisorDocumentoValidacion.razor.css');
    assert.match(visor, /@media \(min-width: 1000px\)\s*\{\s*\.vdv-volver:not\(:focus-visible\)\s*\{[^}]*clip-path:\s*inset\(50%\)/);
});
