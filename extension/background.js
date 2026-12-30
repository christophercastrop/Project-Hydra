// Service worker (MV3) del MVP1 de integración con plataformas CAE externas.
// Ver Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 14 (repositorio de negocio) para el
// diseño completo. Este fichero es el único que guarda el token y habla con
// Hydra; el popup y el content script solo le mandan mensajes.
//
// Estado guardado:
//   chrome.storage.session: { hydraUrl, token, expiraEnUtc } -- se pierde al cerrar el navegador,
//                                                           igual de corto que la vigencia real (8h)
//                                                           que de todos modos impone el servidor.
//                                                           El destino vive con el token: storage.local
//                                                           lo puede escribir un content script, y
//                                                           storage.session no.
//   chrome.storage.session: { enviosPendientes, enviosConfirmados } -- «Lo he enviado» (E1): por
//                                                           pestaña, la acreditación puesta en el formulario
//                                                           y aún sin confirmar, y la última confirmada que
//                                                           se puede deshacer. Solo Ids, el tipo de documento
//                                                           y caducidades; nada del Trabajador ni el PDF.
//   chrome.storage.session: { tenantSeleccionado, seleccionRetirada, tenantPorPestana } -- el Tenant
//                                                           que la persona eligió, si TALVEG lo retiró, y el
//                                                           que usa cada pestaña desde su último listado.
//                                                           Es una solicitud: el servidor la resuelve en cada
//                                                           petición. Un envío en curso guarda el suyo, y un
//                                                           cambio de selección no lo desvía.
//
// Conexión automática (DEC A', 2026-09-10): a diferencia del supuesto original
// ("cada tenant vive en su propio dominio"), TALVEG sirve todos los tenants
// desde un único dominio fijo por entorno (ver Tenant.cs / TenantActual.cs —
// el tenant se resuelve por claim de sesión, nunca por Host). Eso permite
// declarar `host_permissions` y `externally_connectable` de forma ESTÁTICA
// para esos dos orígenes en manifest.json, en vez de pedir el permiso en
// caliente con `chrome.permissions.request` (que además exigía un gesto de
// usuario real y fallaba con "must be called during a user gesture" si se
// disparaba desde un mensaje reenviado). `ORIGENES_TALVEG_PERMITIDOS` de abajo
// debe coincidir exactamente con `externally_connectable.matches` del
// manifiesto — es una comprobación deliberadamente duplicada (defensa en
// profundidad: el manifiesto ya filtra quién puede llegar a
// `onMessageExternal`, pero no cuesta nada volver a comprobar el origen del
// remitente dentro del propio manejador, por si alguna vez diverge).
const ORIGENES_TALVEG_PERMITIDOS = ["https://app.talveg.es", "https://staging.talveg.es"];

async function obtenerConexion() {
  const { hydraUrl, token, expiraEnUtc } = await chrome.storage.session.get(["hydraUrl", "token", "expiraEnUtc"]);
  const conectado = Boolean(hydraUrl && token && expiraEnUtc && new Date(expiraEnUtc) > new Date());
  return { hydraUrl: hydraUrl ?? null, token: token ?? null, expiraEnUtc: expiraEnUtc ?? null, conectado };
}

// Lo único que sale por mensajería: el content script corre dentro de un portal ajeno,
// y lo que pueda pedir él lo puede pedir quien comprometa esa página. El token no sale
// de este fichero más que en la cabecera hacia TALVEG.
async function estadoDeConexion() {
  const { hydraUrl, expiraEnUtc, conectado } = await obtenerConexion();
  return { hydraUrl, expiraEnUtc, conectado };
}

function normalizarOrigen(url) {
  try {
    return new URL(url).origin;
  } catch {
    return null;
  }
}

// El content script de cada portal necesita saber si hay conexión ANTES de que
// el Gestor CAE pinche un campo de archivo: la decisión de interceptar ese clic
// tiene que ser síncrona (preventDefault no espera a nadie), así que no puede
// preguntarlo en ese momento. Sin este aviso, quien se conecta con una pestaña
// del portal ya abierta tendría que recargarla para que la extensión hiciera
// algo, sin ninguna pista de por qué.
//
// Los fallos se ignoran uno a uno a propósito: la mayoría de las pestañas no
// tienen este content script —no son portales CAE— y ahí `sendMessage` rechaza
// siempre. No es un error, es la respuesta normal.
// El aviso lleva la caducidad para que cada pestaña pueda apagarse sola cuando
// llegue la hora. El vencimiento de un token no produce ningún evento por su
// cuenta: si nadie hace una petición, nadie se entera de que pasó.
// `enviosBorrados` solo va en el «Desconectar» del popup: la página quita entonces
// su barra «Lo he enviado», que ya no tiene nada guardado detrás.
async function avisarDeLaConexion(conectado, expiraEnUtc = null, enviosBorrados = false) {
  let pestanas;
  try {
    pestanas = await chrome.tabs.query({});
  } catch {
    return;
  }

  for (const pestana of pestanas) {
    if (!pestana.id) continue;
    chrome.tabs
      .sendMessage(pestana.id, { accion: "conexionCambiada", conectado, expiraEnUtc, enviosBorrados })
      .catch(() => {});
  }
}

async function conectar(hydraUrl, token, expiraEnUtc) {
  const origen = normalizarOrigen(hydraUrl);
  // El token se manda a este origen en cada petición: ni un código pegado ni un
  // mensaje deciden a dónde va.
  if (!ORIGENES_TALVEG_PERMITIDOS.includes(origen)) return { ok: false, error: "La URL de TALVEG no es válida." };

  // Sin chrome.permissions.request: host_permissions ya cubre de forma
  // estática los dos orígenes de TALVEG (ver cabecera del fichero) — no hace
  // falta pedir nada en caliente, y por tanto tampoco depende de que esta
  // llamada conserve un gesto de usuario real a través de la mensajería.
  await chrome.storage.session.set({ hydraUrl: origen, token, expiraEnUtc });
  await avisarDeLaConexion(true, expiraEnUtc);
  return { ok: true };
}

// Solo el «Desconectar» que pide la persona (popup) borra los envíos sin
// confirmar: quien se desconecta a propósito no quiere que se le ofrezcan a
// quien conecte después. La desconexión automática (401, redirección al login o
// caducidad de las 8 h) los conserva, para que «Lo he enviado» se pueda
// reintentar al volver a conectar; caducan solos a los 30 min, y el servidor
// vuelve a comprobar la cartera de quien confirme.
async function desconectar({ borrarEnvios = false } = {}) {
  ultimaEleccion++;
  const claves = ["hydraUrl", "token", "expiraEnUtc", CLAVE_TENANT_SELECCIONADO, CLAVE_SELECCION_RETIRADA, CLAVE_TENANT_POR_PESTANA];
  if (borrarEnvios) {
    claves.push(CLAVE_ENVIOS_PENDIENTES, CLAVE_ENVIOS_CONFIRMADOS, CLAVE_ENVIOS_RESUELTOS);
    conexionesBorradas++; // lo que aún esté en vuelo ya no escribe nada.
  }
  // En la cola: una escritura a medias no devuelve lo que aquí se borra.
  await enSerie(() => chrome.storage.session.remove(claves));
  await avisarDeLaConexion(false, null, borrarEnvios);
  return { ok: true };
}

// Salida cuando el enlace automático no está disponible: ni el entorno tiene
// configurado `Extension:IdChromeStore`, ni Chrome expone `chrome.runtime` a
// la página (origen no declarado en `externally_connectable`). Sin esto, el
// gestor se queda mirando un popup que dice "se conecta sola" mientras no se
// conecta, sin ningún sitio donde pegar nada — que es exactamente lo que pasó.
//
// El código lleva los TRES datos porque `obtenerConexion` considera "no
// conectado" todo lo que no traiga caducidad: un token pegado a secas no
// serviría. Formato: base64 de {u, t, e} — contrato con
// CodigoConexionExtension.cs del lado de Hydra, NO es cifrado ni ofuscación.
function leerCodigoConexion(codigo) {
  if (typeof codigo !== "string" || !codigo.trim()) return null;

  let carga;
  try {
    carga = JSON.parse(atob(codigo.trim()));
  } catch {
    return null;
  }

  const { u: hydraUrl, t: token, e: expiraEnUtc } = carga ?? {};
  if (typeof hydraUrl !== "string" || typeof token !== "string" || typeof expiraEnUtc !== "string") return null;
  if (Number.isNaN(Date.parse(expiraEnUtc))) return null;

  return { hydraUrl, token, expiraEnUtc };
}

async function conectarManual({ codigo }) {
  const carga = leerCodigoConexion(codigo);
  if (!carga) return { ok: false, error: "Ese código no es válido. Cópialo entero desde TALVEG." };

  if (new Date(carga.expiraEnUtc) <= new Date())
    return { ok: false, error: "Ese código ya caducó. Genera otro en TALVEG." };

  const conexion = await conectar(carga.hydraUrl, carga.token, carga.expiraEnUtc);
  if (!conexion.ok) return conexion;

  // Se comprueba contra Hydra ANTES de dar la conexión por buena: guardar el
  // token y decir "conectado" sin haberlo usado convierte un código erróneo en
  // un fallo más tarde, en otra pantalla, sin relación aparente con lo que se
  // acaba de pegar.
  const prueba = await listarPendientes();
  if (!prueba.ok) {
    await desconectar();
    return { ok: false, error: prueba.error };
  }

  return { ok: true };
}

async function peticionAutenticada(ruta, opciones = {}, tenantId = null) {
  const { hydraUrl, token, conectado } = await obtenerConexion();
  if (!conectado) {
    // No basta con devolver el error: si había algo guardado y lo que pasa es
    // que caducó, hay que limpiarlo y avisar a las pestañas. Sin esto, una
    // pestaña del portal abierta desde antes se queda creyendo que hay conexión
    // y sigue interceptando cada clic en un campo de archivo para abrir un
    // panel que ya no puede listar nada.
    await desconectar();
    return { ok: false, error: "No hay una conexión activa con TALVEG. Vuelve a conectar." };
  }

  let respuesta;
  try {
    respuesta = await fetch(`${hydraUrl}${ruta}`, {
      ...opciones,
      credentials: "omit",
      // "manual": estos endpoints están protegidos con una política que
      // combina el esquema de extensión con el de cookie de Identity
      // (Policies.SesionOExtension). Un servidor actual contesta 401 a un token
      // inválido, pero uno anterior deja ganar al reto de la cookie: una
      // redirección 302 a la pantalla de login, no un 401 limpio (comprobado
      // contra el servidor real, no supuesto). Con el "follow" por defecto, fetch sigue esa redirección
      // sola, entrega la página de login con status 200, y el .json() de más
      // abajo lanzaría una excepción sin control al intentar parsear HTML.
      // "manual" deja la redirección sin seguir para poder tratarla aquí como
      // lo que es: sesión/token inválidos, igual que un 401 de verdad.
      redirect: "manual",
      headers: {
        ...(opciones.headers ?? {}),
        ...(tenantId ? { [CABECERA_TENANT]: tenantId } : {}),
        Authorization: `Extension ${token}`,
      },
    });
  } catch (error) {
    return { ok: false, error: `No pudimos contactar con TALVEG (${error.message}).` };
  }

  if (respuesta.status === 401 || respuesta.type === "opaqueredirect") {
    // Mismo criterio que el servidor (ExtensionAuthenticationHandler): un
    // token caducado o revocado no distingue el motivo. Se limpia aquí para
    // que el popup vuelva a pedir conexión en vez de seguir fallando en bucle.
    await desconectar();
    return { ok: false, error: "Tu conexión con TALVEG caducó. Vuelve a conectar." };
  }

  // TALVEG ya no autoriza este Tenant a este usuario. No se reintenta contra otro:
  // lo que estuviera en curso se para y la persona elige en el popup.
  if (tenantId && respuesta.status === 403 && (await esSeleccionRetirada(respuesta))) {
    await retirarSeleccion(tenantId);
    return { ok: false, seleccionRetirada: true, error: AVISO_SELECCION_RETIRADA };
  }

  // Quien pidió un Tenant solo acepta lo que TALVEG confirme de ese Tenant. Un binario
  // que ignore la solicitud contestaría con datos del Tenant de origen, y aquí nada los
  // distinguiría de los pedidos. No se desconecta ni se retira la selección: la
  // selección sigue siendo válida y un relevo se pasa solo.
  if (tenantId && puedeTraerDatosDeUnTenant(respuesta) && !tenantConfirmado(respuesta, tenantId))
    return { ok: false, tenantSinConfirmar: true, error: AVISO_TENANT_SIN_CONFIRMAR };

  return { ok: true, respuesta };
}

// --- Tenant de cada flujo ----------------------------------------------------

const CABECERA_TENANT = "X-Tenant-Beneficiario";
const TITULO_SELECCION_NO_AUTORIZADA = "Extension.SeleccionNoAutorizada";
const CLAVE_TENANT_SELECCIONADO = "tenantSeleccionado";
const CLAVE_SELECCION_RETIRADA = "seleccionRetirada";
const CLAVE_TENANT_POR_PESTANA = "tenantPorPestana";
const AVISO_SELECCION_RETIRADA = "Esa empresa ya no está autorizada para tu usuario. Elige otra en la extensión.";
const CABECERA_TENANT_EFECTIVO = "X-Tenant-Efectivo";
const AVISO_TENANT_SIN_CONFIRMAR = "TALVEG no ha confirmado la empresa gestionada, así que no se muestra ni se pone nada. Inténtalo de nuevo en unos minutos.";
const AVISO_DESHACER_SIN_CONFIRMAR = "TALVEG no ha confirmado la empresa gestionada. Corrígelo desde Centro 360.";

// La confirmación sale del servidor (ContextoExtensionMiddleware). Otro Tenant vale tan
// poco como ninguno: ni el de origen sustituye al Tenant beneficiario pedido, ni al revés.
function tenantConfirmado(respuesta, tenantId) {
  const efectivo = respuesta.headers?.get?.(CABECERA_TENANT_EFECTIVO);
  return typeof efectivo === "string" && efectivo.trim().toLowerCase() === tenantId.toLowerCase();
}

// Un 429 lo da el limitador antes de resolver ningún Tenant y un 5xx es un fallo del
// servidor: ninguno lleva datos de negocio de un Tenant ni, por tanto, confirmación, y
// quien llama ya los trata como fallo con su propio mensaje.
function puedeTraerDatosDeUnTenant(respuesta) {
  return respuesta.status !== 429 && respuesta.status < 500;
}

async function esSeleccionRetirada(respuesta) {
  try {
    return (await respuesta.clone().json())?.title === TITULO_SELECCION_NO_AUTORIZADA;
  } catch {
    return false;
  }
}

// La pestaña que iba por ese Tenant deja de recordarlo. La selección de la persona
// solo cae si era esa: si ya había elegido otra, no hay nada que avisar.
async function retirarSeleccion(tenantId) {
  await enSerie(async () => {
    const mapa = await leerPorPestana(CLAVE_TENANT_POR_PESTANA);
    await guardarPorPestana(CLAVE_TENANT_POR_PESTANA,
      Object.fromEntries(Object.entries(mapa).filter(([, valor]) => valor !== tenantId)));
  });
  const datos = await chrome.storage.session.get(CLAVE_TENANT_SELECCIONADO);
  if (datos?.[CLAVE_TENANT_SELECCIONADO] !== tenantId) return;
  await chrome.storage.session.remove(CLAVE_TENANT_SELECCIONADO);
  await chrome.storage.session.set({ [CLAVE_SELECCION_RETIRADA]: true });
}

// Sin cabecera: el servidor no resuelve aquí ningún Tenant beneficiario, y por eso
// esta lista sigue funcionando después de que retire una selección. Un servidor
// anterior a este endpoint responde 404 y se sigue sin selección, en el Tenant de origen.
async function pedirTenants() {
  const resultado = await peticionAutenticada("/extension/tenants-beneficiarios");
  if (!resultado.ok) return resultado;
  if (resultado.respuesta.status === 404) return { ok: true, tenants: [], porDefecto: null };
  if (!resultado.respuesta.ok)
    return { ok: false, error: `TALVEG respondió ${resultado.respuesta.status}.` };

  try {
    const datos = await resultado.respuesta.json();
    return { ok: true, tenants: Array.isArray(datos?.tenants) ? datos.tenants : [], porDefecto: datos?.porDefecto ?? null };
  } catch {
    return { ok: false, error: "TALVEG respondió algo que no entendemos." };
  }
}

// El Tenant vigente para un flujo nuevo. Tras una retirada no se escoge otro por la
// persona: hasta que elija, no se lista ni se sube nada.
async function resolverSeleccion() {
  const generacion = conexionesBorradas;
  const datos = await chrome.storage.session.get([CLAVE_TENANT_SELECCIONADO, CLAVE_SELECCION_RETIRADA]);
  if (datos?.[CLAVE_SELECCION_RETIRADA])
    return { ok: false, seleccionRetirada: true, error: AVISO_SELECCION_RETIRADA };
  if (datos?.[CLAVE_TENANT_SELECCIONADO]) return { ok: true, tenantId: datos[CLAVE_TENANT_SELECCIONADO] };

  const lista = await pedirTenants();
  if (!lista.ok) return lista;
  // Mientras llegaba la lista, el popup pudo guardar una elección. La carga inicial solo rellena un hueco.
  return enSerie(async () => {
    if (generacion !== conexionesBorradas) return { ok: false, error: "La conexión ha cambiado." };
    const ahora = await chrome.storage.session.get([CLAVE_TENANT_SELECCIONADO, CLAVE_SELECCION_RETIRADA]);
    if (ahora[CLAVE_SELECCION_RETIRADA])
      return { ok: false, seleccionRetirada: true, error: AVISO_SELECCION_RETIRADA };
    if (ahora[CLAVE_TENANT_SELECCIONADO]) return { ok: true, tenantId: ahora[CLAVE_TENANT_SELECCIONADO] };
    const tenantId = lista.porDefecto ?? lista.tenants.find((t) => t.esOrigen)?.tenantId ?? null;
    if (tenantId) await chrome.storage.session.set({ [CLAVE_TENANT_SELECCIONADO]: tenantId });
    return { ok: true, tenantId };
  });
}

// Lo que se ofrece en el popup, con lo elegido y el aviso si TALVEG lo retiró.
async function obtenerTenants() {
  const lista = await pedirTenants();
  if (!lista.ok) return lista;
  const datos = await chrome.storage.session.get([CLAVE_TENANT_SELECCIONADO, CLAVE_SELECCION_RETIRADA]);
  const avisoRetirada = Boolean(datos?.[CLAVE_SELECCION_RETIRADA]);
  const seleccion = avisoRetirada ? { ok: true, tenantId: null } : await resolverSeleccion();
  if (!seleccion.ok) return seleccion;
  return { ok: true, tenants: lista.tenants, seleccionado: seleccion.tenantId, avisoRetirada };
}

// Solo el popup. Cambia lo que usen los flujos nuevos; los envíos en curso guardan el suyo.
let ultimaEleccion = 0;
async function elegirTenant(tenantId) {
  const turno = ++ultimaEleccion;
  const lista = await pedirTenants();
  if (!lista.ok) return lista;
  if (!lista.tenants.some((t) => t.tenantId === tenantId))
    return { ok: false, error: AVISO_SELECCION_RETIRADA };
  return enSerie(async () => {
    if (turno !== ultimaEleccion) return { ok: false, error: "La selección ha cambiado." };
    await chrome.storage.session.remove(CLAVE_SELECCION_RETIRADA);
    await chrome.storage.session.set({ [CLAVE_TENANT_SELECCIONADO]: tenantId });
    return { ok: true };
  });
}

function fijarTenantDePestana(idPestana, tenantId) {
  return enSerie(async () => {
    const mapa = await leerPorPestana(CLAVE_TENANT_POR_PESTANA);
    if (tenantId) mapa[String(idPestana)] = tenantId;
    else delete mapa[String(idPestana)];
    await guardarPorPestana(CLAVE_TENANT_POR_PESTANA, mapa);
  });
}

// El panel de una pestaña muestra lo que se listó para ella; lo que pida después
// va al mismo Tenant, aunque entretanto se haya cambiado la selección en el popup.
async function tenantDeLaPestana(idPestana) {
  const mapa = await leerPorPestana(CLAVE_TENANT_POR_PESTANA);
  const tenantId = mapa[String(idPestana)];
  return tenantId ? { ok: true, tenantId } : resolverSeleccion();
}

async function listarPendientesDelFlujo(idPestana) {
  const seleccion = await resolverSeleccion();
  if (!seleccion.ok) return seleccion;
  if (idPestana) await fijarTenantDePestana(idPestana, seleccion.tenantId);
  return listarPendientes(seleccion.tenantId);
}

async function listarPendientes(tenantId) {
  const resultado = await peticionAutenticada("/extension/acreditaciones-pendientes", {}, tenantId);
  if (!resultado.ok) return resultado;

  if (!resultado.respuesta.ok)
    return { ok: false, error: `TALVEG respondió ${resultado.respuesta.status}.` };

  return { ok: true, proveedores: await resultado.respuesta.json() };
}

function arrayBufferABase64(buffer) {
  let binario = "";
  const bytes = new Uint8Array(buffer);
  for (let i = 0; i < bytes.byteLength; i++) binario += String.fromCharCode(bytes[i]);
  return btoa(binario);
}

// ¿Es `host` el dominio del Proveedor o uno de sus subdominios? Misma regla que
// content.js (hostCoincide) y que el servidor (CoincideHost): exacto o por sufijo
// con punto delimitador.
function hostCoincide(host, dominio) {
  if (typeof host !== "string" || typeof dominio !== "string") return false;
  const h = host.trim().toLowerCase();
  const d = dominio.trim().toLowerCase();
  if (!h || !d) return false;
  return h === d || h.endsWith("." + d);
}

// La longitud del dominio más largo de la lista que casa con el host; 0 si ninguno.
function largoDelDominioQueCasa(host, dominios) {
  let largo = 0;
  for (const dominio of dominios ?? [])
    if (hostCoincide(host, dominio)) largo = Math.max(largo, dominio.trim().length);
  return largo;
}

// ¿Es este el portal del Proveedor? Misma regla que content.js (resolverPortal):
// gana el Proveedor cuyo dominio casa con más caracteres; si empatan con otro,
// `empate` trae a todos los empatados y no se elige a ciegas.
function resolverPortal(proveedor, host) {
  const largoPropio = largoDelDominioQueCasa(host, proveedor.dominios);
  if (largoPropio === 0) return { esDeEstePortal: false, empate: [] };

  const empatados = [];
  for (const otro of proveedor.proveedoresSolapados ?? []) {
    const largoAjeno = largoDelDominioQueCasa(host, otro.dominios);
    if (largoAjeno > largoPropio) return { esDeEstePortal: false, empate: [] };
    if (largoAjeno === largoPropio) empatados.push({ id: otro.proveedorPlataformaCaeId, nombre: otro.nombre });
  }

  return {
    esDeEstePortal: true,
    empate: empatados.length === 0
      ? []
      : [{ id: proveedor.proveedorPlataformaCaeId, nombre: proveedor.proveedorNombre }, ...empatados],
  };
}
// El host de la pestaña donde va el documento. Desde el panel, la URL la da el
// remitente del mensaje (la propia pestaña); el popup no tiene pestaña propia, así
// que se pregunta por la pestaña elegida. Sin host legible devuelve null y no se
// sube nada.
async function hostDeLaPestana(idPestana, urlDelRemitente) {
  let url = urlDelRemitente;
  if (!url) {
    try {
      url = (await chrome.tabs.get(idPestana))?.url;
    } catch {
      return null;
    }
  }
  return hostDeUnaUrl(url);
}

function hostDeUnaUrl(url) {
  try {
    return new URL(url).hostname || null;
  } catch {
    return null;
  }
}

// El archivo de UNA Acreditación pendiente, en dos pasos: el servidor comprueba
// cartera, estado, kill switch y portal antes de emitir un ticket de un minuto, y
// vuelve a comprobarlos al servir el contenido. Las comprobaciones de subirDocumento
// son para explicar el motivo a la persona, no la autoridad.
async function recogerArchivo(acreditacionId, dominioPortal, tenantId, documentoId, idPestana, campoId, nombreArchivo) {
  const entrega = await peticionAutenticada(`/extension/acreditaciones/${acreditacionId}/entrega`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ dominioPortal, admiteConfirmaciones: true }),
  }, tenantId);
  if (!entrega.ok) return entrega;
  if (!entrega.respuesta.ok) return falloDeEntrega(entrega.respuesta);

  const { ticket, documentoId: autorizado, caducadaEl, compruebaFirmas, avisoFirma, referenciaFirma } = await entrega.respuesta.json();
  if (compruebaFirmas !== true)
    return { ok: false, error: "El servidor todavía no comprueba las firmas. Vuelve a intentarlo cuando se haya actualizado." };
  if (!autorizado || autorizado !== documentoId)
    return { ok: false, error: "El documento ha cambiado. Actualiza la lista." };

  const headers = { "X-Ticket-Entrega": ticket };
  if (caducadaEl) {
    const respuesta = await chrome.tabs.sendMessage(idPestana, {
      accion: "confirmarCaducidad", campoId, hostEsperado: dominioPortal, caducadaEl, nombreArchivo,
    }).catch(() => null);
    if (respuesta?.confirmada !== true)
      return { ok: false, error: "No se ha colocado la copia caducada." };
    headers["X-Confirmar-Caducidad"] = caducadaEl;
  }
  if (avisoFirma) {
    const respuesta = await chrome.tabs.sendMessage(idPestana, {
      accion: "confirmarFirma", campoId, hostEsperado: dominioPortal, avisoFirma, nombreArchivo,
    }).catch(() => null);
    if (!respuesta || !referenciaFirma)
      return { ok: false, error: "Recarga el portal con la extensión actualizada para revisar la firma." };
    if (respuesta.confirmada !== true)
      return { ok: false, error: "No se ha colocado la copia sin confirmar las firmas." };
    headers["X-Confirmar-Firmas"] = referenciaFirma;
  }
  const archivo = await peticionAutenticada(`/extension/acreditaciones/${acreditacionId}/archivo`, {
    cache: "no-store",
    headers,
  }, tenantId);
  if (!archivo.ok) return archivo;
  if (!archivo.respuesta.ok) return falloDeEntrega(archivo.respuesta);

  return { ok: true, base64: arrayBufferABase64(await archivo.respuesta.arrayBuffer()) };
}

async function falloDeEntrega(respuesta) {
  if (respuesta.status === 429)
    return { ok: false, error: "Has pedido muchos documentos seguidos. Espera un minuto e inténtalo de nuevo." };
  const detalle = await leerDetalleDelProblema(respuesta);
  return { ok: false, error: detalle ?? `No pudimos recoger el PDF de TALVEG (${respuesta.status}).` };
}

// Ritmo humano (MVP2 § 14.5): esta función recoge UN documento e inyecta
// UN archivo por invocación — nunca un bucle sobre varios. Hay DOS formas de
// llamarla, y las dos nacen del clic real del Gestor CAE sobre un documento
// concreto: el botón "Subir" del popup (ver el comentario gemelo en popup.js,
// renderizarDocumento) y el botón "Poner aquí" del panel que content.js abre
// cuando se pulsa un campo de archivo del portal (construirFila). Lo que
// comparten no es dónde está el botón, sino cuántas veces se puede pulsar: una
// por documento. No añadas aquí ningún camino que la invoque más de una vez
// por gesto de usuario (un "subir todos", un reintento automático en bucle...):
// es la base del argumento "lo hace el gestor, no un bot" frente a las
// plataformas externas.
async function subirDocumento({ documentoId, acreditacionId, nombreArchivo, proveedorElegidoId, campoId }, pestanaQueLoPidio, urlDelRemitente) {
  const generacion = conexionesBorradas;
  const desconectado = { ok: false, error: "Se ha cerrado la conexión con TALVEG." };
  // El Tenant del flujo se fija aquí y no se vuelve a mirar: relectura, ticket,
  // archivo y confirmación van al mismo, cambie lo que cambie el popup mientras tanto.
  const flujo = pestanaQueLoPidio ? await tenantDeLaPestana(pestanaQueLoPidio) : await resolverSeleccion();
  if (!flujo.ok) return flujo;
  const tenantDelFlujo = flujo.tenantId;

  // El host de la pestaña se lee antes de pedir nada: sin él no hay forma de saber
  // de qué portal se trata y el servidor no entregaría el archivo.
  const idPestanaDestino =
    pestanaQueLoPidio ?? (await chrome.tabs.query({ active: true, currentWindow: true }))[0]?.id;
  if (!idPestanaDestino) return { ok: false, error: "No hay ninguna pestaña activa donde inyectar el archivo." };
  const dominioPortal = await hostDeLaPestana(idPestanaDestino, urlDelRemitente);
  if (!dominioPortal)
    return { ok: false, error: "No pudimos saber en qué portal está esta pestaña, así que no se pone el documento." };

  // Cuando la petición nace del panel del content script, el archivo va a ESA
  // pestaña, no a la que esté activa cuando termine la descarga. El PDF tarda,
  // y en ese rato el Gestor CAE puede cambiar de pestaña: con la pestaña activa
  // el documento acabaría en otro portal que también tuviera un campo elegido,
  // la respuesta sería `ok` y la confirmación «Lo he enviado» se pediría ahí. El
  // mismo error que este incremento vino a cerrar, un nivel más arriba.
  // El popup no tiene pestaña propia (`remitente.tab` es undefined), así que
  // para él sigue valiendo la activa: es la que el Gestor está mirando mientras
  // el popup está abierto.
  // (La pestaña y su host se fijaron arriba, antes de recoger el archivo.)
  const idPestana = idPestanaDestino;

  // El panel ya fijó su campo al pulsar «Poner aquí». Desde el popup se
  // reserva el que está seleccionado antes de releer la lista y pedir el PDF.
  if (!campoId) {
    campoId = crypto.randomUUID();
    try {
      const reserva = await chrome.tabs.sendMessage(idPestana, { accion: "fijarCampo", campoId });
      if (!reserva?.ok) return { ok: false, error: reserva?.error ?? "Selecciona un campo de archivo en el portal." };
    } catch {
      return { ok: false, error: "No pudimos seleccionar el campo de archivo en el portal." };
    }
  }

  // La lista que vio la persona pudo quedar obsoleta: se relee antes de pedir el
  // archivo, para no sacarlo de TALVEG si no va a entrar en este formulario.
  const pendientes = await listarPendientes(tenantDelFlujo);
  if (!pendientes.ok) return pendientes;
  const proveedores = Array.isArray(pendientes.proveedores) ? pendientes.proveedores : [];
  const esElPedido = (documento) =>
    documento.acreditacionId === acreditacionId && documento.documentoId === documentoId;
  const dueno = proveedores.find((proveedor) => (proveedor.clientes ?? []).some((cliente) =>
    (cliente.documentos ?? []).some(esElPedido)));
  // La versión con la que se pone el documento: «Lo he enviado» la devuelve y TALVEG no anota si la acreditación cambió.
  const releido = (dueno?.clientes ?? []).flatMap((cliente) => cliente.documentos ?? []).find(esElPedido);
  const version = releido?.version;
  // A qué Centro y por qué canal va se toma de esta misma lectura, no de la lista que se veía.
  const destino = [releido?.centroNombre, releido?.canalNombre].filter(Boolean).join(" · ");
  if (dueno?.proveedorActivo === false)
    return { ok: false, error: "Conector desactivado temporalmente. Contacta con soporte si lo necesitas." };
  if (!dueno)
    return { ok: false, error: "Esta acreditaci\u00f3n ya no se puede subir. Actualiza la lista en TALVEG; si fue rechazada, renueva el documento." };

  // Un documento solo entra en el portal de SU Plataforma CAE. El panel ya no
  // ofrece los de otras, pero el popup lista todo. El servidor exige lo mismo al
  // entregar el archivo; aquí se resuelve además el portal compartido entre dos
  // Proveedores, que solo la persona puede aclarar.
  // Sin dominios en la respuesta no hay forma de saberlo: no se sube.
  const portal = resolverPortal(dueno, dominioPortal);
  if (!portal.esDeEstePortal)
    return { ok: false, error: "Este documento es de otra plataforma CAE: no se puede poner en este portal." };
  // Un portal que casa con dos Proveedores a la vez: solo se sigue si la persona
  // eligió en el panel justo el Proveedor de este documento. El popup no pregunta,
  // así que aquí se detiene.
  if (portal.empate.length > 0 && proveedorElegidoId !== dueno.proveedorPlataformaCaeId)
    return {
      ok: false,
      error: `Este portal puede ser de ${portal.empate.map((o) => o.nombre).join(" o ")}. Ábrelo desde el panel de la página y elige cuál es antes de poner el documento.`,
    };

  const archivo = await recogerArchivo(acreditacionId, dominioPortal, tenantDelFlujo, documentoId, idPestana, campoId, nombreArchivo);
  if (generacion !== conexionesBorradas) return desconectado;
  if (!archivo.ok) return archivo;

  let respuestaContenido;
  try {
    // La pestaña pudo navegar a otro portal entre la lectura del host (antes de
    // recoger el archivo) y ahora. Por eso se envía `hostEsperado`: el content script lo
    // compara con SU host en el instante de inyectar y se niega si ya no coincide.
    // Releer la URL desde aquí no valdría (chrome.tabs.get no da la URL sin el
    // permiso «tabs») y dejaría igualmente una ventana entre la lectura y el mensaje.
    respuestaContenido = await chrome.tabs.sendMessage(idPestana, {
      accion: "inyectarArchivo",
      campoId,
      hostEsperado: dominioPortal,
      base64: archivo.base64,
      nombreArchivo: nombreArchivo || "documento.pdf",
      tipoMime: "application/pdf",
    });
  } catch {
    return {
      ok: false,
      error: "Esta pestaña no tiene el content script cargado (¿es una plataforma CAE reconocida? ¿recargaste la página tras instalar la extensión?).",
    };
  }

  if (!respuestaContenido?.ok)
    return { ok: false, error: respuestaContenido?.error ?? "No pudimos rellenar el formulario de la plataforma." };

  // Poner el archivo en el formulario NO es subirlo (D-4 del plan de la
  // extensión, incremento E1): la persona aún tiene que revisarlo y pulsar
  // Enviar en la plataforma, y puede no hacerlo. Hasta el 0.4.x aquí se marcaba
  // «Subida» sin más; ahora se deja la acreditación pendiente de confirmar en
  // ESTA pestaña y la página le pregunta «Lo he enviado» / «No lo he enviado».
  // Solo la confirmación llama a TALVEG (confirmarEnvio).
  // El destino distingue en la pregunta dos envíos del mismo documento a Centros distintos.
  const nombreDocumento = (nombreArchivo || "documento").replace(/\.pdf$/i, "");
  if (!await anotarEnvioPendiente(idPestana, acreditacionId, destino ? `${nombreDocumento} (${destino})` : nombreDocumento, tenantDelFlujo, version, generacion)
      || generacion !== conexionesBorradas) return desconectado;
  try {
    await chrome.tabs.sendMessage(idPestana, { accion: "pedirConfirmacionEnvio" });
  } catch {
    // La pestaña ya no escucha (se recargó o se cerró): al volver a cargar, el
    // content script pide sus envíos pendientes con obtenerEnviosPendientes.
  }

  return { ok: true, pendienteDeConfirmar: true };
}

// --- «Lo he enviado» --------------------------------------------------------
//
// El estado vive en chrome.storage.session y no en una variable: el service
// worker de MV3 se duerme a los ~30 s sin eventos, y la persona tarda más que
// eso en revisar el formulario y enviarlo. Si la plataforma recarga la página
// al enviar, el content script nuevo pide lo pendiente de su pestaña y vuelve a
// preguntar. Todo va por pestaña (remitente.tab.id, que pone Chrome, no el
// mensaje), y el content script nunca elige qué acreditación se anota: solo
// confirma una de las que ESTA extensión puso en SU pestaña.

const CLAVE_ENVIOS_PENDIENTES = "enviosPendientes";
const CLAVE_ENVIOS_CONFIRMADOS = "enviosConfirmados";
// Qué se contestó a cada entrega ya resuelta, para la página que se recargó con la respuesta en camino.
const CLAVE_ENVIOS_RESUELTOS = "enviosResueltos";
const CADUCIDAD_ENVIO_RESUELTO_MS = 5 * 60 * 1000;
// «pestaña:intento» -> promesa de la confirmación que está en camino.
const confirmacionesEnCurso = new Map();
let conexionesBorradas = 0;
// Ambos mapas van por pestaña y, dentro, por ENTREGA (cada vez que se pone un documento): la pregunta, la respuesta,
// el recibo y el «Deshacer» de una no pueden leer ni borrar los de otra.
const CLAVE_ORDEN_DE_ENTREGA = "ordenDeEntrega";
// Rechazos definitivos que no se arreglan anotándolo a mano en Centro 360: lo ya
// validado no necesita nada más, y lo rechazado necesita antes una versión nueva.
const CODIGOS_SIN_ANOTAR_A_MANO = ["Acreditacion.YaValidada", "Acreditacion.RechazadaSinVersionNueva", "Documento.EnHistorial"];
// Si en este tiempo no llega «Lo he enviado», el intento caduca y TALVEG no anota nada.
const CADUCIDAD_ENVIO_PENDIENTE_MS = 30 * 60 * 1000;
// La página ofrece «Deshacer» 10 s; el margen cubre el viaje del mensaje.
const VENTANA_DESHACER_MS = 15 * 1000;

async function leerPorPestana(clave) {
  const datos = await chrome.storage.session.get(clave);
  const mapa = datos?.[clave];
  return mapa && typeof mapa === "object" ? mapa : {};
}

async function guardarPorPestana(clave, mapa) {
  await chrome.storage.session.set({ [clave]: mapa });
}

// Cada cambio lee el mapa entero, lo modifica y lo escribe con un await entre
// medias: dos mensajes a la vez (poner B mientras se confirma A, o la poda de lo
// caducado) se pisarían y perderían o resucitarían un envío. Todo lo que
// escribe en estos mapas pasa de uno en uno por esta cola.
let colaDeEnvios = Promise.resolve();
function enSerie(tarea) {
  const resultado = colaDeEnvios.then(tarea);
  colaDeEnvios = resultado.catch(() => {});
  return resultado;
}

// Lo de una pestaña, sin lo caducado. Las claves son texto: storage las serializa así.
function vigentesDePestana(clave, idPestana) {
  return enSerie(() => podarYLeerDePestana(clave, idPestana));
}

async function podarYLeerDePestana(clave, idPestana) {
  const mapa = await leerPorPestana(clave);
  const ahora = Date.now();
  const propios = mapa[String(idPestana)] ?? {};
  const vigentes = Object.fromEntries(Object.entries(propios).filter(([, v]) => v?.caducaEn > ahora));
  if (Object.keys(vigentes).length !== Object.keys(propios).length) {
    if (Object.keys(vigentes).length === 0) delete mapa[String(idPestana)];
    else mapa[String(idPestana)] = vigentes;
    await guardarPorPestana(clave, mapa);
  }
  return vigentes;
}

function cambiarEnPestana(clave, idPestana, intento, valor) {
  return enSerie(async () => {
    const mapa = await leerPorPestana(clave);
    const propios = { ...(mapa[String(idPestana)] ?? {}) };
    if (valor === undefined) delete propios[intento];
    else propios[intento] = valor;
    if (Object.keys(propios).length === 0) delete mapa[String(idPestana)];
    else mapa[String(idPestana)] = propios;
    await guardarPorPestana(clave, mapa);
  });
}

// El formulario de la pestaña solo tiene lo último que se puso: una entrega nueva de la misma acreditación retira la
// pregunta guardada de las anteriores. Lo que ya se estaba confirmando lleva su propia copia y termina por su cuenta.
function anotarEnvioPendiente(idPestana, acreditacionId, documento, tenantId, version, generacion) {
  return enSerie(async () => {
    if (generacion !== conexionesBorradas) return false;
    const guardado = await chrome.storage.session.get(CLAVE_ORDEN_DE_ENTREGA);
    const orden = (guardado?.[CLAVE_ORDEN_DE_ENTREGA] ?? 0) + 1;
    const mapa = await leerPorPestana(CLAVE_ENVIOS_PENDIENTES);
    const propios = Object.fromEntries(
      Object.entries(mapa[String(idPestana)] ?? {}).filter(([, v]) => v?.acreditacionId !== acreditacionId));
    propios[crypto.randomUUID()] = {
      acreditacionId,
      documento,
      tenantId,
      version,
      orden,
      caducaEn: Date.now() + CADUCIDAD_ENVIO_PENDIENTE_MS,
    };
    mapa[String(idPestana)] = propios;
    await chrome.storage.session.set({ [CLAVE_ORDEN_DE_ENTREGA]: orden, [CLAVE_ENVIOS_PENDIENTES]: mapa });
    return true;
  });
}

async function obtenerEnviosPendientes(idPestana) {
  if (!idPestana) return { ok: true, pendientes: [] };
  const vigentes = await vigentesDePestana(CLAVE_ENVIOS_PENDIENTES, idPestana);
  return {
    ok: true,
    pendientes: Object.entries(vigentes).map(([intento, v]) =>
      ({ intento, acreditacionId: v.acreditacionId, documento: v.documento, orden: v.orden })),
  };
}

async function leerDetalleDelProblema(respuesta) {
  try {
    const problema = await respuesta.json();
    return problema?.detail;
  } catch {
    return undefined; // cuerpo no JSON (o vacío): el llamador usa su mensaje genérico.
  }
}

// «Lo he enviado»: la ÚNICA llamada que anota «Subida» en TALVEG. El servidor
// deja un cambio de estado con origen Extensión (Historial del Centro) y
// devuelve lo que pide el «Deshacer».
function confirmarEnvio({ intento }, idPestana, urlDeLaPestana) {
  if (!idPestana) return Promise.resolve({ ok: false, error: "Esta confirmación solo se hace desde la pestaña de la plataforma." });
  // Repetir la confirmación de una entrega que está en camino espera su respuesta: no hay segundo POST.
  const clave = `${idPestana}:${intento}`;
  let enCurso = confirmacionesEnCurso.get(clave);
  if (!enCurso) {
    enCurso = anotarSubida(intento, idPestana, urlDeLaPestana).finally(() => confirmacionesEnCurso.delete(clave));
    confirmacionesEnCurso.set(clave, enCurso);
  }
  return enCurso;
}

async function resultadoYaDado(intento, idPestana) {
  const resultado = (await vigentesDePestana(CLAVE_ENVIOS_RESUELTOS, idPestana))[intento]?.resultado;
  // El resultado dura más que el recibo: sin recibo no se ofrece «Deshacer».
  if (resultado?.puedeDeshacer && !(await vigentesDePestana(CLAVE_ENVIOS_CONFIRMADOS, idPestana))[intento])
    return { ...resultado, puedeDeshacer: false };
  return resultado;
}

// Sustituye lo que se contestaría a esa entrega, sin alargar lo que dura.
async function corregirResultado(intento, idPestana, error) {
  const dado = (await vigentesDePestana(CLAVE_ENVIOS_RESUELTOS, idPestana))[intento];
  if (dado)
    await cambiarEnPestana(CLAVE_ENVIOS_RESUELTOS, idPestana, intento,
      { ...dado, resultado: { ok: false, definitivo: true, error } });
}

async function anotarSubida(intento, idPestana, urlDeLaPestana) {
  const borradasAlEmpezar = conexionesBorradas;
  const recordar = async (resultado) => {
    if (borradasAlEmpezar === conexionesBorradas)
      await cambiarEnPestana(CLAVE_ENVIOS_RESUELTOS, idPestana, intento,
        { resultado, caducaEn: Date.now() + CADUCIDAD_ENVIO_RESUELTO_MS });
    return resultado;
  };
  const entrega = (await vigentesDePestana(CLAVE_ENVIOS_PENDIENTES, idPestana))[intento];
  if (!entrega)
    return (await resultadoYaDado(intento, idPestana)) ?? { ok: false, definitivo: true, error: "Ya no hay nada que confirmar aquí. Si lo enviaste, anótalo en Centro 360." };
  const { acreditacionId } = entrega;
  // El Tenant por el que se puso el documento, no el que marque ahora el popup.
  const tenantDelEnvio = entrega.tenantId ?? null;

  // El servidor vuelve a comprobar que este portal es el de la Plataforma CAE del
  // canal (segunda línea tras la puerta de subirDocumento, por si un cliente
  // desactualizado se la saltó). El host sale de la URL que Chrome pone al
  // mensaje de ESTA pestaña, no del contenido del mensaje.
  const marcado = await peticionAutenticada(`/extension/acreditaciones/${acreditacionId}/subida`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ dominioPortal: hostDeUnaUrl(urlDeLaPestana), version: entrega.version }),
  }, tenantDelEnvio);
  // Sin conexión, o con la conexión caducada (peticionAutenticada desconecta
  // sola, sin borrar los envíos): sigue pendiente, para reintentar al volver a
  // conectar mientras no pasen los 30 min. Solo el «Desconectar» del popup lo borra.
  if (!marcado.ok) return marcado;
  let cuerpo = null;
  try {
    if (marcado.respuesta.status !== 204) cuerpo = await marcado.respuesta.json();
  } catch (error) {
    // Solo un JSON completo y mal formado permite decidir por el estado HTTP.
    // Una lectura interrumpida puede ocultar PortalAjeno o el recibo de una subida.
    if (!(error instanceof SyntaxError))
      return { ok: false, definitivo: false, error: "No pudimos leer la respuesta de TALVEG. Vuelve a confirmar el envío." };
  }
  if (!marcado.respuesta.ok) {
    // PortalAjeno permite reintentar en el portal correcto sin renovar la caducidad.
    // Los demás 409 y los 404 dejan de estar pendientes.
    const codigo = cuerpo?.title;
    const detalle = cuerpo?.detail;
    const portalAjeno = codigo === "Acreditacion.PortalAjeno";
    const definitivo = (marcado.respuesta.status === 409 && !portalAjeno) || marcado.respuesta.status === 404;
    const motivo = detalle ?? `TALVEG no aceptó anotarlo (${marcado.respuesta.status}).`;
    // Lo demás no se puede repetir desde aquí: se dice dónde anotarlo.
    const sinAnotar = definitivo && !CODIGOS_SIN_ANOTAR_A_MANO.includes(codigo);
    const rechazo = { ok: false, definitivo, error: sinAnotar ? `${motivo} Si lo enviaste, anótalo en Centro 360.` : motivo };
    if (!definitivo) return rechazo;
    await recordar(rechazo);
    await cambiarEnPestana(CLAVE_ENVIOS_PENDIENTES, idPestana, intento, undefined);
    return rechazo;
  }

  const anotado = cuerpo; // Un 204 queda anotado sin «Deshacer».
  const puedeDeshacer = Boolean(anotado?.cambioId && anotado?.version);
  if (puedeDeshacer && borradasAlEmpezar === conexionesBorradas) {
    await cambiarEnPestana(CLAVE_ENVIOS_CONFIRMADOS, idPestana, intento, {
      acreditacionId,
      cambioId: anotado.cambioId,
      version: anotado.version,
      tenantId: tenantDelEnvio,
      caducaEn: Date.now() + VENTANA_DESHACER_MS,
    });
  }
  const anotada = await recordar({ ok: true, puedeDeshacer });
  await cambiarEnPestana(CLAVE_ENVIOS_PENDIENTES, idPestana, intento, undefined);
  return anotada;
}

// «No lo he enviado»: no se anota nada y deja de estar pendiente.
// Si esa entrega ya se estaba anotando o ya tiene respuesta, se dice lo que pasó: «no hemos anotado nada» sería falso.
async function descartarEnvio({ intento }, idPestana) {
  if (!idPestana) return { ok: true };
  const clave = `${idPestana}:${intento}`;
  while (confirmacionesEnCurso.has(clave)) {
    const resultado = await confirmacionesEnCurso.get(clave);
    if (resultado.ok || resultado.definitivo) return { ok: true, yaResuelto: resultado };
  }
  // Sin ceder el turno, encolar la retirada antes de que otra confirmación pueda leer el pendiente.
  await cambiarEnPestana(CLAVE_ENVIOS_PENDIENTES, idPestana, intento, undefined);
  const yaResuelto = await resultadoYaDado(intento, idPestana);
  return yaResuelto ? { ok: true, yaResuelto } : { ok: true };
}

// «Deshacer» del aviso «Anotado en TALVEG»: el cambio y la versión salen de lo
// que guardó confirmarEnvio para esta pestaña, nunca del mensaje.
async function deshacerEnvio({ intento }, idPestana) {
  if (!idPestana) return { ok: false, error: "Solo se deshace desde la pestaña de la plataforma." };
  const confirmados = await vigentesDePestana(CLAVE_ENVIOS_CONFIRMADOS, idPestana);
  const confirmado = confirmados[intento];
  if (!confirmado) return { ok: false, error: "Ya no se puede deshacer desde aquí. Corrígelo desde Centro 360." };
  await cambiarEnPestana(CLAVE_ENVIOS_CONFIRMADOS, idPestana, intento, undefined);
  const { acreditacionId } = confirmado;
  // Desde aquí «anotado» puede dejar de ser cierto: si no se llega a saber cómo acabó, se manda a mirarlo.
  await corregirResultado(intento, idPestana, "Pediste deshacerlo. Comprueba en Centro 360 cómo ha quedado.");

  const deshecho = await peticionAutenticada(`/extension/acreditaciones/${acreditacionId}/subida/deshacer`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ cambioId: confirmado.cambioId, version: confirmado.version }),
  }, confirmado.tenantId ?? null);
  // La ventana de «Deshacer» es de segundos y ya se consumió: no se invita a reintentar.
  if (deshecho.tenantSinConfirmar) return { ...deshecho, error: AVISO_DESHACER_SIN_CONFIRMAR };
  if (!deshecho.ok) return deshecho;
  if (!deshecho.respuesta.ok) {
    const detalle = await leerDetalleDelProblema(deshecho.respuesta);
    return { ok: false, error: detalle ?? `TALVEG no pudo deshacerlo (${deshecho.respuesta.status}). Corrígelo desde Centro 360.` };
  }
  await corregirResultado(intento, idPestana, "Lo deshiciste: en TALVEG vuelve a estar como antes.");
  return { ok: true };
}

// Una pestaña cerrada no va a confirmar nada.
chrome.tabs?.onRemoved?.addListener?.((idPestana) => enSerie(async () => {
  for (const clave of [CLAVE_ENVIOS_PENDIENTES, CLAVE_ENVIOS_CONFIRMADOS, CLAVE_ENVIOS_RESUELTOS, CLAVE_TENANT_POR_PESTANA]) {
    const mapa = await leerPorPestana(clave);
    if (mapa[String(idPestana)]) {
      delete mapa[String(idPestana)];
      await guardarPorPestana(clave, mapa);
    }
  }
}));
chrome.runtime.onMessage.addListener((mensaje, remitente, enviarRespuesta) => {
  const manejadores = {
    obtenerConexion: () => estadoDeConexion(),
    // La conexión se abre y se cierra en el popup, nunca desde una pestaña del portal.
    conectarManual: (m) => (remitente?.tab ? Promise.resolve({ ok: false }) : conectarManual(m)),
    // El «Desconectar» del popup: el único que borra también los envíos sin confirmar.
    desconectar: () => (remitente?.tab ? Promise.resolve({ ok: false }) : desconectar({ borrarEnvios: true })),
    listarPendientes: () => listarPendientesDelFlujo(remitente?.tab?.id),
    obtenerTenants: () => obtenerTenants(),
    // La selección se cambia en el popup, nunca desde una pestaña del portal.
    elegirTenant: (m) => (remitente?.tab ? Promise.resolve({ ok: false }) : elegirTenant(m.tenantId)),
    // `remitente.url` solo es la de la pestaña cuando escribe un content script; la
    // del popup es la de su propia página de la extensión.
    subirDocumento: (m) => subirDocumento(m, remitente?.tab?.id, remitente?.tab ? remitente.url : undefined),
    // Solo desde el content script de una pestaña: remitente.tab lo pone Chrome.
    obtenerEnviosPendientes: () => obtenerEnviosPendientes(remitente?.tab?.id),
    confirmarEnvio: (m) => confirmarEnvio(m, remitente?.tab?.id, remitente?.url),
    descartarEnvio: (m) => descartarEnvio(m, remitente?.tab?.id),
    deshacerEnvio: (m) => deshacerEnvio(m, remitente?.tab?.id),
  };

  const manejador = manejadores[mensaje?.accion];
  if (!manejador) return false;

  manejador(mensaje).then(enviarRespuesta);
  return true; // respuesta asíncrona
});

// Puente de enlace automático TALVEG -> extensión (DEC A'). A diferencia de
// chrome.runtime.onMessage (arriba, solo popup/content script de esta MISMA
// extensión), onMessageExternal es el canal que Chrome expone a páginas web
// autorizadas por `externally_connectable.matches` — cualquier otra página no
// tiene siquiera `chrome.runtime.sendMessage` disponible para esta extensión.
//
// Cuatro condiciones de aceptación de la DEC, todas aplicadas aquí:
//  1. Se valida el origen del remitente ADEMÁS de lo que ya filtra el
//     manifiesto — nunca fiarse de una sola capa para una interfaz de
//     confianza entre la app y la extensión.
//  2. El contrato de mensaje es estrecho: un `tipo` versionado
//     ("hydra.conectarExtension.v1"), campos exactos, y cualquier otra forma
//     se rechaza. Esto NO es una API genérica de ejecución desde la web.
//  3. La respuesta siempre incluye `versionExtension` cuando la extensión
//     responde, para que la página distinga "conectó bien" de "instalada
//     pero algo falló" — la tercera situación, "no instalada o versión tan
//     vieja que ni siquiera tiene este listener", es indistinguible desde la
//     página (chrome.runtime.sendMessage falla igual en ambos casos: no hay
//     receptor). La página ya NO las junta bajo "instala o actualiza la
//     extensión": desde 2026-09-21 distingue cuatro situaciones y ofrece el
//     código de conexión cuando no hay versión que leer (ver ResultadoEnlace y
//     CompatibilidadExtension en el repositorio de la app). Aquí no cambia
//     nada; se anota porque este comentario describía el mensaje de enfrente.
//  4. Qué ID de extensión llama la página es una decisión de configuración
//     de Hydra (Extension:IdChromeStore), no de este fichero — ver
//     ConectarExtension.razor.cs en el repositorio de la app.
function origenDelRemitente(remitente) {
  if (remitente.origin) return remitente.origin;
  return normalizarOrigen(remitente.url ?? "");
}

chrome.runtime.onMessageExternal.addListener((mensaje, remitente, enviarRespuesta) => {
  if (!ORIGENES_TALVEG_PERMITIDOS.includes(origenDelRemitente(remitente))) {
    enviarRespuesta({ ok: false, error: "Origen no autorizado." });
    return false;
  }

  if (mensaje?.tipo !== "hydra.conectarExtension.v1") {
    enviarRespuesta({ ok: false, error: "Tipo de mensaje no reconocido." });
    return false;
  }

  const { hydraUrl, token, expiraEnUtc } = mensaje;
  if (typeof hydraUrl !== "string" || typeof token !== "string" || typeof expiraEnUtc !== "string") {
    enviarRespuesta({ ok: false, error: "Mensaje de conexión incompleto." });
    return false;
  }

  conectar(hydraUrl, token, expiraEnUtc).then((resultado) =>
    enviarRespuesta({ ...resultado, versionExtension: chrome.runtime.getManifest().version })
  );
  return true; // respuesta asíncrona
});
