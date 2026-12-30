// ¿A qué pestaña va el documento? Arnés para extension/background.js.
//
// El panel del content script vive DENTRO de una pestaña, y el PDF tarda en
// bajar. Si mientras tanto el Gestor CAE cambia de pestaña y la subida se
// entrega a «la activa», el documento entra en otro portal, la respuesta es
// `ok` y TALVEG marca la acreditación como subida. No hay error que mirar.
// Hallazgo P1 de Codex sobre este mismo incremento.
//
// Uso:  node comprobar-enrutado-subida.mjs <ruta a background.js>

import { readFileSync } from "node:fs";

let fallos = 0;
let total = 0;
function comprobar(nombre, condicion, detalle = "") {
  total++;
  if (condicion) console.log(`  ok   ${nombre}`);
  else { fallos++; console.log(`  FALLA ${nombre}${detalle ? ` — ${detalle}` : ""}`); }
}

// --- chrome simulado ------------------------------------------------------

let almacen = {};
let pestanaActiva = 99;
const entregas = [];   // {idPestana, accion}
const urlsDePestanas = {};
let manejadorDeMensajes = null;
let alCerrarPestana = null;

// Reloj adelantable: la caducidad de lo pendiente (30 min) y la ventana del «Deshacer» (15 s) se miden con Date.now.
const ahoraReal = Date.now;
let desfaseMs = 0;
Date.now = () => ahoraReal() + desfaseMs;

globalThis.chrome = {
  runtime: {
    onMessage: { addListener: (fn) => (manejadorDeMensajes = fn) },
    onMessageExternal: { addListener() {} },
    getManifest: () => ({ version: "0.4.0" }),
    lastError: null,
  },
  storage: {
    local: {
      get: async (clave) => (typeof clave === "string" ? { [clave]: almacen[clave] } : { ...almacen }),
      set: async (obj) => Object.assign(almacen, obj),
      remove: async (claves) => [].concat(claves).forEach((c) => delete almacen[c]),
      clear: async () => (almacen = {}),
    },
    session: {
      // Copia, como el chrome real: devolver la referencia ocultaría las escrituras que se pisan.
      get: async (clave) => structuredClone(typeof clave === "string" ? { [clave]: almacen[clave] } : { ...almacen }),
      set: async (obj) => Object.assign(almacen, obj),
      remove: async (claves) => [].concat(claves).forEach((c) => delete almacen[c]),
    },
  },
  tabs: {
    query: async (criterio) =>
      criterio?.active ? [{ id: pestanaActiva }] : [{ id: 1 }, { id: 2 }, { id: pestanaActiva }],
    // La URL de cada pestaña; por defecto, el portal de la Plataforma CAE de la lista.
    get: async (id) => ({ id, url: urlsDePestanas[id] ?? "https://app.nalandaglobal.com/documentos" }),
    sendMessage: async (idPestana, mensaje) => {
      if (mensaje.accion === "confirmarFirma") {
        avisosFirma.push({ idPestana, ...mensaje });
        return { confirmada: aceptarFirma };
      }
      if (mensaje.accion === "confirmarCaducidad") {
        avisosCaducidad.push({ idPestana, ...mensaje });
        return { confirmada: aceptarCaducada };
      }
      entregas.push({ idPestana, accion: mensaje.accion, campoId: mensaje.campoId, hostEsperado: mensaje.hostEsperado, enviosBorrados: mensaje.enviosBorrados });
      return { ok: true };
    },
    onRemoved: { addListener: (fn) => (alCerrarPestana = fn) },
  },
};

// Respuestas HTTP simuladas: descarga del PDF y marcado posterior.
let subible = true;
let destinoDeLaLista = {};
let versionDeLaLista;
let cambioDelServidor;
let proveedorActivo = true;
let documentoDeLaLista = "11111111-1111-1111-1111-111111111111";
let listaFalla = false;
let dominiosDelProveedor = ["nalandaglobal.com"];
let solapadosDelProveedor = [];
let lecturaCortada = false;
let estadoDeLaSubida = 200;
let problemaDeLaSubida = { detail: "Este conector está desactivado temporalmente." };
let caducadaEl = null;
let entregaAlternativa = null;
const avisosFirma = [];
let aceptarFirma = false;
let avisoFirma = null;
let aceptarCaducada = false;
const avisosCaducidad = [];
let estadoDeLaEntrega = 200;
let estadoDelArchivo = 200;
let problemaDeLaEntrega = { detail: "Este conector está desactivado temporalmente." };
const llamadas = []; // {url, metodo, cuerpo, ticket, credenciales}
const CAMBIO = "33333333-3333-3333-3333-333333333333";
const VERSION = "44444444-4444-4444-4444-444444444444";
globalThis.fetch = async (url, opciones = {}) => {
  llamadas.push({
    url: String(url), metodo: opciones.method ?? "GET", cuerpo: opciones.body,
    firma: opciones.headers?.["X-Confirmar-Firmas"], confirmacion: opciones.headers?.["X-Confirmar-Caducidad"], ticket: opciones.headers?.["X-Ticket-Entrega"], credenciales: opciones.credentials,
  });
  if (String(url).endsWith("/entrega"))
    return {
      ok: estadoDeLaEntrega < 300, status: estadoDeLaEntrega, type: "basic",
      json: async () => estadoDeLaEntrega < 300 ? entregaAlternativa ?? {
        documentoId: documentoDeLaLista, caducadaEl, ticket: "ticket-del-arnes", expiraEnUtc: "2026-10-30T10:00:00Z",
        compruebaFirmas: true, avisoFirma, referenciaFirma: avisoFirma && "revision-1",
      } : problemaDeLaEntrega,
    };
  if (String(url).endsWith("/archivo") && estadoDelArchivo >= 300)
    return { ok: false, status: estadoDelArchivo, type: "basic", json: async () => problemaDeLaEntrega };
  if (String(url).endsWith("/subida/deshacer"))
    return { ok: true, status: 204, type: "basic", json: async () => { throw new Error("sin cuerpo"); } };
  if (String(url).endsWith("/subida"))
    return {
      ok: estadoDeLaSubida < 300, status: estadoDeLaSubida, type: "basic",
      json: (() => {
        let leido = false;
        return async () => {
          if (leido) throw new Error("El cuerpo ya se consumió");
          leido = true;
          if (lecturaCortada) throw new TypeError("Se interrumpió la lectura de la respuesta");
          if (estadoDeLaSubida >= 300 && problemaDeLaSubida === null) throw new SyntaxError("cuerpo no JSON");
          return estadoDeLaSubida < 300 ? { cambioId: cambioDelServidor ?? CAMBIO, version: VERSION } : problemaDeLaSubida;
        };
      })(),
    };
  return {
  ok: !(listaFalla && String(url).includes("acreditaciones-pendientes")),
  status: 200,
  type: "basic",
  arrayBuffer: async () => new TextEncoder().encode("%PDF-falso").buffer,
  json: async () => subible ? [{ proveedorPlataformaCaeId: "t-1", proveedorNombre: "Twind", proveedorActivo, dominios: dominiosDelProveedor, proveedoresSolapados: solapadosDelProveedor, clientes: [{ documentos: [{
    acreditacionId: "22222222-2222-2222-2222-222222222222",
    documentoId: documentoDeLaLista,
    ...destinoDeLaLista,
    version: versionDeLaLista,
  }] }] }] : [],
  text: async () => "",
  };
};

const fuente = readFileSync(process.argv[2], "utf8");
(0, eval)(fuente);

function conectar(expiraEnUtc) {
  almacen = {
    hydraUrl: "https://staging.talveg.es",
    token: "token-inventado-para-el-arnes",
    expiraEnUtc,
  };
}

const dentroDeOchoHoras = new Date(Date.now() + 8 * 3600e3).toISOString();
const ayer = new Date(Date.now() - 24 * 3600e3).toISOString();

function pedirSubida(remitente, extra = {}) {
  return new Promise((resolver) =>
    manejadorDeMensajes(
      {
        accion: "subirDocumento",
        documentoId: "11111111-1111-1111-1111-111111111111",
        acreditacionId: "22222222-2222-2222-2222-222222222222",
        nombreArchivo: "Reconocimiento medico.pdf",
        ...extra,
      },
      remitente,
      resolver
    )
  );
}

console.log(`\nbackground.js — ${process.argv[2]}\n`);

{
  conectar(dentroDeOchoHoras);
  for (const [caso, respuesta, motivo] of [
    ["servidor anterior a los avisos", {}, "servidor"],
    ["servidor que solo comprueba caducidad", { documentoId: documentoDeLaLista, caducadaEl: null }, "servidor"],
    ["respuesta sin identificar la copia", { compruebaFirmas: true }, "documento"],
  ]) {
    entregaAlternativa = { ticket: "ticket-del-arnes", expiraEnUtc: "2026-10-30T10:00:00Z", ...respuesta };
    const anterior = await pedirSubida({ tab: { id: 7 } }, { campoId: "panel" });
    comprobar(caso + " impide recoger y colocar el archivo",
      !anterior.ok && anterior.error?.includes(motivo) && !llamadas.some(l => l.url.endsWith("/archivo"))
        && !entregas.some(e => e.accion === "inyectarArchivo"));
    llamadas.length = 0;
    entregas.length = 0;
  }
  entregaAlternativa = null;
  caducadaEl = "2026-01-02";
  const cancelar = await pedirSubida({ tab: { id: 7 } }, { campoId: "panel" });
  comprobar("cancelar la copia caducada no recoge ni coloca el archivo",
    !cancelar.ok && !llamadas.some(l => l.url.endsWith("/archivo")) && !entregas.some(e => e.accion === "inyectarArchivo"));
  comprobar("la pregunta va al campo original con la fecha del servidor",
    avisosCaducidad[0]?.idPestana === 7 && avisosCaducidad[0]?.campoId === "panel" && avisosCaducidad[0]?.caducadaEl === caducadaEl);
  aceptarCaducada = true;
  pestanaActiva = 42;
  const aceptar = await pedirSubida({});
  comprobar("el popup también pregunta y permite continuar tras aceptar",
    aceptar.ok && avisosCaducidad[1]?.idPestana === 42 && llamadas.some(l => l.url.endsWith("/archivo") && l.confirmacion === caducadaEl));
  avisoFirma = "Falta verificar la firma externa.";
  llamadas.length = 0;
  entregas.length = 0;
  const sinFirma = await pedirSubida({ tab: { id: 7 } }, { campoId: "panel" });
  comprobar("aceptar la caducidad no confirma la firma del panel",
    !sinFirma.ok && !llamadas.some(l => l.url.endsWith("/archivo")) && !entregas.some(e => e.accion === "inyectarArchivo"));
  comprobar("la revisión conserva motivo, pestaña y campo",
    avisosFirma[0]?.idPestana === 7 && avisosFirma[0]?.campoId === "panel" && avisosFirma[0]?.avisoFirma === avisoFirma);
  aceptarFirma = true;
  const conFirma = await pedirSubida({});
  comprobar("el popup confirma ambas advertencias antes de recoger los bytes",
    conFirma.ok && avisosFirma[1]?.idPestana === 42 &&
    llamadas.some(l => l.url.endsWith("/archivo") && l.firma === "revision-1" && l.confirmacion === caducadaEl));
  caducadaEl = null;
  llamadas.length = 0;
  const vigente = await pedirSubida({ tab: { id: 7 } }, { campoId: "panel" });
  comprobar("la copia vigente también requiere confirmar la firma",
    vigente.ok && llamadas.some(l => l.url.endsWith("/archivo") && l.firma === "revision-1" && !l.confirmacion));
  avisoFirma = null;
  llamadas.length = 0;
  entregas.length = 0;
}

// 1. EL CASO DE CODEX. El panel de la pestaña 7 pide la subida; para cuando el
//    PDF llega, el Gestor está mirando la 99.
{
  conectar(dentroDeOchoHoras);
  entregas.length = 0;
  pestanaActiva = 99;

  const resultado = await pedirSubida({ tab: { id: 7 } }, { campoId: "campo-del-panel" });
  const inyecciones = entregas.filter((e) => e.accion === "inyectarArchivo");

  comprobar("el panel conserva el campo elegido incluso si cambia la selección",
    inyecciones[0]?.campoId === "campo-del-panel" && !entregas.some(e => e.accion === "fijarCampo"));
  comprobar("la subida del panel se resuelve", resultado?.ok === true, JSON.stringify(resultado));
  comprobar("hay exactamente una inyección", inyecciones.length === 1, `hubo ${inyecciones.length}`);
  comprobar(
    "el documento va a la pestaña que lo pidió, no a la activa",
    inyecciones[0]?.idPestana === 7,
    `fue a la ${inyecciones[0]?.idPestana}`
  );
  comprobar(
    "y lleva el host comprobado para que la pestaña verifique que no ha navegado",
    inyecciones[0]?.hostEsperado === "app.nalandaglobal.com",
    String(inyecciones[0]?.hostEsperado)
  );
}

// 2. El popup no tiene pestaña propia: para él sigue valiendo la activa, que es
//    la que el Gestor está mirando mientras lo tiene abierto.
{
  conectar(dentroDeOchoHoras);
  entregas.length = 0;
  pestanaActiva = 42;

  await pedirSubida({});
  const inyecciones = entregas.filter((e) => e.accion === "inyectarArchivo");
  const fijacion = entregas.find(e => e.accion === "fijarCampo");
  comprobar("la inyección exige el mismo campo que se fijó antes de descargar",
    Boolean(fijacion?.campoId) && fijacion.campoId === inyecciones[0]?.campoId);
  comprobar(
    "desde el popup, el documento va a la pestaña activa",
    inyecciones[0]?.idPestana === 42,
    `fue a la ${inyecciones[0]?.idPestana}`
  );
}

// 3. Conexión caducada: no basta con devolver el error. Hay que limpiar y
//    avisar, o las pestañas abiertas siguen interceptando clics para un panel
//    que ya no puede listar nada.
{
  conectar(ayer);
  entregas.length = 0;

  const resultado = await pedirSubida({ tab: { id: 7 } });
  const avisos = entregas.filter((e) => e.accion === "conexionCambiada");

  comprobar("con la conexión caducada, la subida falla", resultado?.ok === false);
  comprobar("se borra el token guardado", !almacen.token, JSON.stringify(Object.keys(almacen)));
  comprobar("y se avisa a las pestañas abiertas", avisos.length > 0, `hubo ${avisos.length}`);
  comprobar("sin decirles que quiten la barra: los envíos se conservan", avisos.every((e) => e.enviosBorrados === false), JSON.stringify(avisos));
  comprobar(
    "ninguna inyección llegó a salir",
    entregas.filter((e) => e.accion === "inyectarArchivo").length === 0
  );
}

// 4. CONTROL POSITIVO DEL ARNÉS: si no registrara las entregas, todo lo de
//    arriba daría verde sin observar nada.
{
  entregas.length = 0;
  await chrome.tabs.sendMessage(1234, { accion: "prueba-del-arnes" });
  comprobar("control: el arnés registra a qué pestaña se entrega", entregas[0]?.idPestana === 1234);
}

// La lista que vio la persona puede haber quedado obsoleta durante la descarga.
{
  conectar(dentroDeOchoHoras);
  entregas.length = 0;
  subible = false;
  const resultado = await pedirSubida({ tab: { id: 7 } });
  comprobar("avisa si ya no es subible", resultado?.ok === false && resultado.error.includes("ya no se puede subir"));
  comprobar("no coloca el fichero si ya no es subible", !entregas.some(e => e.accion === "inyectarArchivo"));
  subible = true;

  // Otro documento en la lista (renovado con archivo nuevo): el archivo descargado ya no vale.
  entregas.length = 0;
  documentoDeLaLista = "99999999-9999-9999-9999-999999999999";
  const otroDocumento = await pedirSubida({ tab: { id: 7 } });
  comprobar("avisa si el documento de la acreditacion cambio", otroDocumento?.ok === false && !entregas.some(e => e.accion === "inyectarArchivo"));
  documentoDeLaLista = "11111111-1111-1111-1111-111111111111";

  // Conector desactivado entre la lista y la subida: aviso propio, sin rechazo falso.
  entregas.length = 0;
  proveedorActivo = false;
  const inactivo = await pedirSubida({ tab: { id: 7 } });
  comprobar("avisa del conector desactivado sin hablar de rechazo",
    inactivo?.ok === false && inactivo.error.includes("desactivado") && !inactivo.error.includes("rechazada")
    && !entregas.some(e => e.accion === "inyectarArchivo"));
  proveedorActivo = true;

  // Si no se puede releer la lista, no se coloca nada.
  entregas.length = 0;
  listaFalla = true;
  const sinLista = await pedirSubida({ tab: { id: 7 } });
  comprobar("no coloca el fichero si no se puede releer la lista", sinLista?.ok === false && !entregas.some(e => e.accion === "inyectarArchivo"));
  listaFalla = false;
}

// --- Entrega del archivo: el servidor es la autoridad y el archivo sale por la Acreditación ----
{
  const ACREDITACION_ENTREGA = "22222222-2222-2222-2222-222222222222";
  const pedidasDeArchivo = () => llamadas.filter((l) => l.url.endsWith("/archivo"));
  const sinInyeccion = () => !entregas.some((e) => e.accion === "inyectarArchivo");

  conectar(dentroDeOchoHoras);
  entregas.length = 0; llamadas.length = 0;
  const bien = await pedirSubida({ tab: { id: 7 } });
  const posts = llamadas.filter((l) => l.url.endsWith("/entrega"));
  comprobar("pide el ticket con el host de la pestaña", bien?.ok === true && posts.length === 1
    && posts[0].url.endsWith(`/extension/acreditaciones/${ACREDITACION_ENTREGA}/entrega`)
    && JSON.parse(posts[0].cuerpo).dominioPortal === "app.nalandaglobal.com", JSON.stringify(posts));
  comprobar("anuncia que puede confirmar la caducidad al pedir el ticket",
    JSON.parse(posts[0].cuerpo).admiteConfirmaciones === true);
  comprobar("y recoge el archivo con ese ticket y sin cookies", pedidasDeArchivo().length === 1
    && pedidasDeArchivo()[0].ticket === "ticket-del-arnes" && pedidasDeArchivo()[0].credenciales === "omit");
  comprobar("nunca por la ruta de Documento", !llamadas.some((l) => l.url.includes("/documentos/")));
  await mensaje("descartarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION_ENTREGA });

  entregas.length = 0; llamadas.length = 0;
  estadoDeLaEntrega = 409;
  const apagado = await pedirSubida({ tab: { id: 7 } });
  estadoDeLaEntrega = 200;
  comprobar("un 409 de la entrega muestra el detalle y no pide el archivo ni lo inyecta",
    apagado?.ok === false && apagado.error.includes("desactivado") && pedidasDeArchivo().length === 0 && sinInyeccion(), JSON.stringify(apagado));

  entregas.length = 0; llamadas.length = 0;
  estadoDeLaEntrega = 429;
  const deprisa = await pedirSubida({ tab: { id: 7 } });
  estadoDeLaEntrega = 200;
  comprobar("un 429 pide esperar, sin desconectar", deprisa?.ok === false && deprisa.error.includes("Espera un minuto") && Boolean(almacen.token) && sinInyeccion());

  entregas.length = 0; llamadas.length = 0;
  estadoDelArchivo = 404;
  problemaDeLaEntrega = null;
  const caducado = await pedirSubida({ tab: { id: 7 } });
  estadoDelArchivo = 200;
  problemaDeLaEntrega = { detail: "Este conector está desactivado temporalmente." };
  comprobar("un fallo al recoger el archivo no inyecta nada", caducado?.ok === false && sinInyeccion(), JSON.stringify(caducado));

  // La lista obsoleta se resuelve antes de sacar el archivo de TALVEG.
  entregas.length = 0; llamadas.length = 0;
  subible = false;
  await pedirSubida({ tab: { id: 7 } });
  subible = true;
  comprobar("lo que ya no se puede subir ni siquiera pide ticket", !llamadas.some((l) => l.url.endsWith("/entrega")));
}

// --- «Lo he enviado» (E1, D-4): poner el archivo NO anota nada en TALVEG ----

// La clave de una entrega es su intento; aquí se busca la de una acreditación en una pestaña.
function entregaDe(clave, tab, acreditacionId) {
  return Object.entries(almacen[clave]?.[String(tab)] ?? {}).find(([, v]) => v.acreditacionId === acreditacionId) ?? [];
}

// La página devuelve el intento con el que se le preguntó; si el caso no lo fija, responde por el último.
function intentoVigente(accion, remitente, extra) {
  const clave = { confirmarEnvio: "enviosPendientes", descartarEnvio: "enviosPendientes", deshacerEnvio: "enviosConfirmados" }[accion];
  if (!clave || "intento" in extra) return {};
  return { intento: entregaDe(clave, remitente?.tab?.id, extra.acreditacionId)[0] };
}
function mensaje(accion, remitente, extra = {}) {
  return new Promise((resolver) => manejadorDeMensajes({ accion, ...intentoVigente(accion, remitente, extra), ...extra }, remitente, resolver));
}
const ACREDITACION = "22222222-2222-2222-2222-222222222222";
const postsDeSubida = () => llamadas.filter((l) => l.metodo === "POST" && l.url.endsWith("/subida"));
const postsDeDeshacer = () => llamadas.filter((l) => l.metodo === "POST" && l.url.endsWith("/subida/deshacer"));

// El mismo documento puede ir a dos Centros: la pregunta «Lo he enviado» dice a cuál fue este.
{
  conectar(dentroDeOchoHoras);
  // El destino que mande la página no cuenta: sale de la lista que se relee.
  destinoDeLaLista = { centroNombre: "Planta Norte" };
  await pedirSubida({ tab: { id: 70 } }, { destino: "General" });
  destinoDeLaLista = {};
  const pendientes = await mensaje("obtenerEnviosPendientes", { tab: { id: 70 } });
  comprobar("la pregunta de confirmación lleva el destino del documento",
    pendientes?.pendientes?.[0]?.documento === "Reconocimiento medico (Planta Norte)", JSON.stringify(pendientes));
  await mensaje("descartarEnvio", { tab: { id: 70 } }, { acreditacionId: ACREDITACION });
}

{
  conectar(dentroDeOchoHoras);
  entregas.length = 0;
  llamadas.length = 0;

  const puesto = await pedirSubida({ tab: { id: 7 } });
  comprobar("poner el archivo se resuelve pendiente de confirmar", puesto?.ok === true && puesto.pendienteDeConfirmar === true, JSON.stringify(puesto));
  comprobar("sin confirmación, ningún POST a …/subida", postsDeSubida().length === 0, `hubo ${postsDeSubida().length}`);
  comprobar("se pide la confirmación a la pestaña que lo pidió",
    entregas.some((e) => e.accion === "pedirConfirmacionEnvio" && e.idPestana === 7));

  const pendientes7 = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  comprobar("la pestaña 7 ve su envío pendiente con el tipo de documento",
    pendientes7?.pendientes?.length === 1 && pendientes7.pendientes[0].acreditacionId === ACREDITACION
      && pendientes7.pendientes[0].documento === "Reconocimiento medico", JSON.stringify(pendientes7));
  const pendientes8 = await mensaje("obtenerEnviosPendientes", { tab: { id: 8 } });
  comprobar("otra pestaña no ve nada pendiente", pendientes8?.pendientes?.length === 0, JSON.stringify(pendientes8));

  const ajena = await mensaje("confirmarEnvio", { tab: { id: 8 } }, { acreditacionId: ACREDITACION });
  comprobar("otra pestaña no puede confirmar lo puesto en la 7", ajena?.ok === false && postsDeSubida().length === 0);
  const sinPestana = await mensaje("confirmarEnvio", {}, { acreditacionId: ACREDITACION });
  comprobar("sin pestaña (popup) no se confirma", sinPestana?.ok === false && postsDeSubida().length === 0);

  const confirmado = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("«Lo he enviado» hace exactamente un POST a …/subida", confirmado?.ok === true && postsDeSubida().length === 1,
    `${JSON.stringify(confirmado)} · ${postsDeSubida().length}`);
  comprobar("y ofrece deshacer", confirmado?.puedeDeshacer === true);
  const otraVez = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("confirmar dos veces no anota dos veces", otraVez?.ok === false && postsDeSubida().length === 1);

  const deshecho = await mensaje("deshacerEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  const cuerpo = JSON.parse(postsDeDeshacer()[0]?.cuerpo ?? "{}");
  comprobar("«Deshacer» manda el cambio y la versión que devolvió TALVEG",
    deshecho?.ok === true && cuerpo.cambioId === CAMBIO && cuerpo.version === VERSION, JSON.stringify(cuerpo));
  const deshacerOtraVez = await mensaje("deshacerEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("no se deshace dos veces", deshacerOtraVez?.ok === false && postsDeDeshacer().length === 1);
}

// «No lo he enviado»: nada en TALVEG y deja de estar pendiente.
{
  conectar(dentroDeOchoHoras);
  llamadas.length = 0;
  await pedirSubida({ tab: { id: 7 } });
  await mensaje("descartarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  const tras = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("tras «No lo he enviado» no se anota nada", tras?.ok === false && postsDeSubida().length === 0);
}

// Un 409 al confirmar (conector apagado entre medias): se dice el motivo y deja de estar pendiente.
{
  conectar(dentroDeOchoHoras);
  llamadas.length = 0;
  await pedirSubida({ tab: { id: 7 } });
  estadoDeLaSubida = 409;
  const rechazado = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  estadoDeLaSubida = 200;
  comprobar("un 409 muestra el detalle del servidor", rechazado?.ok === false && rechazado.error.includes("desactivado"));
  comprobar("y dice que no hay otro intento y dónde anotarlo",
    rechazado?.definitivo === true && rechazado.error.endsWith("Si lo enviaste, anótalo en Centro 360."), rechazado?.error);
  const pendientes = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  comprobar("y deja de estar pendiente", pendientes?.pendientes?.length === 0);
}

// PortalAjeno conserva el intento para reintentar, con su caducidad original.
for (const plataforma of [undefined, "Twind"]) {
  conectar(dentroDeOchoHoras);
  await pedirSubida({ tab: { id: 7 } });
  const pendienteOriginal = structuredClone(entregaDe("enviosPendientes", 7, ACREDITACION)[1]);
  estadoDeLaSubida = 409;
  problemaDeLaSubida = {
    title: "Acreditacion.PortalAjeno",
    detail: plataforma ? `Este documento debe subirse en la Plataforma CAE ${plataforma}.` : "Este documento es de otra plataforma CAE.",
  };
  const rechazado = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("PortalAjeno no es definitivo: la página deja reintentar", rechazado?.ok === false && rechazado.definitivo === false);
  comprobar("PortalAjeno muestra el detalle completo de la Plataforma CAE",
    rechazado?.ok === false && rechazado.error === problemaDeLaSubida.detail);
  comprobar("PortalAjeno mantiene el pendiente sin renovar los 30 min",
    JSON.stringify(entregaDe("enviosPendientes", 7, ACREDITACION)[1]) === JSON.stringify(pendienteOriginal));
  estadoDeLaSubida = 200;
  const reintentado = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("PortalAjeno permite confirmar al reintentar", reintentado?.ok === true);
}

for (const estado of [409, 200]) {
  conectar(dentroDeOchoHoras);
  await pedirSubida({ tab: { id: 7 } });
  const antes = JSON.stringify(entregaDe("enviosPendientes", 7, ACREDITACION));
  estadoDeLaSubida = estado;
  lecturaCortada = true;
  const fallo = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  lecturaCortada = false;
  comprobar(`lectura cortada del ${estado} conserva el intento y la caducidad`,
    fallo?.ok === false && fallo.definitivo === false
      && JSON.stringify(entregaDe("enviosPendientes", 7, ACREDITACION)) === antes);
  estadoDeLaSubida = 200;
  const reintento = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar(`se recupera la confirmación del ${estado} interrumpido`, reintento?.puedeDeshacer === true);
}

// Cualquier otro 409 (título por defecto, otro código, sin título o con cuerpo que no es JSON) sigue borrando el pendiente.
for (const problema of [{ title: "Conflict", detail: "Este conector está desactivado temporalmente." },
                        { title: "Acreditacion.ConectorInactivo", detail: "Conector apagado." },
                        { detail: "Sin título." }, null]) {
  conectar(dentroDeOchoHoras);
  await pedirSubida({ tab: { id: 7 } });
  estadoDeLaSubida = 409;
  problemaDeLaSubida = problema;
  await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  const pendientes = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  comprobar(`un 409 distinto de PortalAjeno (${problema === null ? "cuerpo no JSON" : problema.title ?? "sin título"}) sigue borrando el pendiente`,
    pendientes?.pendientes?.length === 0);
  estadoDeLaSubida = 200;
  problemaDeLaSubida = { detail: "Este conector está desactivado temporalmente." };
}

// Ni lo ya validado (no falta nada) ni lo rechazado sin versión nueva (falta la versión) piden anotarlo en Centro 360.
for (const [title, detail] of [["Acreditacion.YaValidada", "Este documento ya consta como validado en TALVEG."],
                               ["Acreditacion.RechazadaSinVersionNueva", "Sube antes una versión nueva del documento."]]) {
  conectar(dentroDeOchoHoras);
  await pedirSubida({ tab: { id: 7 } });
  estadoDeLaSubida = 409;
  problemaDeLaSubida = { title, detail };
  const rechazo = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar(`${title} dice solo su motivo`, rechazo?.definitivo === true && rechazo.error === detail, rechazo?.error);
  estadoDeLaSubida = 200;
  problemaDeLaSubida = { detail: "Este conector está desactivado temporalmente." };
}

// Un 404 elimina el pendiente incluso si el cuerpo lleva el título PortalAjeno.
{
  conectar(dentroDeOchoHoras);
  await pedirSubida({ tab: { id: 7 } });
  estadoDeLaSubida = 404;
  await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  const pendientes = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  comprobar("un 404 sigue borrando el pendiente", pendientes?.pendientes?.length === 0);
  estadoDeLaSubida = 200;
  problemaDeLaSubida = { detail: "Este conector está desactivado temporalmente." };
}

// El «Desconectar» que pide la persona (popup) borra lo pendiente: no se ofrece a quien conecte después.
{
  conectar(dentroDeOchoHoras);
  await pedirSubida({ tab: { id: 7 } });
  entregas.length = 0;
  await mensaje("desconectar", {});
  const avisos = entregas.filter((e) => e.accion === "conexionCambiada");
  comprobar("y avisa a las pestañas de que quiten su barra",
    avisos.length > 0 && avisos.every((e) => e.enviosBorrados === true), JSON.stringify(avisos));
  const pendientes = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  comprobar("el «Desconectar» del popup borra lo pendiente", pendientes?.pendientes?.length === 0, JSON.stringify(pendientes));
}

// Vuelve a conectar SIN vaciar storage.session: conectar() empieza de cero, y aquí importa lo que sobrevive.
function reconectar() {
  Object.assign(almacen, { hydraUrl: "https://staging.talveg.es", token: "token-inventado-para-el-arnes", expiraEnUtc: dentroDeOchoHoras });
}
const MINUTO = 60 * 1000;

// Lo pendiente caduca a los 30 min: pasado ese tiempo ni se ofrece ni se anota.
{
  conectar(dentroDeOchoHoras);
  llamadas.length = 0;
  desfaseMs = 0;
  await pedirSubida({ tab: { id: 7 } });
  desfaseMs = 29 * MINUTO;
  const aLos29 = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  comprobar("a los 29 min sigue pendiente", aLos29?.pendientes?.length === 1, JSON.stringify(aLos29));
  desfaseMs = 30 * MINUTO + 1000;
  const aLos30 = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  comprobar("pasados 30 min ya no se ofrece", aLos30?.pendientes?.length === 0, JSON.stringify(aLos30));
  const tarde = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("y confirmarlo tarde no anota nada", tarde?.ok === false && postsDeSubida().length === 0);
  desfaseMs = 0;
}

// El «Deshacer» solo vale 15 s desde la confirmación.
{
  conectar(dentroDeOchoHoras);
  llamadas.length = 0;
  desfaseMs = 0;
  await pedirSubida({ tab: { id: 7 } });
  await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  desfaseMs = 16 * 1000;
  const tarde = await mensaje("deshacerEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("pasados 15 s ya no se deshace desde la extensión", tarde?.ok === false && postsDeDeshacer().length === 0,
    JSON.stringify(tarde));
  comprobar("y remite a Centro 360", tarde?.error?.includes("Centro 360"));

  desfaseMs = 0;
  llamadas.length = 0;
  await pedirSubida({ tab: { id: 7 } });
  await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  desfaseMs = 14 * 1000;
  const aTiempo = await mensaje("deshacerEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("a los 14 s sí se deshace", aTiempo?.ok === true && postsDeDeshacer().length === 1);
  desfaseMs = 0;
}

// Otra pestaña no deshace lo que se confirmó en la 7.
{
  conectar(dentroDeOchoHoras);
  llamadas.length = 0;
  await pedirSubida({ tab: { id: 7 } });
  await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  const ajena = await mensaje("deshacerEnvio", { tab: { id: 8 } }, { acreditacionId: ACREDITACION });
  comprobar("otra pestaña no puede deshacer lo confirmado en la 7", ajena?.ok === false && postsDeDeshacer().length === 0);
  const sinPestana = await mensaje("deshacerEnvio", {}, { acreditacionId: ACREDITACION });
  comprobar("sin pestaña (popup) no se deshace", sinPestana?.ok === false && postsDeDeshacer().length === 0);
  const propia = await mensaje("deshacerEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("la pestaña 7 sí lo deshace", propia?.ok === true && postsDeDeshacer().length === 1);
}

// Cerrar una pestaña olvida lo suyo, y solo lo suyo.
{
  conectar(dentroDeOchoHoras);
  llamadas.length = 0;
  await pedirSubida({ tab: { id: 7 } });
  await pedirSubida({ tab: { id: 9 } });
  comprobar("precondición: el arnés recoge el oyente de tabs.onRemoved", typeof alCerrarPestana === "function");
  await alCerrarPestana?.(7);
  const de7 = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  const de9 = await mensaje("obtenerEnviosPendientes", { tab: { id: 9 } });
  comprobar("al cerrar la pestaña 7 se olvida lo pendiente en ella", de7?.pendientes?.length === 0, JSON.stringify(de7));
  comprobar("y la 9 conserva lo suyo", de9?.pendientes?.length === 1, JSON.stringify(de9));

  await mensaje("confirmarEnvio", { tab: { id: 9 } }, { acreditacionId: ACREDITACION });
  await alCerrarPestana?.(9);
  const deshacerCerrada = await mensaje("deshacerEnvio", { tab: { id: 9 } }, { acreditacionId: ACREDITACION });
  comprobar("ni se deshace lo confirmado en una pestaña ya cerrada", deshacerCerrada?.ok === false && postsDeDeshacer().length === 0);
}

// La desconexión automática (401 o las 8 h cumplidas) conserva lo pendiente para reintentarlo al volver a conectar.
{
  conectar(dentroDeOchoHoras);
  llamadas.length = 0;
  await pedirSubida({ tab: { id: 7 } });
  estadoDeLaSubida = 401;
  const con401 = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  estadoDeLaSubida = 200;
  comprobar("con un 401 no se anota y se desconecta", con401?.ok === false && !almacen.token, JSON.stringify(con401));
  reconectar();
  const trasEl401 = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  comprobar("tras el 401 sigue pendiente", trasEl401?.pendientes?.length === 1, JSON.stringify(trasEl401));
  const reintento = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("y al volver a conectar se confirma", reintento?.ok === true);

  await pedirSubida({ tab: { id: 7 } });
  almacen.expiraEnUtc = ayer;
  const caducada = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  comprobar("con la conexión de 8 h caducada no se anota", caducada?.ok === false && !almacen.token);
  reconectar();
  const trasCaducar = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  comprobar("y lo pendiente sobrevive a la caducidad", trasCaducar?.pendientes?.length === 1, JSON.stringify(trasCaducar));
}

// Dos mensajes a la vez no se pisan: cada uno lee y escribe el mapa entero, y sin la cola el segundo resucitaría
// lo que borró el primero.
{
  conectar(dentroDeOchoHoras);
  await pedirSubida({ tab: { id: 7 } });
  await pedirSubida({ tab: { id: 9 } });
  await Promise.all([
    mensaje("descartarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION }),
    mensaje("descartarEnvio", { tab: { id: 9 } }, { acreditacionId: ACREDITACION }),
  ]);
  const de7 = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  const de9 = await mensaje("obtenerEnviosPendientes", { tab: { id: 9 } });
  comprobar("dos descartes a la vez borran los dos", de7?.pendientes?.length === 0 && de9?.pendientes?.length === 0,
    `${JSON.stringify(de7)} · ${JSON.stringify(de9)}`);
}

// PLATAFORMA CORRECTA. Un documento de una Plataforma CAE no entra en el portal
// de otra: el popup lista todo, así que la puerta de subirDocumento es la que
// cuenta; al confirmar «Lo he enviado», el servidor recibe el host de la pestaña.
{
  conectar(dentroDeOchoHoras);
  const sinEntregas = () => !entregas.some((e) => e.accion === "inyectarArchivo");
  const pedir = async (remitente, extra) => {
    entregas.length = 0; llamadas.length = 0;
    return pedirSubida(remitente, extra);
  };

  // Control: en el portal de su Plataforma (subdominio) se pone el archivo.
  const propio = await pedir({ tab: { id: 7 }, url: "https://acme.nalandaglobal.com/subir?x=1" });
  comprobar("en el portal de su plataforma (subdominio) se pone el archivo",
    propio?.ok === true && !sinEntregas(), JSON.stringify(propio));

  // La confirmación declara al servidor el host de ESA pestaña, no uno que mande el mensaje.
  const confirmado = await mensaje("confirmarEnvio", { tab: { id: 7 }, url: "https://acme.nalandaglobal.com/otra/ruta" },
    { acreditacionId: ACREDITACION, dominioPortal: "app.dokify.net" });
  const cuerpoConfirmado = JSON.parse(postsDeSubida().at(-1)?.cuerpo ?? "{}");
  comprobar("«Lo he enviado» declara al servidor el host de la pestaña",
    confirmado?.ok === true && cuerpoConfirmado.dominioPortal === "acme.nalandaglobal.com", JSON.stringify(cuerpoConfirmado));

  // Panel: la URL del remitente manda aunque otra pestaña esté activa.
  const ajenoPanel = await pedir({ tab: { id: 7 }, url: "https://app.dokify.net/subir" });
  comprobar("desde el panel de otra plataforma NO se pone el archivo",
    ajenoPanel?.ok === false && ajenoPanel.error.includes("otra plataforma"), JSON.stringify(ajenoPanel));
  comprobar("y no entrega ningún archivo al formulario", sinEntregas());
  const sinPendiente = await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } });
  comprobar("ni deja nada pendiente de confirmar", sinPendiente?.pendientes?.length === 0, JSON.stringify(sinPendiente));

  // Popup: sin pestaña propia, se pregunta por la pestaña activa.
  pestanaActiva = 55;
  urlsDePestanas[55] = "https://app.dokify.net/subir";
  const ajenoPopup = await pedir({});
  comprobar("desde el popup, con la pestaña activa en otra plataforma, NO se pone el archivo",
    ajenoPopup?.ok === false && sinEntregas());
  urlsDePestanas[55] = "https://app.nalandaglobal.com/";
  const propioPopup = await pedir({});
  comprobar("desde el popup, en el portal de su plataforma, sí", propioPopup?.ok === true, JSON.stringify(propioPopup));
  delete urlsDePestanas[55];
  await mensaje("descartarEnvio", { tab: { id: 55 } }, { acreditacionId: ACREDITACION });

  // El sufijo exige el punto: «notnalandaglobal.com» no es un subdominio.
  const parecido = await pedir({ tab: { id: 7 }, url: "https://notnalandaglobal.com/" });
  comprobar("un host que solo acaba igual (sin punto) NO cuenta", parecido?.ok === false && sinEntregas());

  // Catálogo sin dominios para el Proveedor: no se puede saber, no se pone.
  dominiosDelProveedor = [];
  const sinDominios = await pedir({ tab: { id: 7 }, url: "https://app.nalandaglobal.com/" });
  comprobar("sin dominios del proveedor en la lista, no se pone el archivo", sinDominios?.ok === false && sinEntregas());
  dominiosDelProveedor = ["nalandaglobal.com"];

  // Dominios compartidos con otro Proveedor. Twind posee app.twind.io y ctaima.com (catálogo real); un segundo
  // Proveedor, CTAIMA, también tiene ctaima.com. Con empate el popup no puede elegir, y desde el panel solo se
  // sigue si la persona eligió justo el Proveedor del documento.
  dominiosDelProveedor = ["app.twind.io", "ctaima.com"];
  solapadosDelProveedor = [{ proveedorPlataformaCaeId: "c-1", nombre: "CTAIMA", dominios: ["ctaima.com"] }];
  const sinElegir = await pedir({ tab: { id: 7 }, url: "https://ctaima.com/subir" });
  comprobar("portal empatado entre dos Proveedores y sin elección: no se pone el archivo y se nombra a los dos",
    sinElegir?.ok === false && sinEntregas() && sinElegir.error.includes("Twind") && sinElegir.error.includes("CTAIMA"), JSON.stringify(sinElegir));
  const eligeOtro = await pedir({ tab: { id: 7 }, url: "https://ctaima.com/subir" }, { proveedorElegidoId: "c-1" });
  comprobar("si la persona eligió el OTRO Proveedor, tampoco se pone", eligeOtro?.ok === false && sinEntregas(), JSON.stringify(eligeOtro));
  const eligeBien = await pedir({ tab: { id: 7 }, url: "https://ctaima.com/subir" }, { proveedorElegidoId: "t-1" });
  comprobar("si eligió el Proveedor del documento, sí se pone", eligeBien?.ok === true && !sinEntregas(), JSON.stringify(eligeBien));
  const sinEmpate = await pedir({ tab: { id: 7 }, url: "https://app.twind.io/" });
  comprobar("en app.twind.io no hay empate: se pone sin preguntar", sinEmpate?.ok === true && !sinEntregas(), JSON.stringify(sinEmpate));
  await mensaje("descartarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });

  // Gana el dominio más largo: otro Proveedor con un subdominio propio se queda con ese portal.
  dominiosDelProveedor = ["nalandaglobal.com"];
  solapadosDelProveedor = [{ proveedorPlataformaCaeId: "p-1", nombre: "Propio", dominios: ["app.nalandaglobal.com"] }];
  const pierde = await pedir({ tab: { id: 7 }, url: "https://app.nalandaglobal.com/" });
  comprobar("si otro Proveedor casa con un dominio más largo, el documento no se pone", pierde?.ok === false && sinEntregas(), JSON.stringify(pierde));
  const gana = await pedir({ tab: { id: 7 }, url: "https://otro.nalandaglobal.com/" });
  comprobar("pero en el resto de subdominios sigue valiendo el dominio general", gana?.ok === true && !sinEntregas(), JSON.stringify(gana));
  solapadosDelProveedor = [];
  await mensaje("descartarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  dominiosDelProveedor = ["nalandaglobal.com"];
  // Pestaña sin URL legible: no se pone.
  urlsDePestanas[7] = "about:blank";
  const sinHost = await pedir({ tab: { id: 7 } });
  comprobar("si no hay host legible en la pestaña, no se pone el archivo", sinHost?.ok === false && sinEntregas());
  delete urlsDePestanas[7];
}
// El mismo documento puesto dos veces: la pregunta del primer intento no responde por el segundo.
{
  conectar(dentroDeOchoHoras);
  await pedirSubida({ tab: { id: 7 } });
  const primero = (await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } })).pendientes[0].intento;
  await pedirSubida({ tab: { id: 7 } });
  const segundo = (await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } })).pendientes[0].intento;
  comprobar("cada vez que se pone el documento es un intento distinto", Boolean(primero) && primero !== segundo);
  const antes = postsDeSubida().length;
  const viejo = await mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION, intento: primero });
  comprobar("«Lo he enviado» de un intento anterior no anota nada",
    viejo?.ok === false && viejo.definitivo === true && postsDeSubida().length === antes, JSON.stringify(viejo));
  await mensaje("descartarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION, intento: primero });
  const quedan = (await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } })).pendientes;
  comprobar("ni «No lo he enviado» de ese intento borra el último", quedan.length === 1 && quedan[0].intento === segundo);
}

// Una respuesta que llega tarde, con el documento ya puesto otra vez, no se lleva la entrega nueva.
for (const estado of [409, 200]) {
  conectar(dentroDeOchoHoras);
  await pedirSubida({ tab: { id: 7 } });
  estadoDeLaSubida = estado;
  const fetchDeSiempre = globalThis.fetch;
  let soltar;
  globalThis.fetch = async (url, opciones) => {
    const respuesta = await fetchDeSiempre(url, opciones);
    if (String(url).endsWith("/subida")) await new Promise((resolver) => (soltar = resolver));
    return respuesta;
  };
  const lenta = mensaje("confirmarEnvio", { tab: { id: 7 } }, { acreditacionId: ACREDITACION });
  while (!soltar) await new Promise((resolver) => setTimeout(resolver, 1));
  await pedirSubida({ tab: { id: 7 } });
  soltar();
  await lenta;
  globalThis.fetch = fetchDeSiempre;
  const quedan = (await mensaje("obtenerEnviosPendientes", { tab: { id: 7 } })).pendientes;
  comprobar(`un ${estado} que llega tarde no borra la entrega posterior`, quedan.length === 1, JSON.stringify(quedan));
  estadoDeLaSubida = 200;
}

// --- Tabla de casos: todo va atado a la entrega, no al documento ni a la pestaña -----------
{
  const pestana = (id) => ({ tab: { id } });
  const entregar = async (id, version) => {
    versionDeLaLista = version;
    await pedirSubida(pestana(id));
    return (await mensaje("obtenerEnviosPendientes", pestana(id))).pendientes[0]?.intento;
  };
  const confirmar = async (id, intento, cambio) => {
    cambioDelServidor = cambio;
    return mensaje("confirmarEnvio", pestana(id), { acreditacionId: ACREDITACION, intento });
  };
  const deshacer = (id, intento) => mensaje("deshacerEnvio", pestana(id), { acreditacionId: ACREDITACION, intento });
  const cuerpo = (llamada) => JSON.parse(llamada?.cuerpo ?? "{}");

  // Dos versiones en la misma pestaña, cada una con su recibo.
  conectar(dentroDeOchoHoras);
  const v1 = await entregar(80, "version-1");
  await confirmar(80, v1, "cambio-1");
  comprobar("la versión 1 se anota con su versión", cuerpo(postsDeSubida().at(-1)).version === "version-1");
  const v2 = await entregar(80, "version-2");
  await confirmar(80, v2, "cambio-2");
  comprobar("la versión 2 se anota con la suya", cuerpo(postsDeSubida().at(-1)).version === "version-2");
  await deshacer(80, v1);
  comprobar("«Deshacer» de la versión 1 usa su recibo", cuerpo(postsDeDeshacer().at(-1)).cambioId === "cambio-1");
  await deshacer(80, v2);
  comprobar("«Deshacer» de la versión 2 usa el suyo", cuerpo(postsDeDeshacer().at(-1)).cambioId === "cambio-2");
  const usados = postsDeDeshacer().length;
  await deshacer(80, v2);
  comprobar("un recibo no sirve dos veces", postsDeDeshacer().length === usados);

  // La versión 2 se anota y la 1 queda sin contestar: el «Deshacer» de la 2 no toca nada de la 1.
  conectar(dentroDeOchoHoras);
  const ordenDe = async (id) => (await mensaje("obtenerEnviosPendientes", pestana(id))).pendientes[0]?.orden;
  const sinContestar = await entregar(81, "version-1");
  const ordenAnterior = await ordenDe(81);
  const posterior = await entregar(81, "version-2");
  const ordenPosterior = await ordenDe(81);
  comprobar("cada entrega lleva un orden mayor que la anterior", ordenPosterior > ordenAnterior, `${ordenAnterior} ${ordenPosterior}`);
  await confirmar(81, posterior, "cambio-2");
  comprobar("la entrega posterior se anota con su versión, no con la de la sustituida",
    cuerpo(postsDeSubida().at(-1)).version === "version-2");
  const antesDeLaVieja = postsDeSubida().length;
  await confirmar(81, sinContestar, "cambio-1");
  comprobar("la pregunta sustituida ya no anota nada", postsDeSubida().length === antesDeLaVieja);

  // Dos pestañas: cada una responde solo por lo suyo.
  conectar(dentroDeOchoHoras);
  const enA = await entregar(82, "version-a");
  const enB = await entregar(83, "version-b");
  const antes = postsDeSubida().length;
  await confirmar(83, enA, "cambio-a");
  comprobar("la pregunta de una pestaña no se contesta desde otra", postsDeSubida().length === antes);
  await confirmar(82, enA, "cambio-a");
  await confirmar(83, enB, "cambio-b");
  comprobar("cada pestaña anota su versión",
    postsDeSubida().slice(antes).map((l) => cuerpo(l).version).join() === "version-a,version-b");

  // Recargar la página vuelve a pedir la lista: es la misma entrega.
  conectar(dentroDeOchoHoras);
  const unica = await entregar(84, "version-1");
  const trasRecargar = (await mensaje("obtenerEnviosPendientes", pestana(84))).pendientes;
  comprobar("al recargar se pregunta por la misma entrega", trasRecargar.length === 1 && trasRecargar[0].intento === unica);

  // Cambio de Plataforma CAE entre ponerlo y contestar: decide el servidor, y es definitivo.
  estadoDeLaSubida = 409;
  problemaDeLaSubida = { title: "Concurrencia.Conflicto", detail: "Ha cambiado desde que se puso." };
  const rechazado = await confirmar(84, unica, "cambio-x");
  comprobar("un 409 cierra la entrega", rechazado?.definitivo === true
    && (await mensaje("obtenerEnviosPendientes", pestana(84))).pendientes.length === 0, JSON.stringify(rechazado));
  estadoDeLaSubida = 200;

  // Caducada: no se anota y se dice dónde hacerlo.
  const caduca = await entregar(85, "version-1");
  almacen.enviosPendientes["85"][caduca].caducaEn = Date.now() - 1;
  const antesDeCaducar = postsDeSubida().length;
  const tarde = await confirmar(85, caduca, "cambio-x");
  comprobar("una entrega caducada no anota y remite a Centro 360",
    tarde?.definitivo === true && tarde.error.includes("Centro 360") && postsDeSubida().length === antesDeCaducar, JSON.stringify(tarde));
  versionDeLaLista = undefined;
  cambioDelServidor = undefined;
}

// --- La página se recarga con «Lo he enviado» en camino ------------------------------------
{
  const pestana = { tab: { id: 90 } };
  const yaValidado = { title: "Acreditacion.YaValidada", detail: "Ya consta como validado." };
  const retenerSubida = () => {
    const deSiempre = globalThis.fetch;
    const retenida = {};
    globalThis.fetch = async (url, opciones) => {
      const respuesta = await deSiempre(url, opciones);
      if (String(url).endsWith("/subida")) await new Promise((resolver) => (retenida.soltar = resolver));
      return respuesta;
    };
    retenida.llegar = async () => {
      while (!retenida.soltar) await new Promise((resolver) => setTimeout(resolver, 1));
    };
    retenida.restaurar = () => (globalThis.fetch = deSiempre);
    return retenida;
  };
  for (const [nombre, estado] of [["anotado", 200], ["ya validado", 409]]) {
    for (const [boton, accion] of [["Lo he enviado", "confirmarEnvio"], ["No lo he enviado", "descartarEnvio"]]) {
      conectar(dentroDeOchoHoras);
      estadoDeLaSubida = estado;
      problemaDeLaSubida = yaValidado;
      await pedirSubida(pestana);
      const intento = (await mensaje("obtenerEnviosPendientes", pestana)).pendientes[0].intento;
      const antes = postsDeSubida().length;
      const retenida = retenerSubida();
      const primera = mensaje("confirmarEnvio", pestana, { intento });
      await retenida.llegar();
      const otra = mensaje(accion, pestana, { intento });
      await new Promise((resolver) => setTimeout(resolver, 5));
      retenida.soltar();
      const [real, repetida] = await Promise.all([primera, otra]);
      retenida.restaurar();
      const dicho = accion === "descartarEnvio" ? repetida.yaResuelto : repetida;
      comprobar(`recargada, «${boton}» dice lo que pasó (${nombre}) con un solo POST`,
        JSON.stringify(dicho) === JSON.stringify(real) && postsDeSubida().length === antes + 1, JSON.stringify(repetida));
      const luego = await mensaje(accion, pestana, { intento });
      comprobar(`y pulsado después de la respuesta, también (${boton}, ${nombre})`,
        JSON.stringify(accion === "descartarEnvio" ? luego.yaResuelto : luego) === JSON.stringify(real)
        && postsDeSubida().length === antes + 1, JSON.stringify(luego));
    }
  }
  estadoDeLaSubida = 200;

  // La página anterior descartó la entrega antes de que la recargada intentara confirmarla.
  {
    conectar(dentroDeOchoHoras);
    await pedirSubida(pestana);
    const intento = (await mensaje("obtenerEnviosPendientes", pestana)).pendientes[0].intento;
    const antes = postsDeSubida().length;
    const [descarte, tardia] = await Promise.all([
      mensaje("descartarEnvio", pestana, { intento }),
      mensaje("confirmarEnvio", pestana, { intento }),
    ]);
    comprobar("si se descarta primero, la confirmación simultánea no anota la subida",
      descarte.ok && !descarte.yaResuelto && tardia.ok === false && tardia.definitivo
        && postsDeSubida().length === antes, JSON.stringify({ descarte, tardia }));
  }

  // La versión enviada ya se había renovado: no se pide anotar la nueva a mano.
  {
    conectar(dentroDeOchoHoras);
    estadoDeLaSubida = 409;
    problemaDeLaSubida = { title: "Documento.EnHistorial", detail: "Lo que enviaste es la versión anterior." };
    await pedirSubida(pestana);
    const intento = (await mensaje("obtenerEnviosPendientes", pestana)).pendientes[0].intento;
    const rechazo = await mensaje("confirmarEnvio", pestana, { intento });
    comprobar("con la versión renovada no se pide anotar en Centro 360",
      rechazo?.definitivo === true && rechazo.error === "Lo que enviaste es la versión anterior.", JSON.stringify(rechazo));
    estadoDeLaSubida = 200;
  }

  // Deshecho: lo que se pulse después en otra copia de la pregunta no dice «anotado».
  for (const accion of ["confirmarEnvio", "descartarEnvio"]) {
    conectar(dentroDeOchoHoras);
    await pedirSubida(pestana);
    const intento = (await mensaje("obtenerEnviosPendientes", pestana)).pendientes[0].intento;
    await mensaje("confirmarEnvio", pestana, { intento });
    const deshecho = await mensaje("deshacerEnvio", pestana, { intento });
    const antes = postsDeSubida().length;
    const luego = await mensaje(accion, pestana, { intento });
    const dicho = accion === "descartarEnvio" ? luego.yaResuelto : luego;
    comprobar(`tras deshacer, ${accion} no dice que está anotado`,
      deshecho?.ok === true && dicho?.ok === false && dicho.definitivo === true && dicho.error.includes("Lo deshiciste")
      && postsDeSubida().length === antes, JSON.stringify(luego));
  }
  // Sin recibo (ya caducado) no se ofrece «Deshacer».
  {
    conectar(dentroDeOchoHoras);
    await pedirSubida(pestana);
    const intento = (await mensaje("obtenerEnviosPendientes", pestana)).pendientes[0].intento;
    await mensaje("confirmarEnvio", pestana, { intento });
    almacen.enviosConfirmados["90"][intento].caducaEn = Date.now() - 1;
    const luego = await mensaje("confirmarEnvio", pestana, { intento });
    comprobar("con el recibo caducado se dice anotado sin ofrecer «Deshacer»",
      luego?.ok === true && luego.puedeDeshacer === false, JSON.stringify(luego));
  }

  // Desconectar mientras la página aún acusa la entrega tampoco repone la selección.
  conectar(dentroDeOchoHoras);
  const enviar = chrome.tabs.sendMessage;
  const recibida = Promise.withResolvers();
  const acuse = Promise.withResolvers();
  chrome.tabs.sendMessage = async (id, mensaje) => {
    if (mensaje.accion !== "inyectarArchivo") return enviar(id, mensaje);
    recibida.resolve();
    return acuse.promise;
  };
  const entrega = pedirSubida(pestana);
  await recibida.promise;
  await mensaje("desconectar", {});
  acuse.resolve({ ok: true });
  const despues = await entrega;
  chrome.tabs.sendMessage = enviar;
  comprobar("el acuse tardío no repone el pendiente al desconectar",
    despues?.ok === false && !(await mensaje("obtenerEnviosPendientes", pestana)).pendientes.length);

  // Desconectar con la respuesta en camino no deja nada de la conexión anterior.
  conectar(dentroDeOchoHoras);
  await pedirSubida(pestana);
  const intento = (await mensaje("obtenerEnviosPendientes", pestana)).pendientes[0].intento;
  const retenida = retenerSubida();
  const enCamino = mensaje("confirmarEnvio", pestana, { intento });
  await retenida.llegar();
  await mensaje("desconectar", {});
  retenida.soltar();
  await enCamino;
  retenida.restaurar();
  comprobar("desconectar con la respuesta en camino no deja recibo ni resultado",
    !almacen.enviosConfirmados?.["90"] && !almacen.enviosResueltos?.["90"] && !almacen.enviosPendientes?.["90"], JSON.stringify(almacen));

  // La lista lleva un orden creciente: es lo que dice a la página cuál es la entrega posterior.
  conectar(dentroDeOchoHoras);
  const orden = async () => {
    await pedirSubida(pestana);
    return (await mensaje("obtenerEnviosPendientes", pestana)).pendientes[0].orden;
  };
  const uno = await orden();
  const dos = await orden();
  comprobar("cada entrega lleva un orden mayor que la anterior", Number.isInteger(uno) && dos > uno, `${uno} ${dos}`);
}

console.log(`\n${fallos === 0 ? "todo en verde" : `${fallos} fallos`}.\n`);
console.log(`${total} comprobaciones ejecutadas.`);
process.exit(fallos > 0 ? 1 : 0);
