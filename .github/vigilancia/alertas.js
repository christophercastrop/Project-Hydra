'use strict';

// Conciliación de las alertas de vigilancia de vulnerabilidades con issues de GitHub.
//
// La usan los workflows de vigilancia (vigilancia-imagenes.yml). Cada capa de
// vigilancia entrega una lista de alertas { clave, titulo, cuerpo, critica } y esta
// conciliación deja en el repositorio exactamente una issue abierta por alerta (en las imágenes,
// una por imagen con la tabla de sus CVE: ver planificarImagenes):
//
//   - la identidad de una issue es un marcador HTML invisible en su cuerpo,
//     `<!-- vigilancia:<capa>:<clave> -->`, no su título (que cambia con las imágenes
//     afectadas); solo cuentan las issues con la etiqueta `Seguridad: alerta`, que un
//     usuario sin permiso de triaje no puede poner;
//   - si ya hay una abierta con ese marcador se actualiza (título y cuerpo) solo
//     cuando cambian; si solo hay cerradas, se reabre la más reciente; si no hay
//     ninguna, se crea, con un tope por ejecución para no inundar el repositorio;
//   - una issue abierta cuya alerta ya no aparece se cierra sola, PERO solo cuando el
//     escaneo ha sido completo: un escáner que no ha podido mirar una imagen no es un
//     «ya no está», y entonces no se cierra nada.
// Las issues por imagen (capa `imagen`) no tienen tope y deciden el cierre imagen a imagen
// (planificarImagenes); el tope y el cierre global son de las demás capas.
//
// El módulo no lee ficheros ni el entorno: recibe los datos ya leídos y el cliente
// de Octokit, así sus reglas se prueban con `node --test .github/vigilancia/*.test.js`.

const ETIQUETA = 'Seguridad: alerta';
const COLOR_ETIQUETA = 'b60205';
const DESCRIPCION_ETIQUETA =
  'Alerta automática de vigilancia de vulnerabilidades (la gestionan los workflows vigilancia-*)';
const ORDEN_SEVERIDAD = { CRITICAL: 4, HIGH: 3, MEDIUM: 2, LOW: 1, UNKNOWN: 0 };
const SEVERIDADES_ALERTA = new Set(['CRITICAL', 'HIGH']);

function validarCapa(capa) {
  if (!/^[a-z][a-z0-9-]*$/.test(String(capa))) {
    throw new Error(`Capa de vigilancia no válida: ${capa}`);
  }
  return capa;
}

function normalizarClave(clave) {
  const limpia = String(clave).trim();
  if (!/^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(limpia)) {
    throw new Error(`Clave de alerta no válida: ${clave}`);
  }
  return limpia;
}

// Identificadores de aviso de terceros (RHSA-2024:1234, GHSA-…) a clave de marcador: lo que
// no sea [A-Za-z0-9._-] pasa a «_». Un identificador raro no debe tumbar todas las alertas.
function claveSegura(id) {
  const clave = String(id == null ? '' : id)
    .trim()
    .replace(/[^A-Za-z0-9._-]/g, '_')
    .replace(/^[^A-Za-z0-9]+/, '');
  if (!clave) throw new Error(`Identificador de aviso vacío o ilegible: ${id}`);
  return clave.slice(0, 100);
}

function marcador(capa, clave) {
  return `<!-- vigilancia:${validarCapa(capa)}:${normalizarClave(clave)} -->`;
}

function claveDe(cuerpo, capa) {
  validarCapa(capa);
  const m = new RegExp(`<!-- vigilancia:${capa}:([A-Za-z0-9][A-Za-z0-9._-]*) -->`).exec(String(cuerpo || ''));
  return m ? m[1] : null;
}

// Texto de terceros (títulos de CVE, nombres de paquete) dentro de una tabla Markdown:
// sin HTML, sin barras que rompan la tabla, sin saltos de línea, sin menciones (@paquete
// notificaría a un usuario) y sin corchetes con los que armar un enlace Markdown. Se recorta
// antes de escapar para no partir una entidad.
function escaparCelda(texto, max = 160) {
  let s = String(texto == null ? '' : texto).replace(/[\r\n\t]+/g, ' ').trim();
  if (s.length > max) s = `${s.slice(0, max - 1)}…`;
  return s
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/\|/g, '&#124;')
    .replace(/@/g, '&#64;')
    .replace(/\[/g, '&#91;')
    .replace(/\]/g, '&#93;')
    .replace(/`/g, "'");
}

function urlSegura(url) {
  const s = String(url || '');
  return /^https:\/\/[^\s<>()"'`|]+$/.test(s) ? s : '';
}

function mayorSeveridad(a, b) {
  return (ORDEN_SEVERIDAD[b] || 0) > (ORDEN_SEVERIDAD[a] || 0) ? b : a;
}

// resultados: [{ imagen, informe }] con el JSON de `trivy image --format json` ya
// parseado. Devuelve un mapa id -> { id, severidad, titulo, url, afectados[] }.
// Un informe sin SchemaVersion no es un informe de Trivy (fichero vacío, error de
// red guardado como salida) y se rechaza en vez de leerse como «sin hallazgos».
function agruparTrivy(resultados) {
  const porCve = new Map();
  for (const { imagen, informe } of resultados) {
    if (!informe || typeof informe !== 'object' || !informe.SchemaVersion) {
      throw new Error(`El informe de ${imagen} no es un informe JSON de Trivy.`);
    }
    if (informe.Results != null && !Array.isArray(informe.Results)) {
      throw new Error(`El informe de ${imagen} tiene un Results que no es una lista.`);
    }
    for (const resultado of informe.Results || []) {
      for (const v of resultado.Vulnerabilities || []) {
        const severidad = String(v.Severity || 'UNKNOWN').toUpperCase();
        // Defensa en profundidad: el escaneo ya filtra por severidad y por corrección
        // disponible (--severity, --ignore-unfixed).
        if (!SEVERIDADES_ALERTA.has(severidad) || !v.FixedVersion) continue;
        const id = String(v.VulnerabilityID || '').trim();
        const clave = claveSegura(id);
        if (!porCve.has(clave)) {
          porCve.set(clave, { clave, id, severidad, titulo: v.Title || '', url: urlSegura(v.PrimaryURL), afectados: new Map() });
        }
        const cve = porCve.get(clave);
        cve.severidad = mayorSeveridad(cve.severidad, severidad);
        if (!cve.titulo && v.Title) cve.titulo = v.Title;
        if (!cve.url) cve.url = urlSegura(v.PrimaryURL);
        const k = `${imagen}|${v.PkgName}|${v.InstalledVersion}`;
        if (!cve.afectados.has(k)) {
          cve.afectados.set(k, {
            imagen,
            paquete: v.PkgName || '',
            instalada: v.InstalledVersion || '',
            corregida: v.FixedVersion || '',
            objetivo: resultado.Target || '',
          });
        }
      }
    }
  }
  for (const cve of porCve.values()) {
    cve.afectados = [...cve.afectados.values()].sort((a, b) =>
      `${a.imagen}|${a.paquete}|${a.instalada}`.localeCompare(`${b.imagen}|${b.paquete}|${b.instalada}`),
    );
  }
  return porCve;
}

// Orden de prioridad (decide qué se queda fuera si la tabla de una imagen no cabe): CRITICAL
// primero, después por identificador.
function ordenarCves(cves) {
  return [...cves].sort((a, b) =>
    a.severidad === b.severidad ? a.clave.localeCompare(b.clave) : (ORDEN_SEVERIDAD[b.severidad] || 0) - (ORDEN_SEVERIDAD[a.severidad] || 0),
  );
}

// objetivos: [{ nombre, estado }] con estado ok | fallo | ausente. El escaneo es completo
// solo si todos se han escaneado: un fallo o un artefacto ausente impiden cerrar issues.
function resumirObjetivos(objetivos) {
  const fallidos = objetivos.filter((o) => o.estado === 'fallo');
  const ausentes = objetivos.filter((o) => o.estado === 'ausente');
  const desconocidos = objetivos.filter((o) => !['ok', 'fallo', 'ausente'].includes(o.estado));
  return {
    fallidos: [...fallidos, ...desconocidos],
    ausentes,
    completo: objetivos.length > 0 && fallidos.length === 0 && ausentes.length === 0 && desconocidos.length === 0,
  };
}

// Una issue por IMAGEN (no por CVE: 212 issues abiertas el 2026-12-12 no se leían). GitHub
// rechaza cuerpos de más de 65 536 caracteres; se deja margen.
const MAX_CUERPO = 60000;
const MAX_PAQUETES = 5;
const CAPA_IMAGEN = 'imagen';

// Identidad estable de la imagen de un objetivo: sin la etiqueta de versión (subir de versión
// no cambia de issue) y, para la aplicación, un solo grupo aunque producción y staging lleven
// revisiones distintas.
function grupoDeImagen(nombre) {
  const n = String(nombre).replace(/\s*\([0-9a-f]{7}\)\s*$/, '').trim();
  if (n.startsWith('caemanager ')) return 'caemanager';
  return n.replace(/:[^:/]+$/, '');
}

// objetivos: [{ nombre, estado, informe }]. Devuelve un grupo por imagen, también los que no
// tienen ningún CVE (son los que permiten cerrar su issue). `completo` es por grupo: todos sus
// objetivos escaneados.
function agruparPorImagen(objetivos) {
  const grupos = new Map();
  for (const o of objetivos) {
    const grupo = grupoDeImagen(o.nombre);
    if (!grupos.has(grupo)) grupos.set(grupo, []);
    grupos.get(grupo).push(o);
  }
  return [...grupos].map(([grupo, miembros]) => {
    const escaneados = miembros.filter((o) => o.estado === 'ok');
    const porCve = agruparTrivy(escaneados.map((o) => ({ imagen: o.nombre, informe: o.informe })));
    return {
      clave: claveSegura(grupo),
      grupo,
      nombres: miembros.map((o) => o.nombre),
      escaneados: escaneados.map((o) => o.nombre),
      sinEscanear: miembros.filter((o) => o.estado !== 'ok').map((o) => o.nombre),
      completo: escaneados.length === miembros.length,
      cves: ordenarCves(porCve.values()),
    };
  });
}

// Claves ya anunciadas, con `:C` las CRITICAL (para avisar también de una subida a CRITICAL).
const MARCADOR_CVES = /<!-- vigilancia-cves: ([A-Za-z0-9._,:-]*) -->/;
const claveAnunciada = (cve) => (cve.severidad === 'CRITICAL' ? `${cve.clave}:C` : cve.clave);
const FILA_DE_CVE = /^\| \[?([^\]|]+?)\]?(?:\(https:[^)]*\))? \| (CRITICAL|HIGH) \| /;

const sinRevision = (nombre) => String(nombre).replace(/\s*\([0-9a-f]{7}\)\s*$/, '');

// Filas de la tabla que escribió este módulo en la issue abierta que hoy no se pueden dar por
// corregidas: las atribuidas («Dónde») a un objetivo que no se ha podido mirar. La fila queda
// atribuida solo a esos, así desaparece en cuanto se miren. Una fila sin «Dónde» (la tabla
// anterior era de un solo objetivo) se atribuye a todo lo no mirado.
function filasAnteriores(cuerpo, sinEscanear) {
  const pendientes = sinEscanear.map((n) => escaparCelda(sinRevision(n)));
  return String(cuerpo)
    .split(/\r?\n/)
    .flatMap((linea) => {
      const m = FILA_DE_CVE.exec(linea);
      if (!m) return [];
      const celdas = linea.slice(2, -2).split(' | ');
      const donde = celdas.length > 3 ? celdas[3].split(', ').filter((n) => pendientes.includes(sinRevision(n))) : pendientes;
      if (donde.length === 0) return [];
      celdas.splice(3, celdas.length, donde.join(', '));
      return [{ clave: claveSegura(m[1]), id: m[1], severidad: m[2], pendientes: donde, fila: `| ${celdas.join(' | ')} |` }];
    });
}

function filaDeCve(cve, conEntorno) {
  if (cve.fila) return cve.fila;
  const id = escaparCelda(cve.id, 100);
  const enlace = cve.url ? `[${id}](${cve.url})` : id;
  const paquetes = [...new Set(cve.afectados.map((a) => `${escaparCelda(a.paquete, 60)} ${escaparCelda(a.instalada, 40)} → ${escaparCelda(a.corregida, 60)}`))];
  const resto = paquetes.length - MAX_PAQUETES;
  const celdas = [enlace, cve.severidad, paquetes.slice(0, MAX_PAQUETES).join('; ') + (resto > 0 ? `; +${resto}` : '')];
  if (conEntorno) {
    // Más los objetivos no mirados hoy en los que la tabla anterior ya lo daba.
    const donde = cve.afectados.map((a) => escaparCelda(a.imagen));
    const antes = (cve.pendientes || []).filter((n) => !donde.some((d) => sinRevision(d) === sinRevision(n)));
    celdas.push([...new Set([...donde, ...antes])].join(', '));
  }
  return `| ${celdas.join(' | ')} |`;
}

// Cuerpo determinista (sin fechas): solo cambia cuando cambia lo afectado, así la issue no se
// reescribe cada día. Las CRITICAL van primero, así el recorte por tamaño nunca las deja fuera
// antes que a una HIGH.
function alertaDeImagen(grupo) {
  const conEntorno = grupo.nombres.length > 1;
  const nombre = grupo.grupo === 'caemanager' ? grupo.nombres.join(', ') : grupo.nombres[0];
  const criticas = grupo.cves.filter((c) => c.severidad === 'CRITICAL').length;
  const cabecera = [
    marcador(CAPA_IMAGEN, grupo.clave),
    `## ${escaparCelda(nombre, 250)}: ${grupo.cves.length} CVE con corrección disponible (${criticas} CRITICAL)`,
    '',
    'Escaneo diario de las imágenes desplegadas (`vigilancia-imagenes.yml`), con la base de CVE del día y sin reconstruir nada.',
    ...(grupo.completo
      ? []
      : ['', `> **Escaneo incompleto:** no se pudo mirar ${grupo.sinEscanear.map((n) => escaparCelda(n)).join(', ')}. Se conservan las filas anteriores; nada de lo listado se da por corregido.`]),
    '',
    `| CVE | Severidad | Paquete: instalada → corregida |${conEntorno ? ' Dónde |' : ''}`,
    `|---|---|---|${conEntorno ? '---|' : ''}`,
  ];
  const pie = [
    '',
    '### Qué hacer',
    '',
    '- Imagen de terceros (compose de producción, base del `Dockerfile`): subir el digest fijado a una versión que traiga la corrección (Dependabot de `docker` suele proponerlo).',
    '- Paquete instalado por el `Dockerfile` o dependencia NuGet en la imagen de la aplicación: reconstruir y desplegar, o subir la versión del paquete.',
    '- Si se acepta el riesgo (falso positivo, no aplicable), anotarlo en `.trivyignore` en dos líneas, `# motivo: <por qué>` y debajo `<CVE> exp:AAAA-MM-DD` (caducidad obligatoria, a 90 días como mucho; lo comprueba `.github/vigilancia/trivyignore.js`): la fila desaparece en el siguiente escaneo.',
    '',
    'Esta issue la mantiene el workflow: la tabla se reescribe cuando cambia lo afectado, un CVE nuevo se anuncia con un comentario y la issue se cierra sola cuando no queda ninguno. Cerrarla a mano no sirve: se reabre en el siguiente escaneo; el riesgo se acepta CVE a CVE en `.trivyignore`.',
  ];
  // Cada CVE gasta su fila y su entrada en el marcador de anunciados: así el cuerpo cabe
  // siempre, y lo que no cabe no queda apuntado como ya visto.
  let libre = MAX_CUERPO - [...cabecera, ...pie].join('\n').length - 300;
  const filas = [];
  const anunciadas = [];
  for (const cve of grupo.cves) {
    const fila = filaDeCve(cve, conEntorno);
    const clave = claveAnunciada(cve);
    const coste = fila.length + clave.length + 2;
    if (coste > libre) break;
    libre -= coste;
    filas.push(fila);
    anunciadas.push(clave);
  }
  cabecera.splice(1, 0, `<!-- vigilancia-cves: ${anunciadas.join(',')} -->`);
  const sobrantes = grupo.cves.length - filas.length;
  return {
    clave: grupo.clave,
    titulo: `[Vigilancia imágenes] ${String(nombre).replace(/[\r\n]+/g, ' ')}: ${grupo.cves.length} CVE (${criticas} CRITICAL)`.slice(0, 250),
    cuerpo: [...cabecera, ...filas, ...(sobrantes > 0 ? ['', `… y ${sobrantes} CVE más que no caben (la lista completa está en el registro del run).`] : []), ...pie].join('\n'),
    critica: criticas > 0,
    cves: grupo.cves.map((c) => ({ clave: c.clave, id: c.id, severidad: c.severidad })),
  };
}

// Plan de las issues por imagen, con la misma forma que planificar() para aplicar(). Se decide
// imagen a imagen: una imagen que no se ha podido mirar no cierra ni vacía su issue. Una issue
// cerrada a mano se reabre siempre (cerrar la de la imagen silenciaría también los CVE futuros).
function planificarImagenes({ existentes, grupos, completo }) {
  const porClave = new Map();
  for (const issue of existentes) {
    const clave = claveDe(issue.body, CAPA_IMAGEN);
    if (!clave) continue;
    if (!porClave.has(clave)) porClave.set(clave, []);
    porClave.get(clave).push(issue);
  }

  const plan = { crear: [], actualizar: [], reabrir: [], cerrar: [], duplicadas: [], aplazadas: [], conservadas: [], silenciadas: [] };
  for (const grupo of grupos) {
    const issues = porClave.get(grupo.clave) || [];
    const abiertas = issues.filter((i) => i.state === 'open').sort((a, b) => a.number - b.number);
    const cerradas = issues.filter((i) => i.state !== 'open').sort((a, b) => b.number - a.number);
    const [principal, ...sobrantes] = abiertas;
    for (const d of sobrantes) plan.duplicadas.push({ number: d.number, de: principal.number });
    let vista = grupo;
    if (principal && !grupo.completo && grupo.cves.length > 0) {
      // La clave de hoy se saca igual que la de una fila: del identificador ya escapado.
      const anteriores = new Map(filasAnteriores(principal.body, grupo.sinEscanear).map((c) => [c.clave, c]));
      const deHoy = grupo.cves.map((c) => {
        const clave = claveSegura(escaparCelda(c.id, 100));
        const anterior = anteriores.get(clave);
        anteriores.delete(clave);
        return anterior ? { ...c, pendientes: anterior.pendientes } : c;
      });
      vista = { ...grupo, cves: ordenarCves([...deHoy, ...anteriores.values()]) };
    }
    if (grupo.cves.length === 0) {
      if (!principal) continue;
      if (grupo.completo) plan.cerrar.push({ number: principal.number, clave: grupo.clave });
      else plan.conservadas.push({ number: principal.number, clave: grupo.clave });
      continue;
    }
    const alerta = alertaDeImagen(vista);
    if (principal) {
      if (principal.title === alerta.titulo && principal.body === alerta.cuerpo) continue;
      // Editar el cuerpo no notifica a nadie: un CVE nuevo en una issue ya abierta se comenta.
      const marca = MARCADOR_CVES.exec(principal.body);
      const antes = new Set(marca ? marca[1].split(',') : []);
      // Nuevo, o ya anunciado como HIGH y hoy CRITICAL.
      const nuevos = alerta.cves.filter((c) => !antes.has(`${c.clave}:C`) && (c.severidad === 'CRITICAL' || !antes.has(c.clave)));
      const comentario =
        nuevos.length === 0
          ? ''
          : `CVE nuevos o que han subido a CRITICAL desde la última actualización (${nuevos.length}): ${nuevos.map((c) => `${escaparCelda(c.id, 100)} (${c.severidad})`).join(', ').slice(0, MAX_CUERPO)}.`;
      plan.actualizar.push({ number: principal.number, alerta, comentario });
    } else if (cerradas.length > 0) {
      plan.reabrir.push({ number: cerradas[0].number, alerta });
    } else {
      plan.crear.push({ alerta });
    }
  }

  // Imágenes que ya no están en el inventario: solo se cierra con el escaneo completo.
  const vistas = new Set(grupos.map((g) => g.clave));
  for (const [clave, issues] of porClave) {
    if (vistas.has(clave)) continue;
    for (const issue of issues.filter((i) => i.state === 'open')) {
      if (completo) plan.cerrar.push({ number: issue.number, clave });
      else plan.conservadas.push({ number: issue.number, clave });
    }
  }
  return plan;
}
// Plan puro: qué crear, actualizar, reabrir y cerrar. `existentes` son issues con la
// etiqueta (abiertas y cerradas): { number, state, title, body }.
// reabrirCerradas=false (capa KEV): una alerta que es un suceso y no un estado no se
// reabre nunca; la cerrada tras el triaje se queda cerrada.
function planificar({ capa, existentes, alertas, completo, maxNuevas, reabrirCerradas = true }) {
  validarCapa(capa);
  const porClave = new Map();
  for (const issue of existentes) {
    const clave = claveDe(issue.body, capa);
    if (!clave) continue;
    if (!porClave.has(clave)) porClave.set(clave, []);
    porClave.get(clave).push(issue);
  }

  const plan = { crear: [], actualizar: [], reabrir: [], cerrar: [], duplicadas: [], aplazadas: [], conservadas: [], silenciadas: [] };
  const vistas = new Set();

  for (const alerta of alertas) {
    const clave = normalizarClave(alerta.clave);
    if (vistas.has(clave)) throw new Error(`Alerta repetida en la misma ejecución: ${clave}`);
    vistas.add(clave);
    const issues = porClave.get(clave) || [];
    const abiertas = issues.filter((i) => i.state === 'open').sort((a, b) => a.number - b.number);
    const cerradas = issues.filter((i) => i.state !== 'open').sort((a, b) => b.number - a.number);
    if (abiertas.length > 0) {
      const [principal, ...sobrantes] = abiertas;
      if (principal.title !== alerta.titulo || principal.body !== alerta.cuerpo) {
        plan.actualizar.push({ number: principal.number, alerta });
      }
      for (const d of sobrantes) plan.duplicadas.push({ number: d.number, de: principal.number });
    } else if (cerradas.length > 0) {
      // Cerrada a mano como «no planificada» (riesgo aceptado): no se reabre cada día.
      // Las que cierra el propio workflow van como «completada» y sí se reabren si vuelven.
      if (!reabrirCerradas || cerradas[0].state_reason === 'not_planned') plan.silenciadas.push({ number: cerradas[0].number, clave });
      else plan.reabrir.push({ number: cerradas[0].number, alerta });
    } else if (plan.crear.length < maxNuevas) {
      plan.crear.push({ alerta });
    } else {
      plan.aplazadas.push({ alerta });
    }
  }

  for (const [clave, issues] of porClave) {
    if (vistas.has(clave)) continue;
    for (const issue of issues.filter((i) => i.state === 'open')) {
      if (completo) plan.cerrar.push({ number: issue.number, clave });
      else plan.conservadas.push({ number: issue.number, clave });
    }
  }
  return plan;
}

async function asegurarEtiqueta({ github, owner, repo }) {
  try {
    await github.rest.issues.getLabel({ owner, repo, name: ETIQUETA });
  } catch (e) {
    if (e.status !== 404) throw e;
    await github.rest.issues.createLabel({ owner, repo, name: ETIQUETA, color: COLOR_ETIQUETA, description: DESCRIPCION_ETIQUETA });
  }
}

async function listarExistentes({ github, owner, repo }) {
  const issues = await github.paginate(github.rest.issues.listForRepo, {
    owner,
    repo,
    labels: ETIQUETA,
    state: 'all',
    per_page: 100,
  });
  return issues
    .filter((i) => !i.pull_request)
    .map((i) => ({ number: i.number, state: i.state, state_reason: i.state_reason || null, title: i.title, body: i.body || '' }));
}

// Aplica el plan. Un fallo en una issue no impide las demás; devuelve la lista de
// errores para que el workflow falle visible al final.
async function aplicar({ github, owner, repo, plan, motivoCierre, simular }) {
  const errores = [];
  const intentar = async (descripcion, accion) => {
    if (simular) return;
    try {
      await accion();
    } catch (e) {
      errores.push(`${descripcion}: ${e.status || 'sin estado'} ${e.message}`);
    }
  };
  const hayCambios = plan.crear.length + plan.reabrir.length + plan.actualizar.length > 0;
  if (hayCambios && !simular) {
    try {
      await asegurarEtiqueta({ github, owner, repo });
    } catch (e) {
      errores.push(`crear la etiqueta: ${e.status || 'sin estado'} ${e.message}`);
      return errores;
    }
  }
  for (const { alerta } of plan.crear) {
    await intentar(`crear ${alerta.clave}`, () =>
      github.rest.issues.create({ owner, repo, title: alerta.titulo, body: alerta.cuerpo, labels: [ETIQUETA] }),
    );
  }
  for (const { number, alerta, comentario } of plan.actualizar) {
    await intentar(`actualizar #${number}`, async () => {
      // El comentario va antes: si falla, el cuerpo no cambia y mañana se vuelve a anunciar.
      if (comentario) await github.rest.issues.createComment({ owner, repo, issue_number: number, body: comentario });
      await github.rest.issues.update({ owner, repo, issue_number: number, title: alerta.titulo, body: alerta.cuerpo });
    });
  }
  for (const { number, alerta } of plan.reabrir) {
    await intentar(`reabrir #${number}`, async () => {
      await github.rest.issues.update({ owner, repo, issue_number: number, state: 'open', title: alerta.titulo, body: alerta.cuerpo });
      await github.rest.issues.createComment({ owner, repo, issue_number: number, body: 'Vuelve a aparecer en el escaneo de hoy: se reabre.' });
    });
  }
  for (const { number } of plan.cerrar) {
    await intentar(`cerrar #${number}`, async () => {
      await github.rest.issues.createComment({ owner, repo, issue_number: number, body: motivoCierre });
      await github.rest.issues.update({ owner, repo, issue_number: number, state: 'closed', state_reason: 'completed' });
    });
  }
  for (const { number, de } of plan.duplicadas) {
    await intentar(`cerrar la duplicada #${number}`, async () => {
      await github.rest.issues.createComment({ owner, repo, issue_number: number, body: `Duplicada de #${de}, que sigue abierta con la misma alerta.` });
      // «completada», no «no planificada»: esta última la reserva planificar() para el riesgo
      // aceptado a mano, que no se reabre.
      await github.rest.issues.update({ owner, repo, issue_number: number, state: 'closed', state_reason: 'completed' });
    });
  }
  return errores;
}

module.exports = {
  ETIQUETA,
  DESCRIPCION_ETIQUETA,
  marcador,
  claveDe,
  escaparCelda,
  urlSegura,
  claveSegura,
  agruparTrivy,
  ordenarCves,
  resumirObjetivos,
  grupoDeImagen,
  agruparPorImagen,
  alertaDeImagen,
  planificar,
  planificarImagenes,
  listarExistentes,
  aplicar,
};
