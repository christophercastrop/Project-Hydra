'use strict';

// Conciliación de las alertas de vigilancia de vulnerabilidades con issues de GitHub.
//
// La usan los workflows de vigilancia (vigilancia-imagenes.yml). Cada capa de
// vigilancia entrega una lista de alertas { clave, titulo, cuerpo, critica } y esta
// conciliación deja en el repositorio exactamente una issue abierta por alerta (en las imágenes,
// una por imagen, y en la aplicación por imagen y entorno, con la tabla de sus CVE:
// ver planificarImagenes):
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
  if (!clave) throw new Error('Identificador de aviso vacío o ilegible.');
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
const LIMITE_GITHUB = 65536;
const MAX_CUERPO = 60000;
const MAX_PAQUETES = 5;
const CAPA_IMAGEN = 'imagen';

const sinRevision = (nombre) => String(nombre).replace(/\s*\([0-9a-f]{7}\)\s*$/, '').trim();
const ENTORNOS = ['producción', 'staging'];

// Issues a las que alimenta un objetivo, sin la etiqueta de versión ni la revisión (subir de
// versión no cambia de issue). La aplicación tiene una por ENTORNO; el objetivo
// «producción y staging» (mismo run) alimenta las dos.
function gruposDeImagen(nombre) {
  const n = sinRevision(nombre);
  if (n.startsWith('caemanager ')) {
    const entornos = ENTORNOS.filter((e) => n.includes(e)).map((e) => `caemanager ${e}`);
    if (entornos.length > 0) return entornos;
  }
  return [n.replace(/:[^:/]+$/, '')];
}

const claveDeGrupo = (grupo) => claveSegura(grupo.normalize('NFD').replace(/[\u0300-\u036f]/g, '').replace(/\s+/g, '-'));

// objetivos: [{ nombre, estado, informe }]. Devuelve un grupo por issue, también los que no
// tienen ningún CVE (son los que permiten cerrarla). `completo`: todos sus objetivos escaneados.
function agruparPorImagen(objetivos) {
  const grupos = new Map();
  for (const o of objetivos) {
    for (const grupo of gruposDeImagen(o.nombre)) {
      if (!grupos.has(grupo)) grupos.set(grupo, []);
      grupos.get(grupo).push(o);
    }
  }
  return [...grupos].map(([grupo, miembros]) => {
    const escaneados = miembros.filter((o) => o.estado === 'ok');
    const porCve = agruparTrivy(escaneados.map((o) => ({ imagen: o.nombre, informe: o.informe })));
    const revision = /\([0-9a-f]{7}\)\s*$/.exec(miembros[0].nombre);
    return {
      clave: claveDeGrupo(grupo),
      grupo,
      etiqueta: grupo.startsWith('caemanager ') ? `${grupo}${revision ? ` ${revision[0]}` : ''}` : miembros[0].nombre,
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
const FILAS_TABLA = /^\|.*\|(?:\r?\n|$)/gm;
const AVISO_RECORTE = /^… y (\d+) CVE más que no caben.*$/m;
const avisoRecorte = (n) => `… y ${n} CVE más que no caben (la lista completa está en el registro del run).`;

function vaciarHallazgos(cuerpo) {
  return cuerpo.replace(MARCADOR_CVES, '<!-- vigilancia-cves:  -->')
    .replace(FILAS_TABLA, '').replace(AVISO_RECORTE, '');
}

function leerAnunciadas(cuerpo) {
  const entradas = MARCADOR_CVES.exec(cuerpo)?.[1];
  return new Map(entradas ? entradas.split(',').map((s) => [s.replace(/:C$/, ''), s.endsWith(':C')]) : []);
}

function marcadorDeCves(grupo, anteriores) {
  // Un escaneo parcial no prueba ni la desaparición ni la bajada de severidad.
  const anunciadas = grupo.completo ? new Map() : new Map(anteriores);
  for (const { clave, severidad } of grupo.cves) {
    anunciadas.set(clave, severidad === 'CRITICAL' || anunciadas.get(clave) === true);
  }
  const claves = [...anunciadas].map(([clave, critica]) => critica ? `${clave}:C` : clave);
  return `<!-- vigilancia-cves: ${claves.sort().join(',')} -->`;
}

const sinComandos = (texto) => texto.replace(/:{2,}/g, (s) => '&#58;'.repeat(s.length));
const textoImagen = (texto, max) => sinComandos(escaparCelda(texto, max)).replace(/[\u2028\u2029]/g, ' ');

function filaDeCve(cve, conEntorno) {
  const id = textoImagen(cve.id, 100);
  const enlace = cve.url && !/@|::/.test(cve.url) ? `[${id}](${cve.url})` : id;
  const paquetes = [...new Set(cve.afectados.map((a) => `${textoImagen(a.paquete, 60)} ${textoImagen(a.instalada, 40)} → ${textoImagen(a.corregida, 60)}`))];
  const resto = paquetes.length - MAX_PAQUETES;
  const celdas = [enlace, cve.severidad, paquetes.slice(0, MAX_PAQUETES).join('; ') + (resto > 0 ? `; +${resto}` : '')];
  if (conEntorno) celdas.push([...new Set(cve.afectados.map((a) => textoImagen(a.imagen)))].join(', '));
  return `| ${celdas.join(' | ')} |`;
}

// Cuerpo determinista (sin fechas): solo cambia cuando cambia lo afectado, así la issue no se
// reescribe cada día. Las CRITICAL van primero, así el recorte por tamaño nunca las deja fuera
// antes que a una HIGH.
function alertaDeImagen(grupo, anteriores = new Map(), previa) {
  const conEntorno = grupo.nombres.length > 1;
  const nombre = textoImagen(grupo.etiqueta, 250).replace(/:$/, '&#58;');
  const marca = marcadorDeCves(grupo, anteriores);
  const criticas = grupo.cves.filter((c) => c.severidad === 'CRITICAL').length;
  const resumen = grupo.completo ? `${grupo.cves.length} CVE (${criticas} CRITICAL)` : 'escaneo incompleto';
  // En un parcial se copia la tabla como bloque, sin deducir de sus filas qué se anunció.
  const tablaAnterior = !grupo.completo && previa?.body.match(FILAS_TABLA);
  const marcas = [marcador(CAPA_IMAGEN, grupo.clave), marca];
  const cabecera = [
    ...marcas,
    `## ${nombre}: ${resumen}`,
    '',
    'Escaneo diario de las imágenes desplegadas (`vigilancia-imagenes.yml`), con la base de CVE del día y sin reconstruir nada.',
    ...(grupo.completo
      ? []
      : ['', `> **Escaneo incompleto:** no se pudo mirar ${grupo.sinEscanear.map((n) => textoImagen(n)).join(', ')}.`,
        tablaAnterior ? 'Se conserva la tabla anterior. Las novedades están en los comentarios.' : 'Las filas ausentes no implican correcciones.']),
    '',
  ];
  const pie = [
    '',
    '### Qué hacer',
    '',
    '- Imagen de terceros (compose de producción, base del `Dockerfile`): subir el digest fijado a una versión que traiga la corrección (Dependabot de `docker` suele proponerlo).',
    '- Paquete instalado por el `Dockerfile` o dependencia NuGet en la imagen de la aplicación: reconstruir y desplegar, o subir la versión del paquete.',
    '- Si se acepta el riesgo (falso positivo, no aplicable), anotarlo en `.trivyignore` en dos líneas, `# motivo: <por qué>` y debajo `<CVE> exp:AAAA-MM-DD` (caducidad obligatoria, a 90 días como mucho; lo comprueba `.github/vigilancia/trivyignore.js`): la fila desaparece en el siguiente escaneo.',
    '',
    'El workflow anuncia en comentarios los CVE nuevos y las subidas a CRITICAL. Solo un escaneo completo de la imagen puede retirar filas o cerrar la issue. Cerrarla a mano no sirve: se reabre en el siguiente escaneo; el riesgo se acepta CVE a CVE en `.trivyignore`.',
  ];
  // El marcador se reserva entero antes de asignar espacio a las filas.
  const filas = tablaAnterior ? tablaAnterior.map((fila) => sinComandos(fila.trimEnd()).replace(/@/g, '&#64;')) : [];
  if (tablaAnterior) {
    const recorte = previa.body.match(AVISO_RECORTE);
    if (recorte) filas.push('', avisoRecorte(recorte[1]));
  } else {
    cabecera.push(
      `| CVE | Severidad | Paquete: instalada → corregida |${conEntorno ? ' Dónde |' : ''}`,
      `|---|---|---|${conEntorno ? '---|' : ''}`,
    );
    let libre = MAX_CUERPO - [...cabecera, ...pie].join('\n').length - avisoRecorte(grupo.cves.length).length - 2;
    for (const cve of grupo.cves) {
      const fila = filaDeCve(cve, conEntorno);
      if (fila.length + 1 > libre) break;
      libre -= fila.length + 1;
      filas.push(fila);
    }
    const sobrantes = grupo.cves.length - filas.length;
    if (sobrantes > 0) filas.push('', avisoRecorte(sobrantes));
  }
  // El margen hasta el límite de GitHub permite ampliar el marcador sin retirar
  // filas en un parcial. Antes de perder datos se prescinde del pie explicativo.
  let cuerpo = [...cabecera, ...filas, ...pie].join('\n');
  if (cuerpo.length > MAX_CUERPO) cuerpo = [...cabecera, ...filas].join('\n');
  if (cuerpo.length > LIMITE_GITHUB) cuerpo = [...marcas, ...filas].join('\n');
  if (cuerpo.length > LIMITE_GITHUB && !tablaAnterior) cuerpo = marcas.join('\n');
  if (cuerpo.length > LIMITE_GITHUB) {
    throw new Error(`No cabe el marcador completo de CVE de ${grupo.clave} con la información que se debe conservar.`);
  }
  return {
    clave: grupo.clave,
    titulo: `[Vigilancia imágenes] ${nombre}: ${resumen}`.slice(0, 250),
    cuerpo,
    critica: criticas > 0,
    cves: grupo.cves.map((c) => ({ clave: c.clave, id: c.id, severidad: c.severidad })),
  };
}

function comentariosDeCves(nuevos) {
  const cabecera = `CVE nuevos o que han subido a CRITICAL desde la última actualización (${nuevos.length}): `;
  const comentarios = [];
  let lista = '';
  for (const cve of nuevos) {
    const entrada = `${textoImagen(cve.id, Infinity)} (${cve.severidad})`;
    if (cabecera.length + entrada.length + 1 > MAX_CUERPO) throw new Error('Un identificador de CVE no cabe en un comentario.');
    if (lista && cabecera.length + lista.length + 2 + entrada.length + 1 > MAX_CUERPO) {
      comentarios.push(`${cabecera}${lista}.`);
      lista = '';
    }
    lista += (lista ? ', ' : '') + entrada;
  }
  if (lista) comentarios.push(`${cabecera}${lista}.`);
  return comentarios;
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

  const plan = { crear: [], actualizar: [], reabrir: [], cerrar: [], duplicadas: [], aplazadas: [], conservadas: [], silenciadas: [], errores: [] };
  // También cuando desaparece el último CVE hay que olvidar lo anunciado. Una
  // issue cerrada a mano puede seguir teniendo un marcador de un escaneo anterior.
  function sinHallazgos(issues, clave, escaneoCompleto) {
    for (const issue of issues) {
      if (!escaneoCompleto) {
        if (issue.state === 'open') plan.conservadas.push({ number: issue.number, clave });
        continue;
      }
      const cuerpo = vaciarHallazgos(issue.body);
      if (issue.state === 'open') plan.cerrar.push({ number: issue.number, clave, cuerpo });
      else if (cuerpo !== issue.body) plan.actualizar.push({ number: issue.number, alerta: { titulo: issue.title, cuerpo } });
    }
  }
  for (const grupo of grupos) {
    const issues = porClave.get(grupo.clave) || [];
    const abiertas = issues.filter((i) => i.state === 'open').sort((a, b) => a.number - b.number);
    const cerradas = issues.filter((i) => i.state !== 'open').sort((a, b) => b.number - a.number);
    const principal = abiertas[0] || cerradas[0];
    const anteriores = leerAnunciadas(principal?.body);
    const nuevos = grupo.cves.filter((c) => !anteriores.has(c.clave) || (c.severidad === 'CRITICAL' && !anteriores.get(c.clave)));
    if (grupo.cves.length === 0) {
      sinHallazgos(issues, grupo.clave, grupo.completo);
      continue;
    }
    if (!grupo.completo && abiertas.length && !nuevos.length) {
      for (const i of abiertas) plan.conservadas.push({ number: i.number, clave: grupo.clave });
      continue;
    }
    let alerta, comentarios;
    try {
      alerta = alertaDeImagen(grupo, anteriores, principal);
      comentarios = comentariosDeCves(nuevos);
    } catch (e) {
      plan.errores.push(`planificar ${grupo.clave}: ${textoImagen(e.message, Infinity)}`);
      continue;
    }
    if (grupo.completo) {
      for (const d of abiertas.slice(1)) {
        plan.duplicadas.push({ number: d.number, de: principal.number, cuerpo: vaciarHallazgos(d.body) });
      }
    }
    if (!principal) plan.crear.push({ alerta, comentarios });
    else if (abiertas.length === 0) plan.reabrir.push({ number: principal.number, alerta, comentarios });
    else if (nuevos.length || principal.title !== alerta.titulo || principal.body !== alerta.cuerpo) {
      plan.actualizar.push({ number: principal.number, alerta, comentarios });
    }
  }

  // Imágenes que ya no están en el inventario: solo se cierra con el escaneo completo.
  const vistas = new Set(grupos.map((g) => g.clave));
  for (const [clave, issues] of porClave) {
    if (vistas.has(clave)) continue;
    sinHallazgos(issues, clave, completo);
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
  const errores = [...(plan.errores || [])];
  const intentar = async (descripcion, accion) => {
    if (simular) return;
    try {
      await accion();
      return true;
    } catch (e) {
      errores.push(`${descripcion}: ${e.status || 'sin estado'} ${e.message}`);
      return false;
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
  // Solo se confirma el marcador después del último comentario. Ante un fallo
  // puede repetirse un aviso, pero nunca se da por anunciado un CVE pendiente.
  async function publicar(number, alerta, comentarios = [], reabrir = false) {
    const destino = { owner, repo, issue_number: number };
    for (const body of comentarios) await github.rest.issues.createComment({ ...destino, body });
    await github.rest.issues.update({ ...destino, title: alerta.titulo, body: alerta.cuerpo, ...(reabrir ? { state: 'open' } : {}) });
  }
  for (const { alerta, comentarios } of plan.crear) {
    await intentar(`crear ${alerta.clave}`, async () => {
      // La identidad sí se guarda al crear, para que un reintento encuentre la issue.
      const body = comentarios ? alerta.cuerpo.replace(MARCADOR_CVES, '') : alerta.cuerpo;
      const creada = await github.rest.issues.create({ owner, repo, title: alerta.titulo, body, labels: [ETIQUETA] });
      if (comentarios) await publicar(creada.data.number, alerta, comentarios);
    });
  }
  const pendientes = new Set();
  for (const { number, alerta, comentarios } of plan.actualizar) {
    const publicada = await intentar(`actualizar #${number}`, () => publicar(number, alerta, comentarios));
    if (!publicada) pendientes.add(number);
  }
  for (const { number, alerta, comentarios } of plan.reabrir) {
    await intentar(`reabrir #${number}`, async () => {
      await publicar(number, alerta, comentarios, true);
      // Las demás capas mantienen su aviso de reapertura.
      if (!comentarios) await github.rest.issues.createComment({ owner, repo, issue_number: number, body: 'Vuelve a aparecer en el escaneo de hoy: se reabre.' });
    });
  }
  for (const { number, cuerpo } of plan.cerrar) {
    await intentar(`cerrar #${number}`, async () => {
      await github.rest.issues.createComment({ owner, repo, issue_number: number, body: motivoCierre });
      await github.rest.issues.update({ owner, repo, issue_number: number, state: 'closed', state_reason: 'completed', ...(cuerpo ? { body: cuerpo } : {}) });
    });
  }
  for (const { number, de, cuerpo } of plan.duplicadas) {
    // Si falló la principal, se conserva la duplicada hasta el reintento.
    if (cuerpo && pendientes.has(de)) continue;
    await intentar(`cerrar la duplicada #${number}`, async () => {
      await github.rest.issues.createComment({ owner, repo, issue_number: number, body: `Duplicada de #${de}, que sigue abierta con la misma alerta.` });
      // «completada», no «no planificada»: esta última la reserva planificar() para el riesgo
      // aceptado a mano, que no se reabre.
      await github.rest.issues.update({ owner, repo, issue_number: number, state: 'closed', state_reason: 'completed', ...(cuerpo ? { body: cuerpo } : {}) });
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
  gruposDeImagen,
  agruparPorImagen,
  alertaDeImagen,
  planificar,
  planificarImagenes,
  listarExistentes,
  aplicar,
};
