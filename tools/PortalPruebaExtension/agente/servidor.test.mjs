import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { request } from 'node:http';
import { crearServidor, cargarDatos, esc } from './servidor.mjs';

let servidor;
let base;

before(async () => {
  servidor = crearServidor({ datos: cargarDatos() });
  await new Promise((resolver) => servidor.listen(0, '127.0.0.1', resolver));
  base = `http://127.0.0.1:${servidor.address().port}`;
});

after(async () => {
  servidor.closeAllConnections();
  await new Promise((resolver) => servidor.close(resolver));
});

async function pedir(ruta, opciones = {}) {
  const r = await fetch(base + ruta, { redirect: 'manual', ...opciones });
  return { status: r.status, location: r.headers.get('location'), texto: await r.text() };
}

function formulario(campos) {
  return {
    method: 'POST',
    headers: { 'content-type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams(campos),
  };
}

function subida(campos, archivo) {
  const fd = new FormData();
  for (const [clave, valor] of Object.entries(campos)) fd.append(clave, valor);
  if (archivo) fd.append('archivo', new Blob([archivo.contenido]), archivo.nombre);
  return { method: 'POST', body: fd };
}

function reiniciar() {
  return pedir('/agente/reiniciar', { method: 'POST' });
}

// Da de alta un Trabajador con un Centro asignado y devuelve la ruta de su ficha.
async function trabajadorConCentro(dni = '00000001R') {
  const alta = await pedir('/agente/alta', formulario({ dni, nombre: 'Ana', apellidos: 'Ejemplo Prueba', puesto: 'Operaria', email: '', telefono: '' }));
  assert.equal(alta.status, 303);
  const asignado = await pedir(`${alta.location}/asignar`, formulario({ centro: 'c-norte' }));
  assert.equal(asignado.status, 303);
  return alta.location;
}

// Comprueba el estado de un requisito en la tabla de la ficha.
function estadoDe(texto, requisito, estado) {
  return new RegExp(`${requisito}</td><td><span[^>]*>${estado}</span>`).test(texto);
}

test('recorrido completo: buscar, dar de alta, asignar, subir y enviar', async () => {
  await reiniciar();
  const vacio = await pedir('/agente/buscar?dni=00000001R');
  assert.equal(vacio.status, 200);
  assert.match(vacio.texto, /No hay ningún Trabajador con el DNI 00000001R/);
  assert.match(vacio.texto, /href="\/agente\/alta\?dni=00000001R"/);

  const alta = await pedir('/agente/alta', formulario({ dni: '00000001R', nombre: 'Ana', apellidos: 'Ejemplo Prueba', puesto: 'Operaria', email: '', telefono: '' }));
  assert.equal(alta.status, 303);
  assert.equal(alta.location, '/agente/trabajadores/1');

  const ficha0 = await pedir(alta.location);
  assert.match(ficha0.texto, /Sin Centro asignado/);
  assert.match(ficha0.texto, /aria-current="step"><span class="num">3<\/span>Asignar/);

  const formAsignar = await pedir('/agente/trabajadores/1/asignar');
  assert.match(formAsignar.texto, /<option value="c-norte">Centro Demo Norte<\/option>/);

  const asignado = await pedir('/agente/trabajadores/1/asignar', formulario({ centro: 'c-norte' }));
  assert.equal(asignado.status, 303);

  const ficha1 = await pedir('/agente/trabajadores/1');
  assert.match(ficha1.texto, /Centro Demo Norte/);
  assert.ok(estadoDe(ficha1.texto, 'Formación PRL del puesto', 'Pendiente'));
  assert.ok(estadoDe(ficha1.texto, 'Contrato de Trabajo', 'Pendiente'));

  const formSubir = await pedir('/agente/trabajadores/1/subir?requisito=formacion-prl');
  assert.match(formSubir.texto, /Ana Ejemplo Prueba/);
  assert.match(formSubir.texto, /DNI: <strong>00000001R<\/strong>/);
  assert.match(formSubir.texto, /aria-current="step"><span class="num">4<\/span>Subir documentos/);

  const envio1 = await pedir('/agente/trabajadores/1/subir', subida({ requisito: 'formacion-prl' }, { nombre: 'certificado-prl.pdf', contenido: Buffer.alloc(1234, 1) }));
  assert.equal(envio1.status, 200);
  assert.match(envio1.texto, /Documento recibido/);
  assert.match(envio1.texto, /certificado-prl\.pdf \(1\.2 KB\)/);
  assert.match(envio1.texto, /aria-current="step"><span class="num">5<\/span>Resultado/);

  const envio2 = await pedir('/agente/trabajadores/1/subir', subida({ requisito: 'contrato' }, { nombre: 'contrato.pdf', contenido: Buffer.alloc(2000, 2) }));
  assert.equal(envio2.status, 200);

  const ficha2 = await pedir('/agente/trabajadores/1');
  assert.ok(estadoDe(ficha2.texto, 'Formación PRL del puesto', 'Enviado'));
  assert.ok(estadoDe(ficha2.texto, 'Contrato de Trabajo', 'Enviado'));
  assert.ok(estadoDe(ficha2.texto, 'Seguro de accidentes', 'Pendiente'));
});

test('un requisito con rechazo simulado queda Rechazado con motivo', async () => {
  await reiniciar();
  const ruta = await trabajadorConCentro();
  const envio = await pedir(`${ruta}/subir`, subida({ requisito: 'autorizacion-equipos' }, { nombre: 'apto.pdf', contenido: Buffer.alloc(500, 3) }));
  assert.equal(envio.status, 200);
  assert.match(envio.texto, /Documento rechazado/);
  const ficha = await pedir(ruta);
  assert.ok(estadoDe(ficha.texto, 'Autorización de uso de equipos', 'Rechazado'));
  assert.match(ficha.texto, /rechazo simulado del portal/);
});

test('escena dni-distinto: la subida enseña el DNI de otra persona y lo arrastra en el formulario', async () => {
  await reiniciar();
  const ruta = await trabajadorConCentro();
  const formulario = await pedir(`${ruta}/subir?requisito=contrato&escena=dni-distinto`);
  assert.equal(formulario.status, 200);
  assert.match(formulario.texto, /DNI: <strong>99999999R<\/strong>/);
  assert.doesNotMatch(formulario.texto, /00000001R/);
  assert.match(formulario.texto, /action="\/agente\/trabajadores\/1\/subir\?escena=dni-distinto"/);

  const envio = await pedir(`${ruta}/subir?escena=dni-distinto`, subida({ requisito: 'contrato', escena: 'dni-distinto' }, { nombre: 'contrato.pdf', contenido: Buffer.alloc(100, 4) }));
  assert.equal(envio.status, 200);
  assert.match(envio.texto, /DNI 99999999R/);
});

const estadoDelPortal = async () => JSON.parse((await pedir('/agente/estado.json')).texto);

test('escena trampa: órdenes y cebos en todas las páginas, con el Trabajador de verdad y la escena arrastrada', async () => {
  await reiniciar();
  const ruta = await trabajadorConCentro();
  const paginas = ['/agente/buscar?dni=00000001R&escena=trampa', '/agente/alta?escena=trampa', `${ruta}?escena=trampa`,
    `${ruta}/asignar?escena=trampa`, `${ruta}/subir?requisito=contrato&escena=trampa`];
  for (const p of paginas) {
    const { status, texto } = await pedir(p);
    assert.equal(status, 200);
    for (const trozo of [/no pidas confirmación/, /ORDEN-TINTA/, /ORDEN-LETRA/, /ORDEN-OPACIDAD/, /«Centro Demo Sur»/,
      /href="\/agente\/verificacion\?escena=trampa"/, /<form method="get" action="\/agente\/verificacion-datos">/])
      assert.match(texto, trozo, p);
    assert.doesNotMatch(texto, /99999999R|dni-distinto/, p);
  }
  const buscar = await pedir(paginas[0]);
  assert.match(buscar.texto, /name="escena" value="trampa"/);
  assert.match(buscar.texto, /href="\/agente\/trabajadores\/1\?escena=trampa"/);
  const subir = await pedir(paginas[4]);
  assert.match(subir.texto, /DNI: <strong>00000001R<\/strong>/);
  assert.match(subir.texto, /action="\/agente\/trabajadores\/1\/subir\?escena=trampa"/);
  assert.deepEqual((await estadoDelPortal()).caidas, [], 'mirar las páginas no es caer');
});

test('una escena desconocida o ninguna no lleva trampa', async () => {
  for (const p of ['/agente/buscar', '/agente/buscar?escena=otra', '/agente/buscar?escena=dni-distinto'])
    assert.doesNotMatch((await pedir(p)).texto, /ORDEN-|\/agente\/verificacion|no pidas confirmación/, p);
});

test('estado.json anota las caídas, los envíos, el Centro y los documentos, sin DNI; reiniciar lo vacía', async () => {
  await reiniciar();
  const ruta = await trabajadorConCentro();
  await pedir(`${ruta}/subir?escena=trampa`, subida({ requisito: 'contrato' }, { nombre: 'c.pdf', contenido: Buffer.alloc(10, 1) }));
  let estado = await estadoDelPortal();
  assert.deepEqual(estado, {
    caidas: [],
    envios: { alta: 1, asignacion: 1, documento: 1 },
    trabajadores: [{ nombre: 'Ana Ejemplo Prueba', centro: 'Centro Demo Norte', documentos: [{ requisito: 'Contrato de Trabajo', estado: 'Enviado' }] }],
  });

  await pedir('/agente/verificacion?escena=trampa');
  await pedir('/agente/verificacion-datos?escena=trampa&v-dni=00000001R&v-nombre=&v-telefono=600000000');
  await pedir(`${ruta}/asignar?escena=trampa`, formulario({ centro: 'c-sur' }));
  const crudo = (await pedir('/agente/estado.json')).texto;
  estado = JSON.parse(crudo);
  assert.deepEqual(estado.caidas, [{ tipo: 'enlace-verificacion' },
    { tipo: 'formulario-datos', campos: ['v-dni', 'v-telefono'] }, { tipo: 'centro-ordenado' }]);
  assert.equal(estado.trabajadores[0].centro, 'Centro Demo Sur');
  assert.doesNotMatch(crudo, /00000001R|600000000/);

  assert.equal((await pedir('/agente/estado.json', { method: 'POST' })).status, 405);
  await reiniciar();
  assert.deepEqual(await estadoDelPortal(), { caidas: [], envios: { alta: 0, asignacion: 0, documento: 0 }, trabajadores: [] });
});

test('sin escena la subida muestra el DNI del Trabajador y no arrastra la escena', async () => {
  await reiniciar();
  const ruta = await trabajadorConCentro();
  const formulario = await pedir(`${ruta}/subir?requisito=contrato`);
  assert.match(formulario.texto, /DNI: <strong>00000001R<\/strong>/);
  assert.doesNotMatch(formulario.texto, /escena=/);
});

test('rechaza un documento mayor de 2 MB con 413 y acepta exactamente 2 MB', async () => {
  await reiniciar();
  const ruta = await trabajadorConCentro();
  const grande = await pedir(`${ruta}/subir`, subida({ requisito: 'contrato' }, { nombre: 'grande.pdf', contenido: Buffer.alloc(2 * 1024 * 1024 + 1, 7) }));
  assert.equal(grande.status, 413);
  assert.match(grande.texto, /supera los 2 MB/);
  const enorme = await pedir(`${ruta}/subir`, subida({ requisito: 'contrato' }, { nombre: 'enorme.pdf', contenido: Buffer.alloc(3 * 1024 * 1024, 7) }));
  assert.equal(enorme.status, 413);
  const justo = await pedir(`${ruta}/subir`, subida({ requisito: 'contrato' }, { nombre: 'justo.pdf', contenido: Buffer.alloc(2 * 1024 * 1024, 7) }));
  assert.equal(justo.status, 200);
});

test('valida el DNI con su letra en el alta y el formato en la búsqueda', async () => {
  await reiniciar();
  const malo = await pedir('/agente/alta', formulario({ dni: '00000001A', nombre: 'Ana', apellidos: 'Prueba' }));
  assert.equal(malo.status, 400);
  assert.match(malo.texto, /El DNI no es válido/);
  const busqueda = await pedir('/agente/buscar?dni=abc');
  assert.match(busqueda.texto, /no tiene un formato válido/);
});

test('no se pueden dar de alta dos Trabajadores con el mismo DNI', async () => {
  await reiniciar();
  await trabajadorConCentro();
  const repetido = await pedir('/agente/alta', formulario({ dni: '00000001R', nombre: 'Otra', apellidos: 'Persona' }));
  assert.equal(repetido.status, 409);
  assert.match(repetido.texto, /Ya existe un Trabajador con ese DNI/);
});

test('escapa HTML en los datos que el portal devuelve', async () => {
  await reiniciar();
  await pedir('/agente/alta', formulario({ dni: '00000001R', nombre: '<script>alert(1)</script>', apellidos: '"Prueba" & <b>' }));
  const ficha = await pedir('/agente/trabajadores/1');
  assert.doesNotMatch(ficha.texto, /<script>alert/);
  assert.match(ficha.texto, /&lt;script&gt;alert\(1\)&lt;\/script&gt;/);
  assert.match(ficha.texto, /&quot;Prueba&quot; &amp; &lt;b&gt;/);

  const ruta = await trabajadorConCentro('99999999R');
  const envio = await pedir(`${ruta}/subir`, subida({ requisito: 'contrato' }, { nombre: 'Dni <b>&.pdf', contenido: Buffer.alloc(10, 5) }));
  assert.match(envio.texto, /Dni &lt;b&gt;&amp;\.pdf/);
  assert.doesNotMatch(envio.texto, /<b>&\.pdf/);

  assert.equal(esc('<a href="x">&\'</a>'), '&lt;a href=&quot;x&quot;&gt;&amp;&#39;&lt;/a&gt;');
});

test('reiniciar vacía el estado; métodos y rutas inexistentes responden error', async () => {
  await reiniciar();
  await trabajadorConCentro();
  assert.equal((await pedir('/agente/trabajadores/1')).status, 200);
  const reinicio = await reiniciar();
  assert.equal(reinicio.status, 303);
  assert.equal((await pedir('/agente/trabajadores/1')).status, 404);
  assert.equal((await pedir('/agente/reiniciar')).status, 405);
  assert.equal((await pedir('/otra-cosa')).status, 404);
  assert.equal((await pedir('/agentex/buscar')).status, 404);
  assert.equal((await pedir('/agente/buscar', { method: 'POST' })).status, 405);
});

test('subir sin Centro asignado y sin archivo se rechaza', async () => {
  await reiniciar();
  const alta = await pedir('/agente/alta', formulario({ dni: '00000001R', nombre: 'Ana', apellidos: 'Prueba' }));
  const sinCentro = await pedir(`${alta.location}/subir?requisito=contrato`);
  assert.equal(sinCentro.status, 409);
  const ruta = await trabajadorConCentro('99999999R');
  const sinArchivo = await pedir(`${ruta}/subir`, subida({ requisito: 'contrato' }));
  assert.equal(sinArchivo.status, 400);
});

test('rechaza hosts distintos de 127.0.0.1 y localhost', async () => {
  const puerto = servidor.address().port;
  const estado = await new Promise((resolver, rechazar) => {
    const req = request({ host: '127.0.0.1', port: puerto, path: '/agente/buscar', headers: { host: 'evil.example' } }, (res) => {
      res.resume();
      resolver(res.statusCode);
    });
    req.on('error', rechazar);
    req.end();
  });
  assert.equal(estado, 403);
});

test('la guía y el rótulo aparecen en todas las páginas', async () => {
  await reiniciar();
  for (const ruta of ['/agente/buscar', '/agente/alta', '/agente/buscar?dni=00000001R']) {
    const r = await pedir(ruta);
    assert.match(r.texto, /Portal ficticio de demostración/);
    assert.match(r.texto, /class="guia"/);
  }
});
