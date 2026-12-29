import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const leer = ruta => readFileSync(new URL('../../../src/CaeManager.Web/Features/Inbound/' + ruta, import.meta.url), 'utf8');

const componente = nombre => leer('TenantTec/Components/' + nombre);
const pagina = nombre => leer('TenantTec/Pages/' + nombre);
const subida = componente('SubirDocumento.razor');
const css = componente('SubirDocumento.razor.css');

test('Gestionar da prioridad al impedimento sobre el texto vacío del archivo', () => {
    const archivo = subida.slice(subida.lastIndexOf('class="sub-archivo"'));
    assert.ok(archivo.includes('data-impedimento-subida'));
    assert.ok(!archivo.includes('DetNoHayQueSubir'));
});

test('El estado y los campos desplazan juntos y la acción queda fuera', () => {
    const escritorio = css.split('@media (min-width: 1000px)')[1] ?? '';
    assert.match(escritorio, /\.det-datos-gestion\s*\{[^}]*overflow:\s*auto/);
    assert.match(escritorio, /grid-template-rows:\s*minmax\(0, 1fr\) auto/);
    assert.match(pagina('Requerimientos.razor.css'), /\.contenedor-pagina:has\(\.req-barra-gestion\)\s*\{[^}]*height:\s*100%/);
});

test('En móvil la acción se fija desde el principio y deja hueco para Vega', () => {
    const movil = css.split('@media (max-width: 999px)')[1];
    assert.match(movil, /\.sub-accion\s*\{[^}]*position:\s*fixed;[^}]*bottom:\s*0/);
    assert.match(movil, /padding-bottom:\s*var\(--sub-reserva\)/);
    assert.match(css, /\.sub-accion\s*\{[^}]*padding-right:\s*var\(--space-16\)/);
    assert.ok(leer('../AsistenteIa/BotonAsistenteIa.razor.css').includes('html:has(.sub-gestion .sub-accion)'));
});

test('La barra separa el documento de su titular', () => {
    const reglas = pagina('Requerimientos.razor.css');
    assert.match(reglas, /\.req-barra-gestion strong\s*\{[^}]*--font-heading-sm/);
    assert.match(reglas, /\.req-barra-gestion strong \+ span\s*\{[^}]*border-inline-start/);
});

test('El archivo empieza arriba y precede al aviso de sustitución', () => {
    assert.match(css, /\.sub-gestion \.sub-archivo\s*\{[^}]*justify-content:\s*flex-start/);
    assert.match(css, /\.sub-gestion \[data-aviso-sustitucion\]\s*\{[^}]*order:\s*1/);
});

test('Estado y vencimiento comparten tamaño y se separan en la lista y la ficha', () => {
    for (const vista of [pagina('Requerimientos.razor'), componente('DetalleRequerimiento.razor')]) {
        assert.doesNotMatch(vista, /Tamano="TamanoBadge.Pequeno" data-por-vencer/);
        assert.ok(vista.includes('class="req-pastillas"'));
    }
    for (const estilos of [pagina('Requerimientos.razor.css'), componente('DetalleRequerimiento.razor.css')])
        assert.match(estilos, /\.req-pastillas\s*\{[^}]*gap:\s*var\(--space-1\)/);
});

test('El plan deja margen al título y evita el segundo marco', () => {
    const plan = componente('PlanDocumentalContratoTec.razor.css');
    assert.match(plan, /\.plan article h3\s*\{[^}]*var\(--space-3\)/);
    assert.match(plan, /\.plan-tabla\s*\{[^}]*border:\s*0/);
});

test('La fila del grupo tiene fondo incluso en el relleno de la tarjeta', () => {
    assert.match(pagina('MisContratosAcceso.razor.css'), /\.mc-tabla tbody tr\.mc-grupo\s*\{[^}]*background:/);
});

test('Carnés usa tarjetas a 768 px y a 1024 px con el menú abierto, según el espacio disponible', () => {
    const reglas = pagina('Credenciales.razor.css');
    assert.match(pagina('Credenciales.razor'), /class="contenedor-pagina lista-design"[^]*<table class="tabla-datos cr-tabla"/);
    assert.match(reglas, /\.contenedor-pagina\s*\{[^}]*container-type:\s*inline-size/);
    const tarjetas = reglas.match(/@container \(max-width: (\d+)px\) \{([^]*?)\n\}/);
    assert.ok(tarjetas);
    const limite = Number(tarjetas[1]);
    for (const hueco of [768 - 64, 1024 - 260 - 64])
        assert.ok(hueco <= limite);
    assert.ok(limite < 1080 - 260 - 64);
    assert.match(tarjetas[2], /\.cr-tabla tbody tr\s*\{\s*display: grid/);
    assert.match(tarjetas[2], /td\.req-accion\s*\{[^}]*grid-column: 2;[^}]*grid-row: 1;/);
    assert.ok(reglas.includes(`@container (min-width: ${limite + 1}px)`));
});

test('El pie reserva el ancho de la acción incluso durante la espera', () => {
    assert.ok(subida.includes('class="sub-panel"'));
    assert.match(css, /\.sub-panel ::deep \.drawer-pie \.boton-espera\s*\{[^}]*width:/);
    assert.match(css, /\.sub-panel ::deep \.drawer-pie\s*\{[^}]*repeat\(2, minmax\(0, 1fr\)\)/);
});
