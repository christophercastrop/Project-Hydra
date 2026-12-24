// Pruebas de src/CaeManager.Web/wwwroot/js/dialogo-foco.js con un document falso: al abrir un diálogo el foco entra en él,
// pero si ya está en un campo (el usuario o Playwright escribiendo antes de que la trampa se active) no se mueve, y al
// cerrar vuelve a quien abrió el diálogo aunque el foco ya estuviera dentro al activarse la trampa (#2194), sin salir
// del diálogo modal exterior que siga abierto; sin enfocables, Tab y Mayús+Tab no sacan el foco del diálogo.
// Las ejecuta DialogoFocoJsTests (dotnet test) con el Node de la máquina, sin dependencias.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const ruta = fileURLToPath(new URL('../../../src/CaeManager.Web/wwwroot/js/dialogo-foco.js', import.meta.url));

// Como trazaSoporte.test.mjs, el módulo se carga desde su texto (data: URL) para no depender de cómo trate la versión de
// Node un .js con export fuera de un paquete "module". Lee `document` al llamarse, no al importarse: basta con fijar el
// global antes de cada llamada.
const { atraparFoco, rastrearFoco } = await import('data:text/javascript,' + encodeURIComponent(readFileSync(ruta, 'utf8')));

function emitir(documento, tipo, evento) {
    for (const f of documento.oyentes[tipo] ?? []) f(evento);
}

function elemento(nombre, documento, padre = null) {
    const el = {
        nombre,
        padre,
        hijos: [],
        offsetParent: {},
        oyentes: {},
        atributos: {},
        getAttribute(nombreAtributo) { return el.atributos[nombreAtributo] ?? null; },
        // Como el navegador: focusout en el que lo pierde (con el que lo gana como relatedTarget) y focusin en el nuevo.
        focus() {
            const anterior = documento.activeElement;
            if (anterior === el) return;
            if (anterior && anterior !== documento.body) emitir(documento, 'focusout', { target: anterior, relatedTarget: el });
            documento.activeElement = el;
            emitir(documento, 'focusin', { target: el });
        },
        contains(otro) {
            for (let actual = otro; actual; actual = actual.padre) if (actual === el) return true;
            return false;
        },
        addEventListener(tipo, f) { el.oyentes[tipo] = f; },
        removeEventListener(tipo) { delete el.oyentes[tipo]; },
        // Solo entiende el selector del foco inicial pedido.
        querySelector(selector) {
            assert.equal(selector, '[data-foco-inicial]:not([disabled])');
            return el.querySelectorAll().find((h) => 'data-foco-inicial' in h.atributos && !h.disabled) ?? null;
        },
        querySelectorAll() {
            const todos = [];
            const recorrer = (n) => { for (const h of n.hijos) { if (h.enfocable) todos.push(h); recorrer(h); } };
            recorrer(el);
            return todos;
        },
    };
    if (padre) padre.hijos.push(el);
    return el;
}

// rastrear: la copia del módulo que App.razor carga al arrancar ya escucha el foco antes de que se abra el diálogo.
function escena({ conCampos = true, rastrear = true } = {}) {
    const documento = {
        activeElement: null,
        oyentes: {},
        querySelector: () => null,
        addEventListener(tipo, f) { (documento.oyentes[tipo] ??= []).push(f); },
    };
    const cuerpo = elemento('body', documento);
    documento.body = cuerpo;
    documento.contains = (otro) => cuerpo.contains(otro);
    const abridor = elemento('abridor', documento, cuerpo);
    abridor.enfocable = true;
    const dialogo = elemento('dialogo', documento, cuerpo);
    dialogo.atributos['aria-modal'] = 'true';
    let primero = null;
    let fecha = null;
    if (conCampos) {
        primero = elemento('primero', documento, dialogo);
        primero.enfocable = true;
        fecha = elemento('fecha', documento, dialogo);
        fecha.enfocable = true;
    }
    globalThis.document = documento;
    globalThis.HTMLElement = Object;
    if (rastrear) rastrearFoco(documento);
    // Un clic en algo no enfocable: el foco pasa al body sin focusin, solo con un focusout sin relatedTarget.
    const clicEnNoEnfocable = () => {
        const anterior = documento.activeElement;
        if (anterior) emitir(documento, 'focusout', { target: anterior, relatedTarget: null });
        documento.activeElement = cuerpo;
    };
    return { documento, cuerpo, abridor, dialogo, primero, fecha, clicEnNoEnfocable };
}

function tab(contenedor, { shiftKey = false } = {}) {
    const evento = { key: 'Tab', shiftKey, defaultPrevented: false, prevenido: false, preventDefault() { evento.prevenido = true; } };
    contenedor.oyentes.keydown(evento);
    return evento;
}

test('con el foco fuera, al abrir el diálogo el foco entra en el primer enfocable', () => {
    const { documento, abridor, dialogo, primero } = escena();
    abridor.focus();
    atraparFoco(dialogo);
    assert.equal(documento.activeElement, primero);
});

test('el enfocable que pide el foco inicial lo recibe; deshabilitado, no', () => {
    for (const deshabilitado of [false, true]) {
        const { documento, abridor, dialogo, primero, fecha } = escena();
        fecha.atributos['data-foco-inicial'] = '';
        fecha.disabled = deshabilitado;
        abridor.focus();
        atraparFoco(dialogo);
        assert.equal(documento.activeElement, deshabilitado ? primero : fecha);
    }
});

test('con el foco ya en un campo del diálogo, la trampa no se lo quita (#2194)', () => {
    const { documento, dialogo, fecha } = escena();
    fecha.focus();
    atraparFoco(dialogo);
    assert.equal(documento.activeElement, fecha);
});

test('con el foco en el propio contenedor, pasa al primer enfocable y Mayús+Tab no sale del diálogo', () => {
    const { documento, dialogo, primero, fecha } = escena();
    dialogo.focus();
    atraparFoco(dialogo);
    assert.equal(documento.activeElement, primero);
    const evento = tab(dialogo, { shiftKey: true });
    assert.equal(evento.prevenido, true);
    assert.equal(documento.activeElement, fecha);
});

test('si el contenedor recibe el foco después (clic en el fondo del diálogo), Mayús+Tab va al último enfocable', () => {
    const { documento, abridor, dialogo, fecha } = escena();
    abridor.focus();
    atraparFoco(dialogo);
    dialogo.focus();
    const evento = tab(dialogo, { shiftKey: true });
    assert.equal(evento.prevenido, true);
    assert.equal(documento.activeElement, fecha);
});

test('Tab desde el último enfocable vuelve al primero', () => {
    const { documento, abridor, dialogo, primero, fecha } = escena();
    abridor.focus();
    atraparFoco(dialogo);
    fecha.focus();
    const evento = tab(dialogo);
    assert.equal(evento.prevenido, true);
    assert.equal(documento.activeElement, primero);
});

test('sin enfocables y con el foco fuera, el foco cae en el contenedor', () => {
    const { documento, abridor, dialogo } = escena({ conCampos: false });
    abridor.focus();
    atraparFoco(dialogo);
    assert.equal(documento.activeElement, dialogo);
});

test('sin enfocables, Tab y Mayús+Tab no sacan el foco del contenedor', () => {
    const { documento, abridor, dialogo } = escena({ conCampos: false });
    abridor.focus();
    atraparFoco(dialogo);
    const adelante = tab(dialogo);
    assert.equal(adelante.prevenido, true);
    assert.equal(documento.activeElement, dialogo);
    const atras = tab(dialogo, { shiftKey: true });
    assert.equal(atras.prevenido, true);
    assert.equal(documento.activeElement, dialogo);
});

test('sin enfocables y con el foco en un control que se deshabilitó dentro, Tab lo devuelve al contenedor', () => {
    const { documento, abridor, dialogo } = escena({ conCampos: false });
    abridor.focus();
    atraparFoco(dialogo);
    // Un botón que tenía el foco y se deshabilitó (ya no está entre los enfocables) sigue siendo el elemento activo.
    const deshabilitado = elemento('deshabilitado', documento, dialogo);
    deshabilitado.focus();
    const evento = tab(dialogo);
    assert.equal(evento.prevenido, true);
    assert.equal(documento.activeElement, dialogo);
});

test('sin elemento activo, el foco entra en el diálogo', () => {
    const { documento, dialogo, primero } = escena();
    documento.activeElement = null;
    atraparFoco(dialogo);
    assert.equal(documento.activeElement, primero);
});

test('al liberar la trampa, el foco vuelve a quien abrió el diálogo', () => {
    const { documento, abridor, dialogo } = escena();
    abridor.focus();
    const trampa = atraparFoco(dialogo);
    trampa.dispose();
    assert.equal(documento.activeElement, abridor);
    assert.equal(dialogo.oyentes.keydown, undefined);
});

test('con el foco ya en un campo al activarse la trampa, al cerrar vuelve a quien abrió el diálogo (#2194)', () => {
    const { documento, abridor, dialogo, fecha } = escena();
    abridor.focus();
    fecha.focus();
    const trampa = atraparFoco(dialogo);
    assert.equal(documento.activeElement, fecha);
    trampa.dispose();
    assert.equal(documento.activeElement, abridor);
});

test('en un diálogo abierto desde otro, al cerrar vuelve al botón del diálogo de fuera aunque el foco ya estuviera dentro', () => {
    const { documento, abridor, dialogo, primero } = escena();
    abridor.focus();
    const trampaFuera = atraparFoco(dialogo);
    const interior = elemento('interior', documento, dialogo);
    const campoInterior = elemento('campoInterior', documento, interior);
    campoInterior.enfocable = true;
    primero.focus();
    campoInterior.focus();
    const trampaDentro = atraparFoco(interior);
    trampaDentro.dispose();
    assert.equal(documento.activeElement, primero);
    trampaFuera.dispose();
    assert.equal(documento.activeElement, abridor);
});

// Interior anidado dentro del exterior, abierto desde un botón del exterior que se repinta (se retira) antes de que la
// trampa interior se active: el único candidato que sigue en el documento es el abridor de la página, detrás del
// diálogo exterior todavía abierto.
function anidadoConAbridorInteriorRetirado(escenario) {
    const { documento, abridor, dialogo, primero } = escenario;
    abridor.focus();
    const trampaFuera = atraparFoco(dialogo);
    assert.equal(documento.activeElement, primero);
    const interior = elemento('interior', documento, dialogo);
    interior.atributos['aria-modal'] = 'true';
    const campoInterior = elemento('campoInterior', documento, interior);
    campoInterior.enfocable = true;
    campoInterior.focus();
    dialogo.hijos.splice(dialogo.hijos.indexOf(primero), 1);
    primero.padre = null;
    const trampaDentro = atraparFoco(interior);
    return { trampaFuera, trampaDentro, interior };
}

test('en un diálogo anidado con el abridor interior retirado, al cerrar el foco no sale del diálogo exterior abierto', () => {
    const escenario = escena();
    const { documento, abridor, dialogo } = escenario;
    const { trampaDentro } = anidadoConAbridorInteriorRetirado(escenario);
    trampaDentro.dispose();
    assert.notEqual(documento.activeElement, abridor);
    assert.equal(documento.activeElement, dialogo);
});

test('al cerrar los dos diálogos anidados, el exterior sigue devolviendo el foco a quien lo abrió y la pila queda vacía', () => {
    const escenario = escena();
    const { documento, abridor, dialogo, fecha } = escenario;
    const { trampaFuera, trampaDentro } = anidadoConAbridorInteriorRetirado(escenario);
    trampaDentro.dispose();
    trampaFuera.dispose();
    assert.equal(documento.activeElement, abridor);
    // Ya no hay diálogo exterior abierto: un diálogo nuevo con el foco ya dentro vuelve al abridor de la página.
    abridor.focus();
    fecha.focus();
    const trampa = atraparFoco(dialogo);
    trampa.dispose();
    assert.equal(documento.activeElement, abridor);
});

test('con tres diálogos anidados, el foco vuelve al inmediatamente exterior, no al más externo', () => {
    const escenario = escena();
    const { documento, dialogo } = escenario;
    const { trampaDentro, interior } = anidadoConAbridorInteriorRetirado(escenario);
    // Un tercero dentro del segundo, abierto desde un botón del segundo que también se retira.
    const botonInterior = elemento('botonInterior', documento, interior);
    botonInterior.enfocable = true;
    botonInterior.focus();
    const tercero = elemento('tercero', documento, interior);
    tercero.atributos['aria-modal'] = 'true';
    const campoTercero = elemento('campoTercero', documento, tercero);
    campoTercero.enfocable = true;
    campoTercero.focus();
    // El segundo se repinta: ni su botón ni su campo siguen en el documento; solo queda su contenedor.
    for (const retirado of interior.hijos.filter(h => h !== tercero)) retirado.padre = null;
    interior.hijos = [tercero];
    const trampaTercero = atraparFoco(tercero);
    trampaTercero.dispose();
    assert.equal(documento.activeElement, interior);
    assert.notEqual(documento.activeElement, dialogo);
    trampaDentro.dispose();
});

// Exterior abierto con el foco en su primer campo y un interior modal dentro de él, todavía sin trampa.
function exteriorConInteriorPorAbrir(escenario) {
    const { documento, abridor, dialogo, primero } = escenario;
    abridor.focus();
    const trampaFuera = atraparFoco(dialogo);
    assert.equal(documento.activeElement, primero);
    const interior = elemento('interior', documento, dialogo);
    interior.atributos['aria-modal'] = 'true';
    const campoInterior = elemento('campoInterior', documento, interior);
    campoInterior.enfocable = true;
    return { trampaFuera, interior, campoInterior };
}

function retirar(nodo) {
    nodo.padre.hijos.splice(nodo.padre.hijos.indexOf(nodo), 1);
    nodo.padre = null;
}

test('con el abridor interior retirado y el foco en el body al activarse la trampa interior, al cerrar vuelve al diálogo exterior', () => {
    const escenario = escena();
    const { documento, dialogo, primero, clicEnNoEnfocable } = escenario;
    const { interior, campoInterior } = exteriorConInteriorPorAbrir(escenario);
    retirar(primero);
    clicEnNoEnfocable();
    const trampaDentro = atraparFoco(interior);
    assert.equal(documento.activeElement, campoInterior);
    trampaDentro.dispose();
    assert.equal(documento.activeElement, dialogo);
});

test('con el foco detrás del diálogo exterior al activarse la trampa interior, al cerrar vuelve dentro del exterior', () => {
    const escenario = escena();
    const { documento, abridor, primero } = escenario;
    const { interior } = exteriorConInteriorPorAbrir(escenario);
    // El foco pasa a la página de detrás del diálogo exterior antes de que la trampa interior se active.
    abridor.focus();
    const trampaDentro = atraparFoco(interior);
    trampaDentro.dispose();
    assert.equal(documento.activeElement, primero);
});

test('si el abridor interior se retira con el diálogo interior abierto, al cerrar el foco va al primer enfocable del exterior', () => {
    const escenario = escena();
    const { documento, primero, fecha } = escenario;
    const { interior } = exteriorConInteriorPorAbrir(escenario);
    const trampaDentro = atraparFoco(interior);
    // Después de activar la trampa: el exterior se repinta sin su abridor, y el interior sale del documento al cerrarse.
    retirar(primero);
    retirar(interior);
    trampaDentro.dispose();
    assert.equal(documento.activeElement, fecha);
});

test('si el diálogo interior sigue en el DOM al liberarse (DisposeAsync), el foco no va a uno de sus controles', () => {
    const escenario = escena();
    const { documento, dialogo, primero, fecha } = escenario;
    const { interior } = exteriorConInteriorPorAbrir(escenario);
    const trampaDentro = atraparFoco(interior);
    retirar(primero);
    // El interior va antes que «fecha» en el exterior: su campo sería el primer enfocable del exterior.
    dialogo.hijos.splice(dialogo.hijos.indexOf(interior), 1);
    dialogo.hijos.unshift(interior);
    trampaDentro.dispose();
    assert.equal(documento.activeElement, fecha);
});

test('si el abridor interior se retira con el diálogo interior abierto y el exterior no tiene enfocables, el foco va a su contenedor', () => {
    const escenario = escena();
    const { documento, dialogo, primero, fecha } = escenario;
    const { interior } = exteriorConInteriorPorAbrir(escenario);
    const trampaDentro = atraparFoco(interior);
    retirar(primero);
    retirar(fecha);
    retirar(interior);
    trampaDentro.dispose();
    assert.equal(documento.activeElement, dialogo);
});

test('un diálogo exterior que desapareció sin liberar su trampa no limita adónde vuelve el foco', () => {
    const { documento, cuerpo, abridor, dialogo, fecha } = escena();
    const huerfano = elemento('huerfano', documento, cuerpo);
    huerfano.atributos['aria-modal'] = 'true';
    const campoHuerfano = elemento('campoHuerfano', documento, huerfano);
    campoHuerfano.enfocable = true;
    atraparFoco(huerfano);
    // El circuito se cortó: el diálogo sale del DOM sin que nadie llame a dispose.
    cuerpo.hijos.splice(cuerpo.hijos.indexOf(huerfano), 1);
    huerfano.padre = null;
    abridor.focus();
    fecha.focus();
    const trampa = atraparFoco(dialogo);
    trampa.dispose();
    assert.equal(documento.activeElement, abridor);
});

test('un panel no modal con trampa (Context Workspace) no limita adónde vuelve el foco de un diálogo abierto encima', () => {
    const { documento, cuerpo, abridor, dialogo, fecha } = escena();
    const panel = elemento('panel', documento, cuerpo);
    const botonPanel = elemento('botonPanel', documento, panel);
    botonPanel.enfocable = true;
    botonPanel.focus();
    const trampaPanel = atraparFoco(panel, true);
    abridor.focus();
    fecha.focus();
    const trampa = atraparFoco(dialogo);
    trampa.dispose();
    assert.equal(documento.activeElement, abridor);
    trampaPanel.dispose();
});

test('si el diálogo se abrió desde algo no enfocable, al cerrar no salta a un elemento de fuera más antiguo', () => {
    const { documento, cuerpo, abridor, dialogo, fecha, clicEnNoEnfocable } = escena();
    abridor.focus();
    clicEnNoEnfocable();
    fecha.focus();
    const trampa = atraparFoco(dialogo);
    trampa.dispose();
    assert.notEqual(documento.activeElement, abridor);
    assert.equal(documento.activeElement, cuerpo);
});

test('con el foco ya dentro, al cerrar no se devuelve a un elemento de fuera que ya no está en el documento', () => {
    const { documento, cuerpo, abridor, dialogo, fecha } = escena();
    const buscador = elemento('buscador', documento, cuerpo);
    buscador.enfocable = true;
    buscador.focus();
    abridor.focus();
    fecha.focus();
    // El abridor estaba en una lista que se repintó al abrir: el más reciente de fuera que sigue en el documento es el
    // buscador (hueco declarado en #2195: antes el foco no volvía a ninguno).
    cuerpo.hijos.splice(cuerpo.hijos.indexOf(abridor), 1);
    abridor.padre = null;
    const trampa = atraparFoco(dialogo);
    trampa.dispose();
    assert.notEqual(documento.activeElement, abridor);
    assert.equal(documento.activeElement, buscador);
});

test('sin historial del foco (nadie anotó el foco antes de abrir) y con el foco ya dentro, al cerrar no se mueve', () => {
    const { documento, abridor, dialogo, fecha } = escena({ rastrear: false });
    abridor.focus();
    fecha.focus();
    const trampa = atraparFoco(dialogo);
    trampa.dispose();
    assert.equal(documento.activeElement, fecha);
});

test('al cerrar, si el foco ya está en otro campo de la página, no se le quita (#2194)', () => {
    const { documento, cuerpo, abridor, dialogo, fecha } = escena();
    abridor.focus();
    fecha.focus();
    const trampa = atraparFoco(dialogo);
    // El diálogo sale del DOM y el foco cae al body; antes de que llegue la orden de liberar, Playwright enfoca otro campo.
    const otroCampo = elemento('otro-campo', documento, cuerpo);
    otroCampo.enfocable = true;
    otroCampo.focus();
    trampa.dispose();
    assert.equal(documento.activeElement, otroCampo);
});

test('al cerrar, si el foco cayó al body al desaparecer el diálogo, vuelve a quien lo abrió', () => {
    const { documento, abridor, dialogo, fecha, clicEnNoEnfocable } = escena();
    abridor.focus();
    fecha.focus();
    const trampa = atraparFoco(dialogo);
    clicEnNoEnfocable();
    assert.equal(documento.activeElement, documento.body);
    trampa.dispose();
    assert.equal(documento.activeElement, abridor);
});

test('al cerrar, sin elemento activo, vuelve a quien abrió el diálogo', () => {
    const { documento, abridor, dialogo } = escena();
    abridor.focus();
    const trampa = atraparFoco(dialogo);
    documento.activeElement = null;
    trampa.dispose();
    assert.equal(documento.activeElement, abridor);
});
test('al cerrar un diálogo anidado con el foco en el contenedor del exterior (clic en su superposición), vuelve a quien lo abrió', () => {
    const { documento, abridor, dialogo, primero } = escena();
    abridor.focus();
    const trampaFuera = atraparFoco(dialogo);
    const interior = elemento('interior', documento, dialogo);
    const campoInterior = elemento('campoInterior', documento, interior);
    campoInterior.enfocable = true;
    primero.focus();
    const trampaDentro = atraparFoco(interior);
    // La superposición del interior no es enfocable: el clic deja el foco en el contenedor del diálogo de fuera.
    dialogo.focus();
    trampaDentro.dispose();
    assert.equal(documento.activeElement, primero);
    trampaFuera.dispose();
});

test('al cerrar un diálogo anidado con el foco ya en un campo del exterior, no se le quita (#2194)', () => {
    const { documento, abridor, dialogo, primero, fecha } = escena();
    abridor.focus();
    const trampaFuera = atraparFoco(dialogo);
    const interior = elemento('interior', documento, dialogo);
    const campoInterior = elemento('campoInterior', documento, interior);
    campoInterior.enfocable = true;
    primero.focus();
    const trampaDentro = atraparFoco(interior);
    fecha.focus();
    trampaDentro.dispose();
    assert.equal(documento.activeElement, fecha);
    trampaFuera.dispose();
});

test('el panel no modal de la fila enfocada (devolverFila) conserva su retorno aunque el foco esté fuera del panel', () => {
    const { documento, cuerpo, abridor, dialogo } = escena();
    const otroCampo = elemento('otro-campo', documento, cuerpo);
    otroCampo.enfocable = true;
    abridor.focus();
    const trampa = atraparFoco(dialogo, true);
    otroCampo.focus();
    trampa.dispose();
    assert.equal(documento.activeElement, abridor);
});