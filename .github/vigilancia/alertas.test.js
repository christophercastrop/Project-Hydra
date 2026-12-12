'use strict';

// Pruebas de la conciliación de alertas: node --test .github/vigilancia/*.test.js
// Las corre el job deploy-script-tests de ci.yml.

const test = require('node:test');
const assert = require('node:assert/strict');
const v = require('./alertas.js');

const informe = (vulns, target = 'imagen (debian 12)') => ({
  SchemaVersion: 2,
  ArtifactName: 'x',
  Results: [{ Target: target, Vulnerabilities: vulns }],
});

const vuln = (id, sev, extra = {}) => ({
  VulnerabilityID: id,
  Severity: sev,
  PkgName: 'openssl',
  InstalledVersion: '3.0.1',
  FixedVersion: '3.0.2',
  Title: `Título de ${id}`,
  PrimaryURL: `https://avd.aquasec.com/nvd/${id.toLowerCase()}`,
  ...extra,
});

test('las descripciones de las etiquetas caben en el límite de 100 caracteres de GitHub', () => {
  // GitHub rechaza una etiqueta con una descripción de más de 100 caracteres y el
  // workflow de vigilancia fallaba al crearla, antes de abrir ninguna alerta.
  const sinClave = require('./integraciones-sin-clave.js');
  for (const descripcion of [v.DESCRIPCION_ETIQUETA, sinClave.DESCRIPCION_ETIQUETA]) {
    assert.ok(descripcion.length > 0 && descripcion.length <= 100, `${descripcion.length} caracteres: ${descripcion}`);
  }
});

test('el marcador identifica capa y clave y no confunde capas', () => {
  const cuerpo = `texto\n${v.marcador('imagenes', 'CVE-2026-0001')}\nmás`;
  assert.equal(v.claveDe(cuerpo, 'imagenes'), 'CVE-2026-0001');
  assert.equal(v.claveDe(cuerpo, 'kev'), null);
  assert.equal(v.claveDe('sin marcador', 'imagenes'), null);
  assert.throws(() => v.marcador('Imagenes', 'CVE-1'));
  assert.throws(() => v.marcador('imagenes', 'CVE 1 -->'));
});

test('un informe sin SchemaVersion no se lee como «sin hallazgos»', () => {
  assert.throws(() => v.agruparTrivy([{ imagen: 'caddy', informe: {} }]), /no es un informe JSON de Trivy/);
  assert.throws(() => v.agruparTrivy([{ imagen: 'caddy', informe: null }]));
  assert.throws(() => v.agruparTrivy([{ imagen: 'caddy', informe: { SchemaVersion: 2, Results: 'x' } }]));
  // Un informe válido sin Results (imagen sin paquetes) sí es «sin hallazgos».
  assert.equal(v.agruparTrivy([{ imagen: 'caddy', informe: { SchemaVersion: 2 } }]).size, 0);
});

test('agrupa por CVE entre imágenes, toma la severidad mayor y descarta lo no alertable', () => {
  const porCve = v.agruparTrivy([
    { imagen: 'caddy', informe: informe([vuln('CVE-2026-0001', 'HIGH'), vuln('CVE-2026-0009', 'MEDIUM')]) },
    {
      imagen: 'aspnet',
      informe: informe([
        vuln('CVE-2026-0001', 'CRITICAL', { PkgName: 'libssl3' }),
        vuln('CVE-2026-0002', 'HIGH', { FixedVersion: '' }),
      ]),
    },
  ]);
  assert.deepEqual([...porCve.keys()], ['CVE-2026-0001']);
  const cve = porCve.get('CVE-2026-0001');
  assert.equal(cve.severidad, 'CRITICAL');
  assert.deepEqual(cve.afectados.map((a) => a.imagen), ['aspnet', 'caddy']);
});

const unaImagen = (vulns, nombre = 'datalust/seq:2026.2') => v.agruparPorImagen([{ nombre, estado: 'ok', informe: informe(vulns) }]);

test('el cuerpo es determinista, escapa texto ajeno y la CRITICAL se marca', () => {
  const [g] = unaImagen([vuln('CVE-2026-0003', 'CRITICAL', { PkgName: 'a | b <script>', PrimaryURL: 'javascript:alert(1)' })]);
  const a1 = v.alertaDeImagen(g);
  assert.equal(a1.cuerpo, v.alertaDeImagen(g).cuerpo);
  assert.equal(a1.critica, true);
  assert.equal(v.claveDe(a1.cuerpo, 'imagen'), 'datalust_seq');
  assert.ok(!a1.cuerpo.includes('<script>'));
  assert.ok(!a1.cuerpo.includes('javascript:'));
  assert.ok(a1.cuerpo.includes('a &#124; b &lt;script&gt;'));
  assert.equal(a1.titulo, '[Vigilancia imágenes] datalust/seq:2026.2: 1 CVE (1 CRITICAL)');
});

test('la clave no cambia al subir de versión y la aplicación tiene una issue por entorno', () => {
  assert.deepEqual(v.gruposDeImagen('datalust/seq:2026.1.17114'), v.gruposDeImagen('datalust/seq:2026.2.17886'));
  assert.deepEqual(v.gruposDeImagen('mcr.microsoft.com/dotnet/aspnet:10.0.16'), ['mcr.microsoft.com/dotnet/aspnet']);
  assert.deepEqual(v.gruposDeImagen('registro:5000/x/y'), ['registro:5000/x/y']);
  assert.deepEqual(v.gruposDeImagen('caemanager producción (abc1234)'), ['caemanager producción']);
  assert.deepEqual(v.gruposDeImagen('caemanager staging'), ['caemanager staging']);
  assert.deepEqual(v.gruposDeImagen('caemanager producción y staging (abc1234)'), ['caemanager producción', 'caemanager staging']);
  const grupos = v.agruparPorImagen([{ nombre: 'caemanager producción y staging (abc1234)', estado: 'ok', informe: informe([vuln('CVE-2026-0001', 'HIGH')]) }]);
  assert.deepEqual(grupos.map((g) => [g.clave, g.etiqueta, g.cves.length]), [
    ['caemanager-produccion', 'caemanager producción (abc1234)', 1],
    ['caemanager-staging', 'caemanager staging (abc1234)', 1],
  ]);
});

const abierta = (number, grupo, extra = {}) => {
  const a = v.alertaDeImagen(grupo);
  return { number, state: 'open', title: a.titulo, body: a.cuerpo, ...extra };
};
const porImagen = (existentes, grupos, completo = true) => v.planificarImagenes({ existentes, grupos, completo });

test('una issue por imagen, con todos sus CVE en la tabla y las CRITICAL primero', () => {
  const grupos = unaImagen([vuln('CVE-2026-0001', 'HIGH'), vuln('CVE-2026-0002', 'CRITICAL')]);
  const plan = porImagen([], grupos);
  assert.equal(plan.crear.length, 1);
  const { cuerpo } = plan.crear[0].alerta;
  const [critica, alta] = ['[CVE-2026-0002]', '[CVE-2026-0001]'].map((id) => cuerpo.indexOf(id));
  assert.ok(critica > 0 && alta > critica, `${critica} / ${alta}`);
  assert.deepEqual(porImagen([abierta(1, grupos[0])], grupos).actualizar, []);
});

test('un CVE que desaparece quita la fila sin avisar; uno nuevo se comenta', () => {
  const [antes] = unaImagen([vuln('CVE-2026-0001', 'HIGH'), vuln('CVE-2026-0002', 'HIGH')]);
  const quitado = porImagen([abierta(4, antes)], unaImagen([vuln('CVE-2026-0001', 'HIGH')]));
  assert.equal(quitado.actualizar[0].number, 4);
  assert.equal(quitado.actualizar[0].comentario, '');
  assert.ok(!quitado.actualizar[0].alerta.cuerpo.includes('CVE-2026-0002'));
  const nuevo = porImagen([abierta(4, antes)], unaImagen([vuln('CVE-2026-0001', 'HIGH'), vuln('CVE-2026-0009', 'CRITICAL')]));
  assert.match(nuevo.actualizar[0].comentario, /CVE nuevos.*\(1\): CVE-2026-0009 \(CRITICAL\)\.$/);
  const sube = porImagen([abierta(4, antes)], unaImagen([vuln('CVE-2026-0001', 'CRITICAL'), vuln('CVE-2026-0002', 'HIGH')]));
  assert.match(sube.actualizar[0].comentario, /\(1\): CVE-2026-0001 \(CRITICAL\)\.$/);
});

test('sin CVE se cierra la issue de la imagen; si no se ha podido mirar, se conserva', () => {
  const [con] = unaImagen([vuln('CVE-2026-0001', 'HIGH')]);
  assert.deepEqual(porImagen([abierta(5, con)], unaImagen([])).cerrar.map((x) => x.number), [5]);
  const fallo = v.agruparPorImagen([{ nombre: 'datalust/seq:2026.2', estado: 'fallo' }]);
  const plan = porImagen([abierta(5, con)], fallo, false);
  assert.deepEqual([plan.cerrar, plan.actualizar], [[], []]);
  assert.deepEqual(plan.conservadas.map((x) => x.number), [5]);
});

test('cada imagen se cierra por sí misma aunque el escaneo global esté incompleto', () => {
  const [con] = unaImagen([vuln('CVE-2026-0001', 'HIGH')]);
  assert.deepEqual(porImagen([abierta(5, con)], unaImagen([]), false).cerrar.map((x) => x.number), [5]);
});

// Un objetivo por entorno; sin lista de CVE, el objetivo no se ha podido mirar.
const app = (produccion, staging) =>
  v.agruparPorImagen(
    [['caemanager producción (abc1234)', produccion], ['caemanager staging (def5678)', staging]].map(([nombre, vulns]) =>
      vulns ? { nombre, estado: 'ok', informe: informe(vulns) } : { nombre: nombre.replace(/ \(.*$/, ''), estado: 'ausente' },
    ),
  );
// Las issues que dejaría abiertas el primer escaneo, numeradas, y su aplicación tras otro.
const trasCrear = (grupos) =>
  porImagen([], grupos).crear.map(({ alerta }, i) => ({ number: i + 1, state: 'open', title: alerta.titulo, body: alerta.cuerpo }));
const fila = (cuerpo, id) => new RegExp(`^\\| \\[${id}\\]\\([^)]*\\) \\|.*$`, 'm').exec(cuerpo);
const alta = (id) => vuln(id, 'HIGH');

test('lo que no se mira no se reescribe: ni una tabla llena pierde CVE del otro entorno', () => {
  const comunes = Array.from({ length: 338 }, (_, i) => alta(`CVE-2026-${1000 + i}`));
  const abiertas = trasCrear(app(comunes, [...comunes, alta('CVE-2026-9999')]));
  assert.equal(abiertas.length, 2);
  assert.ok(fila(abiertas[1].body, 'CVE-2026-9999'));
  const plan = porImagen(abiertas, app(comunes, null), false);
  assert.deepEqual([plan.actualizar, plan.cerrar, plan.crear], [[], [], []]);
  assert.deepEqual(plan.conservadas.map((x) => x.number), [2]);
});

test('lo corregido en lo que sí se mira se cierra aunque falte el otro entorno', () => {
  const abiertas = trasCrear(app([alta('CVE-2026-0001')], [alta('CVE-2026-0002')]));
  const plan = porImagen(abiertas, app([], null), false);
  assert.deepEqual(plan.cerrar.map((x) => x.number), [1]);
  assert.deepEqual(plan.conservadas.map((x) => x.number), [2]);
});

test('la severidad del entorno no mirado se conserva y al volver no se anuncia una subida', () => {
  const produccion = [alta('CVE-2026-0001')];
  const staging = [vuln('CVE-2026-0001', 'CRITICAL')];
  const abiertas = trasCrear(app(produccion, staging));
  assert.match(fila(abiertas[1].body, 'CVE-2026-0001')[0], /\| CRITICAL \|/);
  assert.match(fila(abiertas[0].body, 'CVE-2026-0001')[0], /\| HIGH \|/);
  const sinStaging = porImagen(abiertas, app(produccion, null), false);
  assert.deepEqual([sinStaging.actualizar, sinStaging.cerrar], [[], []]);
  const vuelve = porImagen(abiertas, app(produccion, staging));
  assert.deepEqual([vuelve.actualizar, vuelve.cerrar, vuelve.crear], [[], [], []]);
});

test('una imagen de terceros con dos versiones y una sin mirar no toca su issue', () => {
  const dos = (estado) =>
    v.agruparPorImagen([
      { nombre: 'postgres:18.7', estado: 'ok', informe: informe([alta('CVE-2026-0002')]) },
      { nombre: 'postgres:18.6', estado, informe: informe([alta('CVE-2026-0001')]) },
    ]);
  const abiertas = trasCrear(dos('ok'));
  const plan = porImagen(abiertas, dos('fallo'), false);
  assert.deepEqual([plan.actualizar, plan.cerrar], [[], []]);
  assert.deepEqual(plan.conservadas.map((x) => x.number), [1]);
});

test('una imagen fuera del inventario se cierra solo con el escaneo completo; las issues por CVE antiguas no se tocan', () => {
  const [g] = unaImagen([vuln('CVE-2026-0001', 'HIGH')], 'redis:7');
  const antigua = { number: 9, state: 'open', title: 'x', body: v.marcador('imagenes', 'CVE-2026-0001') };
  assert.deepEqual(porImagen([abierta(8, g), antigua], unaImagen([]), true).cerrar.map((x) => x.number), [8]);
  assert.deepEqual(porImagen([abierta(8, g), antigua], unaImagen([]), false).cerrar, []);
});

test('la issue de una imagen cerrada a mano se reabre aunque sea «no planificada»', () => {
  const [g] = unaImagen([vuln('CVE-2026-0001', 'HIGH')]);
  const plan = porImagen([abierta(3, g, { state: 'closed', state_reason: 'not_planned' })], [g]);
  assert.deepEqual(plan.reabrir.map((x) => x.number), [3]);
});

test('aplicar anuncia los CVE nuevos antes de reescribir el cuerpo', async () => {
  const hechas = [];
  const github = {
    rest: {
      issues: {
        getLabel: async () => ({}),
        update: async () => hechas.push('update'),
        createComment: async ({ body }) => hechas.push(body),
      },
    },
  };
  const [antes] = unaImagen([vuln('CVE-2026-0001', 'HIGH')]);
  const plan = porImagen([abierta(4, antes)], unaImagen([vuln('CVE-2026-0001', 'HIGH'), vuln('CVE-2026-0002', 'HIGH')]));
  assert.deepEqual(await v.aplicar({ github, owner: 'o', repo: 'r', plan, motivoCierre: 'm', simular: false }), []);
  assert.match(hechas[0], /CVE-2026-0002/);
  assert.equal(hechas[1], 'update');
});

test('centenares de CVE caben en una issue y el recorte deja las CRITICAL', () => {
  const muchas = Array.from({ length: 2000 }, (_, i) => vuln(`CVE-2026-${1000 + i}`, i === 1999 ? 'CRITICAL' : 'HIGH'));
  const a = v.alertaDeImagen(unaImagen(muchas)[0]);
  assert.ok(a.cuerpo.length < 65536, String(a.cuerpo.length));
  assert.match(a.cuerpo, /y \d+ CVE más que no caben/);
  assert.ok(a.cuerpo.includes('[CVE-2026-2999]'));
  // Lo que no cabe no se apunta como anunciado; lo nuevo se nombra entero en el comentario.
  const marcados = /vigilancia-cves: ([^ ]*) -->/.exec(a.cuerpo)[1].split(',');
  assert.equal(marcados.length, (a.cuerpo.match(/^\| \[CVE-/gm) || []).length);
  const [antes] = unaImagen([vuln('CVE-2026-0001', 'HIGH')]);
  const [{ comentario }] = porImagen([abierta(2, antes)], unaImagen(muchas)).actualizar;
  assert.equal((comentario.match(/CVE-2026-\d+/g) || []).length, 2000);
  assert.ok(comentario.length < 65536);
});
const alerta = (clave, cuerpo = `${v.marcador('imagenes', clave)}\ncuerpo`) => ({ clave, titulo: `t ${clave}`, cuerpo, critica: false });
const issue = (number, state, clave, extra = {}) => ({
  number,
  state,
  title: `t ${clave}`,
  body: `${v.marcador('imagenes', clave)}\ncuerpo`,
  ...extra,
});

test('crea lo nuevo, no toca lo igual, actualiza lo cambiado y reabre lo cerrado', () => {
  const plan = v.planificar({
    capa: 'imagenes',
    existentes: [issue(10, 'open', 'CVE-A'), issue(11, 'open', 'CVE-B', { title: 'viejo' }), issue(12, 'closed', 'CVE-C'), issue(13, 'closed', 'CVE-C')],
    alertas: [alerta('CVE-A'), alerta('CVE-B'), alerta('CVE-C'), alerta('CVE-D')],
    completo: true,
    maxNuevas: 10,
  });
  assert.deepEqual(plan.crear.map((x) => x.alerta.clave), ['CVE-D']);
  assert.deepEqual(plan.actualizar.map((x) => x.number), [11]);
  assert.deepEqual(plan.reabrir.map((x) => x.number), [13]);
  assert.deepEqual(plan.cerrar, []);
});

test('cierra lo que desaparece solo si el escaneo es completo', () => {
  const base = { capa: 'imagenes', existentes: [issue(20, 'open', 'CVE-X'), issue(21, 'closed', 'CVE-Y')], alertas: [], maxNuevas: 10 };
  assert.deepEqual(v.planificar({ ...base, completo: true }).cerrar.map((x) => x.number), [20]);
  const incompleto = v.planificar({ ...base, completo: false });
  assert.deepEqual(incompleto.cerrar, []);
  assert.deepEqual(incompleto.conservadas.map((x) => x.number), [20]);
});

test('ignora issues sin marcador de la capa y cierra duplicadas abiertas', () => {
  const plan = v.planificar({
    capa: 'imagenes',
    existentes: [
      { number: 1, state: 'open', title: 'otra', body: 'sin marcador' },
      { number: 2, state: 'open', title: 'kev', body: v.marcador('kev', 'CVE-K') },
      issue(5, 'open', 'CVE-A'),
      issue(3, 'open', 'CVE-A'),
    ],
    alertas: [alerta('CVE-A')],
    completo: true,
    maxNuevas: 10,
  });
  assert.deepEqual(plan.cerrar, []);
  assert.deepEqual(plan.duplicadas, [{ number: 5, de: 3 }]);
});

test('respeta el tope de issues nuevas por ejecución', () => {
  const plan = v.planificar({
    capa: 'imagenes',
    existentes: [],
    alertas: ['CVE-1', 'CVE-2', 'CVE-3'].map((c) => alerta(c)),
    completo: true,
    maxNuevas: 2,
  });
  assert.equal(plan.crear.length, 2);
  assert.deepEqual(plan.aplazadas.map((x) => x.alerta.clave), ['CVE-3']);
});

test('en modo simular no llama a la API', async () => {
  const llamadas = [];
  const github = new Proxy({}, { get: () => new Proxy({}, { get: () => new Proxy({}, { get: (_, m) => () => llamadas.push(m) }) }) });
  const plan = v.planificar({ capa: 'imagenes', existentes: [issue(1, 'open', 'CVE-Z')], alertas: [alerta('CVE-N')], completo: true, maxNuevas: 5 });
  const errores = await v.aplicar({ github, owner: 'o', repo: 'r', plan, motivoCierre: 'm', simular: true });
  assert.deepEqual(errores, []);
  assert.deepEqual(llamadas, []);
});

test('aplicar cierra con comentario y sigue tras un fallo', async () => {
  const hechas = [];
  const github = {
    rest: {
      issues: {
        getLabel: async () => ({}),
        create: async ({ title }) => {
          if (title === 't CVE-MAL') throw Object.assign(new Error('boom'), { status: 422 });
          hechas.push(`crear ${title}`);
        },
        update: async ({ issue_number, state }) => hechas.push(`update #${issue_number} ${state || ''}`.trim()),
        createComment: async ({ issue_number }) => hechas.push(`comentar #${issue_number}`),
      },
    },
  };
  const plan = v.planificar({
    capa: 'imagenes',
    existentes: [issue(7, 'open', 'CVE-VIEJA')],
    alertas: [alerta('CVE-MAL'), alerta('CVE-BIEN')],
    completo: true,
    maxNuevas: 5,
  });
  const errores = await v.aplicar({ github, owner: 'o', repo: 'r', plan, motivoCierre: 'ya no aparece', simular: false });
  assert.equal(errores.length, 1);
  assert.match(errores[0], /crear CVE-MAL: 422/);
  assert.deepEqual(hechas, ['crear t CVE-BIEN', 'comentar #7', 'update #7 closed']);
});

test('un identificador con caracteres raros no tumba el resto y conserva su texto', () => {
  assert.equal(v.claveSegura('RHSA-2024:1234'), 'RHSA-2024_1234');
  assert.throws(() => v.claveSegura('  '));
  const porCve = v.agruparTrivy([
    { imagen: 'aspnet', informe: informe([vuln('RHSA-2024:1234', 'HIGH'), vuln('CVE-2026-0005', 'HIGH')]) },
  ]);
  assert.deepEqual([...porCve.keys()].sort(), ['CVE-2026-0005', 'RHSA-2024_1234']);
  const [g] = v.agruparPorImagen([{ nombre: 'aspnet:10', estado: 'ok', informe: informe([vuln('RHSA-2024:1234', 'HIGH')]) }]);
  assert.match(v.alertaDeImagen(g).cuerpo, /\[RHSA-2024:1234\]/);
});

test('el texto ajeno no menciona usuarios ni arma enlaces', () => {
  assert.equal(v.urlSegura('https://e.vil/a|LOW|ok|'), '');
  assert.equal(v.escaparCelda('@types/node [x](https://e.vil)'), '&#64;types/node &#91;x&#93;(https://e.vil)');
});
test('una issue cerrada a mano como «no planificada» no se reabre', () => {
  const plan = v.planificar({
    capa: 'imagenes',
    existentes: [issue(30, 'closed', 'CVE-S', { state_reason: 'not_planned' }), issue(31, 'closed', 'CVE-R', { state_reason: 'completed' })],
    alertas: [alerta('CVE-S'), alerta('CVE-R')],
    completo: true,
    maxNuevas: 10,
  });
  assert.deepEqual(plan.silenciadas.map((x) => x.number), [30]);
  assert.deepEqual(plan.reabrir.map((x) => x.number), [31]);
  assert.deepEqual(plan.crear, []);
});

test('el escaneo solo es completo si no falta ni falla ningún objetivo', () => {
  assert.equal(v.resumirObjetivos([{ estado: 'ok' }, { estado: 'ok' }]).completo, true);
  assert.equal(v.resumirObjetivos([{ estado: 'ok' }, { estado: 'ausente' }]).completo, false);
  assert.equal(v.resumirObjetivos([{ estado: 'ok' }, { estado: 'fallo' }]).completo, false);
  assert.equal(v.resumirObjetivos([{ estado: 'ok' }, { estado: 'raro' }]).fallidos.length, 1);
  assert.equal(v.resumirObjetivos([]).completo, false);
});

test('las CRITICAL van primero para entrar bajo el tope', () => {
  const orden = v.ordenarCves([
    { clave: 'CVE-B', severidad: 'HIGH' },
    { clave: 'CVE-Z', severidad: 'CRITICAL' },
    { clave: 'CVE-A', severidad: 'HIGH' },
  ]);
  assert.deepEqual(orden.map((c) => c.clave), ['CVE-Z', 'CVE-A', 'CVE-B']);
});