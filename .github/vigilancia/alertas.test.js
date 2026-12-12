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

test('un CVE que desaparece quita la fila sin avisar; uno nuevo se comenta', async () => {
  const [antes] = unaImagen([vuln('CVE-2026-0001', 'HIGH'), vuln('CVE-2026-0002', 'HIGH')]);
  const issues = [abierta(4, antes)];
  const quitado = await ejecutar(issues, unaImagen([alta('CVE-2026-0001')]));
  assert.deepEqual(pasos(quitado), ['etiqueta', 'editar']);
  assert.equal(quitado[1].issue_number, 4);
  assert.ok(!issues[0].body.includes('CVE-2026-0002'));
  const nueva = vuln('CVE-2026-0009', 'CRITICAL');
  const nuevo = await ejecutar(issues, unaImagen([alta('CVE-2026-0001'), nueva]));
  assert.match(comentarios(nuevo)[0], /CVE nuevos.*\(1\): CVE-2026-0009 \(CRITICAL\)\.$/);
  const sube = await ejecutar(issues, unaImagen([vuln('CVE-2026-0001', 'CRITICAL'), nueva]));
  assert.match(comentarios(sube)[0], /\(1\): CVE-2026-0001 \(CRITICAL\)\.$/);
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

test('una imagen con una versión sin mirar y sin novedades conserva su issue', () => {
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

// Octokit en memoria: solo persisten las escrituras que han terminado con éxito.
async function ejecutar(existentes, grupos, fallo = 0) {
  const plan = porImagen(existentes, grupos, grupos.every((g) => g.completo));
  const { llamadas, errores } = await aplicarPlan(existentes, plan, fallo);
  if (fallo) assert.match(errores.join(), /fallo en/);
  else assert.deepEqual(errores, []);
  return llamadas;
}

async function aplicarPlan(existentes, plan, fallo = 0) {
  const llamadas = [];
  const registrar = (paso, accion) => async (datos) => {
    llamadas.push({ paso, ...datos });
    if (llamadas.length === fallo) throw new Error(`fallo en ${paso}`);
    return accion?.(datos);
  };
  const issues = {
    getLabel: registrar('etiqueta'),
    createComment: registrar('comentar'),
    create: registrar('crear', ({ title, body }) => {
      const data = { number: existentes.length + 1, title, body, state: 'open' };
      existentes.push(data);
      return { data };
    }),
    update: registrar('editar', ({ issue_number, owner, repo, ...cambios }) => {
      Object.assign(existentes.find((i) => i.number === issue_number), cambios);
    }),
  };
  const errores = await v.aplicar({ github: { rest: { issues } }, owner: 'o', repo: 'r', plan, motivoCierre: 'sin CVE' });
  return { llamadas, errores };
}

const comentarios = (llamadas) => llamadas.filter((l) => l.paso === 'comentar').map((l) => l.body);
const pasos = (llamadas) => llamadas.map((l) => l.paso);
const marca = (issue) => /<!-- vigilancia-cves: ([^ ]*) -->/.exec(issue.body)?.[1].split(',').filter(Boolean) || [];
const muchasAltas = (cantidad) => Array.from({ length: cantidad }, (_, i) => alta(`CVE-2026-${1000 + i}`));
const dosVersiones = (primera, segunda) => v.agruparPorImagen([
  { nombre: 'redis:7', estado: 'ok', informe: informe(primera) },
  { nombre: 'redis:8', estado: segunda ? 'ok' : 'fallo', informe: informe(segunda) },
]);

test('un cambio fuera de las filas visibles y sin cambio de recuento se anuncia una vez', async () => {
  const comunes = muchasAltas(800);
  const issues = trasCrear(unaImagen([...comunes, alta('CVE-2026-9000')]));
  const hoy = unaImagen([...comunes, alta('CVE-2026-9001')]);
  const llamadas = await ejecutar(issues, hoy);
  assert.deepEqual(pasos(llamadas), ['etiqueta', 'comentar', 'editar']);
  const avisos = comentarios(llamadas);
  assert.equal(avisos.length, 1);
  assert.match(avisos[0], /\(1\): CVE-2026-9001/);
  assert.equal(fila(issues[0].body, 'CVE-2026-9001'), null);
  assert.equal(marca(issues[0]).length, 801);
  assert.ok(!marca(issues[0]).includes('CVE-2026-9000'));
  assert.deepEqual(await ejecutar(issues, hoy), []);
  assert.match(comentarios(await ejecutar(issues, unaImagen([...comunes, alta('CVE-2026-9000')])))[0], /CVE-2026-9000/);
});

test('con una versión sin escanear se anuncian la crítica nueva y la subida sin olvidar las anteriores', async () => {
  const issues = trasCrear(dosVersiones([alta('CVE-A')], [vuln('CVE-B', 'CRITICAL')]));
  const parcial = dosVersiones([vuln('CVE-A', 'CRITICAL'), alta('CVE-B'), vuln('CVE-C', 'CRITICAL')]);
  const avisos = comentarios(await ejecutar(issues, parcial));
  assert.equal(avisos.length, 1);
  assert.match(avisos[0], /CVE-A \(CRITICAL\).*CVE-C \(CRITICAL\)/);
  assert.doesNotMatch(avisos[0], /CVE-B/);
  assert.deepEqual(marca(issues[0]).sort(), ['CVE-A:C', 'CVE-B:C', 'CVE-C:C']);
  assert.deepEqual(await ejecutar(issues, parcial), []);
});

test('la reapertura nombra solo las novedades y sin ellas no comenta', async () => {
  const issues = trasCrear(unaImagen([alta('CVE-A')]));
  issues[0].state = 'closed';
  const hoy = unaImagen([alta('CVE-A'), alta('CVE-B')]);
  const avisos = comentarios(await ejecutar(issues, hoy));
  assert.match(avisos.join(), /CVE-B/);
  assert.doesNotMatch(avisos.join(), /CVE-A/);
  assert.equal(issues[0].state, 'open');
  issues[0].state = 'closed';
  assert.deepEqual(comentarios(await ejecutar(issues, hoy)), []);
  assert.equal(issues[0].state, 'open');
});

test('la reapertura parcial preserva las filas y deja abiertas las duplicadas', async () => {
  const issues = trasCrear(dosVersiones(muchasAltas(800), [vuln('CVE-B', 'CRITICAL')]));
  const tabla = () => issues[0].body.match(/^\|.*$/gm);
  const anterior = tabla();
  assert.ok(anterior.length > 100 && anterior.length < 800);
  assert.ok(fila(issues[0].body, 'CVE-B'));
  issues[0].state = 'closed';
  await ejecutar(issues, dosVersiones([alta('CVE-C')]));
  assert.equal(issues[0].state, 'open');
  assert.deepEqual(tabla(), anterior);
  assert.match(issues[0].body, /Escaneo incompleto/);
  assert.equal(marca(issues[0]).length, 802);
  assert.ok(marca(issues[0]).includes('CVE-B:C'));
  issues.push(abierta(2, dosVersiones([], [alta('CVE-D')])[0]));
  await ejecutar(issues, dosVersiones([alta('CVE-E')]));
  assert.deepEqual(tabla(), anterior);
  assert.equal(issues[1].state, 'open');
  assert.ok(fila(issues[1].body, 'CVE-D'));
  assert.deepEqual(comentarios(await ejecutar(issues, dosVersiones([]))), []);
  await ejecutar(issues, dosVersiones([alta('CVE-E')], []));
  assert.equal(issues[1].state, 'closed');
  assert.deepEqual(marca(issues[0]), ['CVE-E']);
});

test('los comentarios se parten entre CVE y un fallo intermedio deja todos pendientes', async () => {
  const inicial = unaImagen([alta('CVE-A')]);
  const hoy = unaImagen(muchasAltas(3000));
  const issues = trasCrear(inicial);
  const avisos = comentarios(await ejecutar(issues, hoy));
  assert.ok(avisos.length > 1);
  assert.ok(avisos.every((c) => c.length <= 60000));
  assert.deepEqual(avisos.flatMap((c) => c.match(/CVE-2026-\d+ \(HIGH\)/g)), hoy[0].cves.map((c) => `${c.id} (HIGH)`));
  assert.equal(marca(issues[0]).length, 3000);
  assert.deepEqual(await ejecutar(issues, hoy), []);
  const pendientes = trasCrear(inicial);
  assert.deepEqual(pasos(await ejecutar(pendientes, hoy, 3)), ['etiqueta', 'comentar', 'comentar']);
  assert.deepEqual(marca(pendientes[0]), ['CVE-A']);
  assert.deepEqual(comentarios(await ejecutar(pendientes, hoy)), avisos);
});

test('los identificadores ajenos se neutralizan en el registro, el cuerpo y el comentario', async () => {
  const issues = trasCrear(unaImagen([alta('CVE-A')]));
  const hoy = unaImagen([vuln('CVE-X\r\n::warning::@equipo', 'HIGH', {
    PkgName: 'pkg::error::@equipo', PrimaryURL: 'https://x.test/::error::@equipo',
  })]);
  const avisos = comentarios(await ejecutar(issues, hoy));
  const yaml = require('node:fs').readFileSync(require.resolve('../workflows/vigilancia-imagenes.yml'), 'utf8');
  const linea = yaml.split('\n').find((l) => l.includes('core.info') && l.includes('g.cves.map'));
  const registro = [];
  require('node:vm').runInNewContext(linea, { grupos: hoy, v, core: { info: (s) => registro.push(s) } });
  for (const texto of [registro[0], avisos[0], issues[0].body]) {
    assert.match(texto, /CVE-X/);
    assert.doesNotMatch(texto, /::|@equipo|\r|CVE-X\n/);
  }
  assert.doesNotMatch(registro[0], /\n/);
});

test('la reapertura comenta antes de editar y reintenta tras fallar en cada paso', async () => {
  const cerrada = abierta(4, unaImagen([alta('CVE-A')])[0], { state: 'closed' });
  const hoy = unaImagen([alta('CVE-B')]);
  const orden = ['etiqueta', 'comentar', 'editar'];
  for (let fallo = 1; fallo <= orden.length; fallo++) {
    const issues = [{ ...cerrada }];
    assert.deepEqual(pasos(await ejecutar(issues, hoy, fallo)), orden.slice(0, fallo));
    assert.deepEqual(issues[0], cerrada);
    const llamadas = await ejecutar(issues, hoy);
    assert.deepEqual(pasos(llamadas), orden);
    assert.ok(llamadas.slice(1).every((l) => l.issue_number === 4));
    assert.equal(llamadas[2].state, 'open');
    assert.deepEqual(marca(issues[0]), ['CVE-B']);
  }
});

test('crear y migrar una issue sin marcador solo confirman los CVE tras comentar', async () => {
  const hoy = unaImagen([alta('CVE-A')]);
  const orden = ['etiqueta', 'crear', 'comentar', 'editar'];
  for (let fallo = 1; fallo <= orden.length; fallo++) {
    const issues = [];
    assert.deepEqual(pasos(await ejecutar(issues, hoy, fallo)), orden.slice(0, fallo));
    if (fallo < 3) assert.equal(issues.length, 0);
    else assert.doesNotMatch(issues[0].body, /vigilancia-cves/);
    const llamadas = await ejecutar(issues, hoy);
    assert.match(comentarios(llamadas)[0], /CVE-A/);
    assert.equal(issues.length, 1);
    assert.deepEqual(marca(issues[0]), ['CVE-A']);
    assert.deepEqual(await ejecutar(issues, hoy), []);
  }
});

test('al desaparecer el último CVE se vacía el marcador y al volver se anuncia', async () => {
  const hoy = unaImagen([alta('CVE-A')]);
  const issues = trasCrear(hoy);
  await ejecutar(issues, unaImagen([]));
  assert.equal(issues[0].state, 'closed');
  assert.deepEqual(marca(issues[0]), []);
  assert.match(comentarios(await ejecutar(issues, hoy))[0], /CVE-A/);
});

test('una imagen que no cabe no silencia a las demás ni oculta los errores de GitHub', async () => {
  const antes = unaImagen([alta('CVE-A')], 'redis:7')[0];
  const issues = [abierta(1, antes), abierta(2, antes)];
  const plan = porImagen(issues, [
    ...unaImagen(muchasAltas(5000), 'redis:7'),
    ...unaImagen([alta('X'.repeat(60000))], 'otra:1'),
    ...unaImagen([alta('CVE-B')]),
  ]);
  assert.deepEqual(plan.duplicadas, []);
  assert.equal(plan.errores.length, 2);
  assert.match(plan.errores[0], /marcador.*redis/);
  assert.match(plan.errores[1], /otra.*comentario/);
  const { llamadas, errores } = await aplicarPlan(issues, plan);
  assert.deepEqual(pasos(llamadas), ['etiqueta', 'crear', 'comentar', 'editar']);
  assert.match(comentarios(llamadas)[0], /CVE-B/);
  assert.deepEqual(marca(issues[2]), ['CVE-B']);
  assert.deepEqual(errores, plan.errores);
  const fallo = await aplicarPlan(issues.slice(0, 2), plan, 4);
  assert.deepEqual(fallo.errores.slice(0, 2), plan.errores);
  assert.match(fallo.errores[2], /fallo en editar/);
});

test('la reapertura parcial tras un escaneo limpio no rescata filas corregidas', async () => {
  const issues = trasCrear(dosVersiones(muchasAltas(800), []));
  await ejecutar(issues, dosVersiones([], []));
  await ejecutar(issues, dosVersiones([alta('CVE-B')]));
  assert.equal(issues[0].state, 'open');
  assert.doesNotMatch(issues[0].body, /CVE-2026-|CVE más que no caben/);
  assert.ok(fila(issues[0].body, 'CVE-B'));
});

test('la duplicada que pasa a principal anuncia el CVE que vuelve', async () => {
  const ayer = unaImagen([alta('CVE-A')]);
  const issues = [abierta(1, ayer[0]), abierta(2, ayer[0])];
  await ejecutar(issues, unaImagen([alta('CVE-B')]));
  assert.equal(issues[1].state, 'closed');
  issues[0].state = 'closed';
  const llamadas = await ejecutar(issues, ayer);
  assert.equal(issues[1].state, 'open');
  assert.ok(comentarios(llamadas).some((c) => c.includes('CVE-A')));
});

test('la duplicada solo se vacía al cerrarse tras publicar la principal', async () => {
  const [ayer] = unaImagen([alta('CVE-A')]);
  const hoy = unaImagen([alta('CVE-B')]);
  for (let fallo = 1; fallo <= 5; fallo++) {
    const issues = [abierta(1, ayer), abierta(2, ayer)];
    await ejecutar(issues, hoy, fallo);
    assert.deepEqual(issues[1], abierta(2, ayer));
    const avisos = comentarios(await ejecutar(issues, hoy));
    assert.equal(avisos.some((c) => c.includes('CVE-B')), fallo <= 3);
    assert.deepEqual(marca(issues[0]), ['CVE-B']);
    assert.equal(issues[1].state, 'closed');
    assert.deepEqual(marca(issues[1]), []);
    assert.ok(!fila(issues[1].body, 'CVE-A'));
  }
});

test('los parciales conservan una sola vez el aviso de la tabla recortada', async () => {
  const issues = trasCrear(dosVersiones(muchasAltas(800), []));
  const avisos = () => issues[0].body.match(/^… y \d+ CVE más que no caben.*$/gm);
  const anterior = avisos();
  assert.equal(anterior.length, 1);
  for (const id of ['CVE-B', 'CVE-C']) {
    await ejecutar(issues, dosVersiones([alta(id)]));
    assert.deepEqual(avisos(), anterior);
  }
});

test('el escaneo limpio vacía el marcador de una issue cerrada a mano sin reabrirla', async () => {
  const issues = [abierta(1, unaImagen([alta('CVE-A')])[0], { state: 'closed', state_reason: 'not_planned' })];
  assert.deepEqual(pasos(await ejecutar(issues, unaImagen([]))), ['etiqueta', 'editar']);
  assert.equal(issues[0].state, 'closed');
  assert.deepEqual(marca(issues[0]), []);
  assert.deepEqual(await ejecutar(issues, unaImagen([])), []);
});

test('el marcador completo tiene prioridad y la tabla recortada deja las CRITICAL', () => {
  const muchas = Array.from({ length: 2000 }, (_, i) => vuln(`CVE-2026-${1000 + i}`, i === 1999 ? 'CRITICAL' : 'HIGH'));
  const a = v.alertaDeImagen(unaImagen(muchas)[0]);
  assert.ok(a.cuerpo.length < 65536, String(a.cuerpo.length));
  assert.match(a.cuerpo, /y \d+ CVE más que no caben/);
  assert.ok(a.cuerpo.includes('[CVE-2026-2999]'));
  const marcados = marca({ body: a.cuerpo });
  assert.equal(marcados.length, 2000);
  assert.ok(marcados.includes('CVE-2026-2999:C'));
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

test('las demás capas comentan al reabrir', async () => {
  const existentes = [issue(7, 'closed', 'CVE-A')];
  const plan = v.planificar({ capa: 'imagenes', existentes, alertas: [alerta('CVE-A')], completo: true, maxNuevas: 5 });
  const { llamadas, errores } = await aplicarPlan(existentes, plan);
  assert.deepEqual(errores, []);
  assert.equal(existentes[0].state, 'open');
  assert.deepEqual(pasos(llamadas), ['etiqueta', 'editar', 'comentar']);
  assert.equal(llamadas[2].issue_number, 7);
  assert.deepEqual(comentarios(llamadas), ['Vuelve a aparecer en el escaneo de hoy: se reabre.']);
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
