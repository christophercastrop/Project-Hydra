// Arnés para extension/content.js sin navegador.
//
// Por qué existe: la extensión no tiene pruebas automáticas en CI (hueco
// declarado en la PR #771), y lo que se comprueba aquí NO es cosmética — es la
// regla que decide dónde acaba un documento en un formulario CAE de varias
// filas. Equivocarse ahí no da error: el portal acepta el archivo y lo acredita
// contra otro requisito.
//
// Se ejecuta con:  node <este guion> <ruta a content.js>
//
// Se simula lo justo del DOM para que el fichero cargue y se le puedan lanzar
// eventos. Cada simulación es una hipótesis sobre el navegador real, así que
// el último caso es un CONTROL POSITIVO: comprueba que el arnés es capaz de
// ver una inyección de verdad. Sin él, un arnés roto daría todo verde.

import { readFileSync } from "node:fs";

const ruta = process.argv[2];
if (!ruta) {
  console.error("Uso: node comprobar-content-extension.mjs <ruta a content.js>");
  process.exit(2);
}

let fallos = 0;
let pasadas = 0;

function comprobar(nombre, condicion, detalle = "") {
  if (condicion) {
    pasadas++;
    console.log(`  ok   ${nombre}`);
  } else {
    fallos++;
    console.log(`  FALLA ${nombre}${detalle ? ` — ${detalle}` : ""}`);
  }
}

// --- DOM simulado ---------------------------------------------------------

class NodoSimulado {
  constructor(etiqueta) {
    this.etiqueta = etiqueta;
    this.hijos = [];
    this.oyentes = {};
    this.classList = { add: () => {}, remove: () => {} };
    this.textContent = "";
    this.className = "";
    this.hidden = false;
    this.disabled = false;
    this.isConnected = true;
  }

  appendChild(n) { this.hijos.push(n); n.padre = this; return n; }
  append(...ns) { for (const n of ns) this.appendChild(n); }
  after() {}
  remove() {
    this.isConnected = false;
    if (!this.padre) return;
    this.padre.hijos = this.padre.hijos.filter((h) => h !== this);
    this.padre = null;
  }
  replaceChildren() { this.hijos = []; }
  addEventListener(tipo, fn) { (this.oyentes[tipo] ??= []).push(fn); }
  removeEventListener() {}
  // El panel vive en un Shadow DOM cerrado, así que su contenido NO cuelga de
  // `hijos`: cuelga de la raíz de sombra. La primera versión de este simulado
  // devolvía un nodo suelto y la búsqueda no encontraba nada — un falso
  // negativo del arnés, no del producto.
  attachShadow() { return (this.sombra = new NodoSimulado("#shadow")); }
  dispatchEvent() { return true; }

  // Busca en profundidad el primer nodo cuyo textContent case.
  buscarPorTexto(texto) {
    if (this.textContent === texto) return this;
    for (const hijo of [...this.hijos, ...(this.sombra ? [this.sombra] : [])]) {
      const encontrado = hijo.buscarPorTexto?.(texto);
      if (encontrado) return encontrado;
    }
    return null;
  }
}

class InputArchivoSimulado extends NodoSimulado {
  constructor(nombre) {
    super("input");
    this.type = "file";
    this.nombre = nombre;
    this.files = null;
    this.clicsRecibidos = 0;
    this.eventosDespachados = [];
  }

  click() {
    this.clicsRecibidos++;
    // Reentrada real del navegador: input.click() vuelve a disparar el
    // manejador de click en captura. Sin esto, «Buscar en mi equipo» parecería
    // funcionar aunque el paso libre estuviera mal implementado.
    lanzarClic(this);
  }

  dispatchEvent(evento) {
    this.eventosDespachados.push(evento.type);
    return true;
  }
}

const oyentesDocumento = {};
const documentoSimulado = {
  addEventListener: (tipo, fn) => ((oyentesDocumento[tipo] ??= []).push(fn)),
  removeEventListener: () => {},
  createElement: (etiqueta) => new NodoSimulado(etiqueta),
  documentElement: new NodoSimulado("html"),
};

let respuestaDeListarPendientes = { ok: true, proveedores: [] };
let respuestaDeSubirDocumento = { ok: true };
let respuestaDeObtenerConexion = { conectado: false };
let respuestaDeEnviosPendientes = { ok: true, pendientes: [] };
let respuestaDeConfirmarEnvio = { ok: true, puedeDeshacer: true };
let respuestaDeDeshacerEnvio = { ok: true };
const mensajesEnviados = [];
let manejadorDeMensajes = null;

const chromeSimulado = {
  runtime: {
    sendMessage: async (mensaje) => {
      mensajesEnviados.push(mensaje);
      if (mensaje.accion === "obtenerConexion") return respuestaDeObtenerConexion;
      if (mensaje.accion === "listarPendientes") return respuestaDeListarPendientes;
      if (mensaje.accion === "subirDocumento") return respuestaDeSubirDocumento;
      if (mensaje.accion === "obtenerEnviosPendientes") return respuestaDeEnviosPendientes;
      if (mensaje.accion === "confirmarEnvio") return respuestaDeConfirmarEnvio;
      if (mensaje.accion === "descartarEnvio") return { ok: true };
      if (mensaje.accion === "deshacerEnvio") return respuestaDeDeshacerEnvio;
      return { ok: false, error: "acción no simulada" };
    },
    onMessage: { addListener: (fn) => (manejadorDeMensajes = fn) },
  },
};

class DataTransferSimulado {
  constructor() { this.items = { add: (a) => (this.archivo = a) }; }
  get files() { return [this.archivo]; }
}

function lanzarClic(objetivo) {
  const evento = {
    type: "click",
    target: objetivo,
    prevenido: false,
    preventDefault() { this.prevenido = true; },
    stopPropagation() {},
  };
  for (const fn of oyentesDocumento.click ?? []) fn(evento);
  return evento;
}

// Cada bloque que recarga content.js parte de un documento nuevo. Sin esto, los
// paneles de los casos anteriores seguían colgados de `documentElement` y
// `buscarPorTexto` devolvía el botón del panel VIEJO —cuyo closure apunta a otro
// campo—, de modo que el reenvío del clic parecía roto. Es la misma trampa que
// el selector posicional del E2E: no falla por ausencia, encuentra otra cosa.
function reiniciarDom() {
  for (const k of Object.keys(oyentesDocumento)) delete oyentesDocumento[k];
  documentoSimulado.documentElement = new NodoSimulado("html");
}

function responder() {
  let respuesta;
  return {
    enviar: (r) => (respuesta = r),
    leer: () => respuesta,
  };
}

async function reposar() {
  // Deja correr las promesas pendientes del fichero bajo prueba.
  for (let i = 0; i < 20; i++) await Promise.resolve();
}

// --- Carga ----------------------------------------------------------------

// content.js lee `location.hostname` (el host de la pestaña) al listar. En Node no
// existe `location`; se simula global y modificable por caso.
const locationSimulada = { hostname: "app.nalandaglobal.com" };
globalThis.location = locationSimulada;

const fuente = readFileSync(ruta, "utf8");
const cargar = new Function(
  "document", "chrome", "HTMLInputElement", "DataTransfer", "File", "atob", "Event", "console",
  fuente
);

cargar(
  documentoSimulado,
  chromeSimulado,
  InputArchivoSimulado,
  DataTransferSimulado,
  class FileSimulado { constructor(partes, nombre, opciones) { this.name = nombre; this.type = opciones?.type; } },
  (s) => Buffer.from(s, "base64").toString("binary"),
  class EventoSimulado { constructor(tipo) { this.type = tipo; } },
  { log: () => {}, warn: () => {} }
);

await reposar();

console.log(`\ncontent.js — ${ruta}\n`);

// --- Casos ----------------------------------------------------------------

// 1. Sin conexión no se toca nada: el explorador del sistema se abre como
//    siempre. Interceptar sin tener documentos que ofrecer sería estorbar.
{
  const campo = new InputArchivoSimulado("sin-conexion");
  const evento = lanzarClic(campo);
  comprobar("sin conexión, el clic NO se intercepta", evento.prevenido === false);
}

// 2. Con conexión sí se intercepta: ahí está el panel en vez del explorador.
manejadorDeMensajes({ accion: "conexionCambiada", conectado: true }, null, () => {});
await reposar();

let campoPrincipal;
{
  campoPrincipal = new InputArchivoSimulado("principal");
  const evento = lanzarClic(campoPrincipal);
  await reposar();
  comprobar("con conexión, el clic se intercepta", evento.prevenido === true);
  comprobar(
    "se piden los documentos pendientes al interceptar",
    mensajesEnviados.some((m) => m.accion === "listarPendientes")
  );
}

// 3. La inyección va al campo que se pulsó, no al primero de la página.
{
  const otroCampo = new InputArchivoSimulado("otro");
  lanzarClic(otroCampo); // el último pulsado pasa a ser este
  await reposar();

  const fijar = (campoId) => {
    const reserva = responder();
    manejadorDeMensajes({ accion: "fijarCampo", campoId }, null, reserva.enviar);
    comprobar("se fija el campo antes de descargar", reserva.leer()?.ok === true);
  };
  const inyectar = async (campoId) => {
    const respuesta = responder();
    manejadorDeMensajes(
      { accion: "inyectarArchivo", campoId, hostEsperado: locationSimulada.hostname, base64: Buffer.from("hola").toString("base64"), nombreArchivo: "a.pdf", tipoMime: "application/pdf" },
      null, respuesta.enviar);
    await new Promise(resolve => setTimeout(resolve, 5));
    return respuesta;
  };
  fijar("caducada");
  let pregunta;
  globalThis.window = { confirm: aviso => { pregunta = aviso; return false; } };
  const preguntar = campoId => {
    const respuesta = responder();
    manejadorDeMensajes({ accion: "confirmarCaducidad", campoId, hostEsperado: locationSimulada.hostname,
      nombreArchivo: "copia.pdf", caducadaEl: "2026-01-02" }, null, respuesta.enviar);
    return respuesta.leer()?.confirmada;
  };
  comprobar("no pide confirmar si ya cambió el campo", preguntar("otro") === false && !pregunta);
  comprobar("el aviso identifica el PDF y el vencimiento y respeta cancelar",
    preguntar("caducada") === false && pregunta?.includes("copia.pdf") && pregunta.includes("02/01/2026"));
  const revisarFirma = (campoId, hostEsperado) => {
    const respuesta = responder();
    manejadorDeMensajes({ accion: "confirmarFirma", campoId, hostEsperado,
      nombreArchivo: "alta.pdf", avisoFirma: "Hay varias firmas." }, null, respuesta.enviar);
    return respuesta.leer()?.confirmada;
  };
  comprobar("el aviso de firma explica la duda y admite cancelar",
    revisarFirma("caducada", locationSimulada.hostname) === false && pregunta.includes("alta.pdf") && pregunta.includes("varias firmas"));
  window.confirm = () => true;
  comprobar("una firma solo se confirma en el campo y el portal originales",
    revisarFirma("otro", locationSimulada.hostname) === false && revisarFirma("caducada", "otro.es") === false &&
    revisarFirma("caducada", locationSimulada.hostname) === true);
  comprobar("permite confirmar esa copia en ese campo", preguntar("caducada") === true);
  delete globalThis.window;

  fijar("primera");
  const r = await inyectar("primera");

  comprobar("la inyección responde ok", r.leer()?.ok === true, JSON.stringify(r.leer()));
  comprobar("el archivo va al campo pulsado", otroCampo.files !== null);
  comprobar("y NO al primero de la página", campoPrincipal.files === null);

  fijar("en-vuelo");
  const nuevo = new InputArchivoSimulado("otro-requisito");
  lanzarClic(nuevo);
  const tardia = await inyectar("en-vuelo");
  comprobar("un cambio de campo durante la descarga nunca redirige el PDF",
    tardia.leer()?.ok === false && nuevo.files === null);

  for (const evento of ["input", "change"]) {
    fijar("antes-de-elegir");
    const manual = { name: "elegido-en-el-equipo.pdf" };
    nuevo.files = [manual];
    for (const fn of oyentesDocumento[evento] ?? []) fn({ target: nuevo });
    const demorada = await inyectar("antes-de-elegir");
    comprobar(`una elección manual en el mismo campo (${evento}) prevalece sobre la descarga anterior`,
      demorada.leer()?.ok === false && nuevo.files[0] === manual);
  }

  for (const evento of ["input", "change"]) {
    const descarta = new InputArchivoSimulado("retirada");
    descarta.dispatchEvent = e => {
      if (e.type === evento) queueMicrotask(() => { descarta.files = []; });
      return true;
    };
    lanzarClic(descarta);
    fijar(evento);
    const retirada = await inyectar(evento);
    comprobar(`no anuncia éxito si el portal retira el archivo tras ${evento}`, retirada.leer()?.ok === false);
    comprobar(`advierte de una posible subida automática tras ${evento}`,
      retirada.leer()?.error.includes("si el portal ya ha recibido el archivo antes de volver a subirlo"));
  }

  // La pestaña navegó a otro portal tras comprobar la Plataforma CAE: no se inyecta.
  const ajeno = new InputArchivoSimulado("campo-de-otro-portal");
  lanzarClic(ajeno);
  await reposar();
  const rAjeno = responder();
  manejadorDeMensajes(
    { accion: "inyectarArchivo", hostEsperado: "portal-anterior.test", base64: Buffer.from("hola").toString("base64"), nombreArchivo: "a.pdf", tipoMime: "application/pdf" },
    null,
    rAjeno.enviar
  );
  comprobar("si el host de la pestaña ya no es el comprobado, no se inyecta",
    rAjeno.leer()?.ok === false && ajeno.files === null && rAjeno.leer().error.includes("ha cambiado de portal"), JSON.stringify(rAjeno.leer()));
  const rSinHost = responder();
  manejadorDeMensajes(
    { accion: "inyectarArchivo", base64: Buffer.from("hola").toString("base64"), nombreArchivo: "a.pdf", tipoMime: "application/pdf" },
    null,
    rSinHost.enviar
  );
  comprobar("y sin hostEsperado tampoco (falla cerrado)", rSinHost.leer()?.ok === false && ajeno.files === null, JSON.stringify(rSinHost.leer()));
}

// 4. EL CASO QUE MOTIVÓ EL CAMBIO. Sin ningún campo pulsado no se adivina:
//    antes se caía al primer input[type=file] del DOM en silencio.
{
  // Se recarga el fichero para partir de cero, que es el estado real de una
  // pestaña recién abierta.
  reiniciarDom();

  cargar(
    documentoSimulado, chromeSimulado, InputArchivoSimulado, DataTransferSimulado,
    class { constructor(p, n, o) { this.name = n; this.type = o?.type; } },
    (s) => Buffer.from(s, "base64").toString("binary"),
    class { constructor(t) { this.type = t; } },
    { log: () => {}, warn: () => {} }
  );
  await reposar();

  const huerfano = new InputArchivoSimulado("nadie-lo-pulso");
  const r = responder();
  manejadorDeMensajes(
    { accion: "inyectarArchivo", hostEsperado: locationSimulada.hostname, base64: Buffer.from("hola").toString("base64"), nombreArchivo: "a.pdf", tipoMime: "application/pdf" },
    null,
    r.enviar
  );

  comprobar("sin campo pulsado, la inyección FALLA", r.leer()?.ok === false);
  comprobar(
    "y lo dice en vez de adivinar",
    typeof r.leer()?.error === "string" && r.leer().error.includes("Pulsa primero")
  );
  comprobar("ningún campo recibe el archivo por descarte", huerfano.files === null);
}

// 5. La salida: tras «Buscar en mi equipo» el clic reenviado NO se intercepta,
//    o la extensión se convertiría en un secuestro del campo de archivo.
{
  reiniciarDom();
  cargar(
    documentoSimulado, chromeSimulado, InputArchivoSimulado, DataTransferSimulado,
    class { constructor(p, n, o) { this.name = n; this.type = o?.type; } },
    (s) => Buffer.from(s, "base64").toString("binary"),
    class { constructor(t) { this.type = t; } },
    { log: () => {}, warn: () => {} }
  );
  await reposar(); // que la consulta de arranque aterrice ANTES del aviso
  manejadorDeMensajes({ accion: "conexionCambiada", conectado: true }, null, () => {});
  await reposar();

  const campo = new InputArchivoSimulado("con-salida");
  const primero = lanzarClic(campo);
  await reposar();
  comprobar("el primer clic se intercepta", primero.prevenido === true);

  // Se busca el botón dentro del panel y se pulsa, igual que haría el Gestor.
  const botonEquipo = documentoSimulado.documentElement.buscarPorTexto("Buscar en mi equipo");
  comprobar("el panel ofrece «Buscar en mi equipo»", botonEquipo !== null);

  if (botonEquipo) {
    const clicsAntes = campo.clicsRecibidos;
    botonEquipo.oyentes.click[0]();
    comprobar("reenvía el clic al campo", campo.clicsRecibidos === clicsAntes + 1);

    // El clic reenviado pasó por el manejador (InputArchivoSimulado.click lo
    // relanza). Si el paso libre no funcionara, se habría vuelto a prevenir y
    // habríamos abierto otro panel en vez del explorador.
    comprobar(
      "el reenvío deja paso: no reabre el panel",
      documentoSimulado.documentElement.buscarPorTexto("Buscar en mi equipo") === null
    );

    const trasLaSalida = lanzarClic(campo);
    comprobar(
      "el siguiente clic vuelve a interceptarse (el paso libre se gasta una sola vez)",
      trasLaSalida.prevenido === true
    );
  }
}

// 5-bis. LA CARRERA QUE ENCONTRÓ ESTE ARNÉS. El content script consulta la
//    conexión al inyectarse, y esa respuesta tarda. Si el Gestor conecta la
//    extensión mientras la consulta viaja, el aviso llega primero y la respuesta
//    vieja —pedida antes de conectar— aterriza después diciendo "no conectado".
//    Sin sello de generación, la pestaña se quedaba dormida sin decir nada.
{
  reiniciarDom();

  // La respuesta de arranque se retiene a propósito para poder soltarla DESPUÉS
  // del aviso, que es el orden que rompía el estado.
  let soltarLaRespuestaDeArranque;
  const respuestaRetenida = new Promise((r) => (soltarLaRespuestaDeArranque = r));
  const sendMessageOriginal = chromeSimulado.runtime.sendMessage;
  chromeSimulado.runtime.sendMessage = async (mensaje) => {
    if (mensaje.accion === "obtenerConexion") {
      await respuestaRetenida;
      return { conectado: false };
    }
    return sendMessageOriginal(mensaje);
  };

  cargar(
    documentoSimulado, chromeSimulado, InputArchivoSimulado, DataTransferSimulado,
    class { constructor(p, n, o) { this.name = n; this.type = o?.type; } },
    (s) => Buffer.from(s, "base64").toString("binary"),
    class { constructor(t) { this.type = t; } },
    { log: () => {}, warn: () => {} }
  );

  manejadorDeMensajes({ accion: "conexionCambiada", conectado: true }, null, () => {});
  soltarLaRespuestaDeArranque();
  await reposar();

  const campo = new InputArchivoSimulado("tras-la-carrera");
  const evento = lanzarClic(campo);
  comprobar(
    "la respuesta tardía de arranque NO pisa el aviso de conexión",
    evento.prevenido === true
  );

  chromeSimulado.runtime.sendMessage = sendMessageOriginal;
}

// 5-ter. La conexión se cae con el panel DELANTE. Cerrarlo sería lo cómodo y
//    lo peor: el clic que lo abrió ya se gastó, así que el Gestor CAE se
//    quedaría mirando un campo que no reacciona, sin panel y sin explorador.
{
  reiniciarDom();
  cargar(
    documentoSimulado, chromeSimulado, InputArchivoSimulado, DataTransferSimulado,
    class { constructor(p, n, o) { this.name = n; this.type = o?.type; } },
    (s) => Buffer.from(s, "base64").toString("binary"),
    class { constructor(t) { this.type = t; } },
    { log: () => {}, warn: () => {} }
  );
  await reposar();
  manejadorDeMensajes({ accion: "conexionCambiada", conectado: true }, null, () => {});
  await reposar();

  const campo = new InputArchivoSimulado("conexion-perdida");
  lanzarClic(campo);
  await reposar();
  comprobar(
    "precondición: el panel está abierto",
    documentoSimulado.documentElement.buscarPorTexto("Buscar en mi equipo") !== null
  );

  manejadorDeMensajes({ accion: "conexionCambiada", conectado: false }, null, () => {});
  await reposar();

  comprobar(
    "al perder la conexión, el panel NO se cierra",
    documentoSimulado.documentElement.buscarPorTexto("Buscar en mi equipo") !== null
  );

  const raiz = documentoSimulado.documentElement;
  const textos = [];
  (function recoger(n) {
    if (n.textContent) textos.push(n.textContent);
    for (const h of [...n.hijos, ...(n.sombra ? [n.sombra] : [])]) recoger(h);
  })(raiz);
  comprobar(
    "y dice que se perdió la conexión",
    textos.some((x) => x.includes("Se perdió la conexión con TALVEG"))
  );

  // Con la conexión caída, el siguiente clic ya no se intercepta.
  const otro = new InputArchivoSimulado("tras-la-caida");
  comprobar("y a partir de ahí no se intercepta nada", lanzarClic(otro).prevenido === false);
}

// 5-quater. La lista llega TARDE, después de caerse la conexión. Pintarla
//    encima del aviso devolvería al Gestor CAE unos botones que ya no pueden
//    terminar ninguna subida. Segundo P2 de Codex sobre este incremento.
{
  reiniciarDom();

  let soltarLaLista;
  const listaRetenida = new Promise((r) => (soltarLaLista = r));
  const sendMessageOriginal = chromeSimulado.runtime.sendMessage;
  chromeSimulado.runtime.sendMessage = async (mensaje) => {
    if (mensaje.accion === "listarPendientes") {
      await listaRetenida;
      return {
        ok: true,
        proveedores: [
          {
            proveedorNombre: "Plataforma CAE de prueba",
            proveedorActivo: true,
            clientes: [
              {
                clienteNombre: "Cliente empresarial inventado",
                documentos: [
                  {
                    documentoId: "d1",
                    acreditacionId: "a1",
                    tipoDocumentoNombre: "Reconocimiento medico",
                    propietarioNombre: "Trabajador inventado",
                    estado: "Pendiente",
                  },
                ],
              },
            ],
          },
        ],
      };
    }
    return sendMessageOriginal(mensaje);
  };

  cargar(
    documentoSimulado, chromeSimulado, InputArchivoSimulado, DataTransferSimulado,
    class { constructor(p, n, o) { this.name = n; this.type = o?.type; } },
    (s) => Buffer.from(s, "base64").toString("binary"),
    class { constructor(t) { this.type = t; } },
    { log: () => {}, warn: () => {} }
  );
  await reposar();
  manejadorDeMensajes({ accion: "conexionCambiada", conectado: true }, null, () => {});
  await reposar();

  const campo = new InputArchivoSimulado("lista-tardia");
  lanzarClic(campo);           // abre el panel; la lista queda en vuelo
  await reposar();

  manejadorDeMensajes({ accion: "conexionCambiada", conectado: false }, null, () => {});
  await reposar();
  soltarLaLista();             // ahora sí llega, tarde
  await reposar();

  const textos = [];
  (function recoger(n) {
    if (n.textContent) textos.push(n.textContent);
    for (const h of [...n.hijos, ...(n.sombra ? [n.sombra] : [])]) recoger(h);
  })(documentoSimulado.documentElement);

  comprobar(
    "la lista que llega tarde NO borra el aviso de conexión perdida",
    textos.some((x) => x.includes("Se perdió la conexión con TALVEG"))
  );
  comprobar(
    "y no deja botones de subida que ya no pueden funcionar",
    !textos.includes("Poner aquí")
  );

  chromeSimulado.runtime.sendMessage = sendMessageOriginal;
}

// 5-quinquies. El token vence con la pestaña abierta y nadie haciendo nada. El
//    vencimiento no produce ningún evento por su cuenta, así que la pestaña
//    tiene que apagarse sola. Tercer P2 de Codex sobre este incremento.
{
  reiniciarDom();
  cargar(
    documentoSimulado, chromeSimulado, InputArchivoSimulado, DataTransferSimulado,
    class { constructor(p, n, o) { this.name = n; this.type = o?.type; } },
    (s) => Buffer.from(s, "base64").toString("binary"),
    class { constructor(t) { this.type = t; } },
    { log: () => {}, warn: () => {} }
  );
  await reposar();

  // Dos mensajes en vez de uno, y a propósito. El primero da una hora lejana
  // para que la comprobación de "todavía no ha caducado" no compita con el
  // reloj: con un margen corto, una pausa del proceso —recolección de basura,
  // una máquina compartida— hace caducar el token antes de que se lance el
  // clic, y el arnés acusa al producto de algo que ha provocado él. Ocurrió:
  // 30 ms bastaban en esta máquina y fallaban en el runner de CI.
  manejadorDeMensajes(
    { accion: "conexionCambiada", conectado: true, expiraEnUtc: new Date(Date.now() + 60_000).toISOString() },
    null,
    () => {}
  );
  await reposar();

  const antes = new InputArchivoSimulado("antes-de-caducar");
  comprobar("antes de la hora, el clic se intercepta", lanzarClic(antes).prevenido === true);

  // El segundo reprograma el reloj a una hora inminente. Aquí la espera larga
  // no estorba: una vez caducado, el estado ya no vuelve solo, así que esperar
  // de más solo refuerza la medición.
  manejadorDeMensajes(
    { accion: "conexionCambiada", conectado: true, expiraEnUtc: new Date(Date.now() + 5).toISOString() },
    null,
    () => {}
  );
  await new Promise((r) => setTimeout(r, 250));

  const despues = new InputArchivoSimulado("despues-de-caducar");
  comprobar(
    "pasada la hora, el clic ya NO se intercepta aunque nadie haya pedido nada",
    lanzarClic(despues).prevenido === false
  );
}

// 5-sexies. PLATAFORMA CORRECTA. El panel solo ofrece los documentos del
//    Proveedor cuyo dominio casa con el host de la pestaña; el resto se cuenta
//    («N de otras plataformas») pero no se ofrece. Antes se mezclaban todos los
//    Proveedores, y un documento de una Plataforma CAE se podía poner en otra.
{
  const documento = (id, tipo) => ({
    documentoId: id, acreditacionId: `a-${id}`, tipoDocumentoNombre: tipo,
    propietarioNombre: "Trabajador inventado", estado: "PendienteDeSubir",
  });
  const proveedor = (nombre, dominios, documentos) => ({
    proveedorNombre: nombre, proveedorActivo: true, dominios,
    clientes: [{ clienteNombre: "Cliente empresarial inventado", documentos }],
  });

  const textosDelPanel = () => {
    const textos = [];
    (function recoger(n) {
      if (n.textContent) textos.push(n.textContent);
      for (const h of [...n.hijos, ...(n.sombra ? [n.sombra] : [])]) recoger(h);
    })(documentoSimulado.documentElement);
    return textos;
  };

  async function abrirPanelEn(host, proveedores) {
    reiniciarDom();
    locationSimulada.hostname = host;
    respuestaDeListarPendientes = { ok: true, proveedores };
    cargar(
      documentoSimulado, chromeSimulado, InputArchivoSimulado, DataTransferSimulado,
      class { constructor(p, n, o) { this.name = n; this.type = o?.type; } },
      (s) => Buffer.from(s, "base64").toString("binary"),
      class { constructor(t) { this.type = t; } },
      { log: () => {}, warn: () => {} }
    );
    await reposar();
    manejadorDeMensajes({ accion: "conexionCambiada", conectado: true }, null, () => {});
    await reposar();
    lanzarClic(new InputArchivoSimulado("campo-plataforma"));
    await reposar();
    return textosDelPanel();
  }

  const lista = () => [
    proveedor("Nalanda", ["nalandaglobal.com"], [documento("n1", "Certificado Nalanda"), documento("n2", "Seguro Nalanda")]),
    proveedor("Dokify", ["dokify.net"], [documento("d1", "Certificado Dokify")]),
  ];

  let textos = await abrirPanelEn("app.dokify.net", lista());
  comprobar("en el portal de Dokify se ofrece el documento de Dokify",
    textos.some((x) => x.includes("Certificado Dokify")));
  comprobar("y NO los de Nalanda",
    !textos.some((x) => x.includes("Nalanda —") || x.includes("Certificado Nalanda") || x.includes("Seguro Nalanda")));
  comprobar("y dice cuántos son de otras plataformas",
    textos.some((x) => x.startsWith("2 de otras plataformas")), JSON.stringify(textos));

  textos = await abrirPanelEn("nalandaglobal.com", lista());
  comprobar("en el dominio exacto de Nalanda se ofrecen sus dos documentos",
    textos.some((x) => x.includes("Certificado Nalanda")) && textos.some((x) => x.includes("Seguro Nalanda")));
  comprobar("sin el de Dokify, contado como de otra plataforma",
    !textos.some((x) => x.includes("Certificado Dokify")) && textos.some((x) => x.startsWith("1 de otras plataformas")));

  textos = await abrirPanelEn("notnalandaglobal.com", lista());
  comprobar("un host que solo acaba igual (sin punto) no es subdominio: nada se ofrece",
    !textos.includes("Poner aquí") && textos.some((x) => x.startsWith("3 de otras plataformas")), JSON.stringify(textos));
  comprobar("y el panel lo explica en vez de decir que no hay nada pendiente",
    textos.some((x) => x.includes("a esta plataforma")));

  textos = await abrirPanelEn("app.nalandaglobal.com", [
    { ...proveedor("Nalanda", undefined, [documento("n1", "Certificado Nalanda")]) },
  ]);
  comprobar("un Proveedor sin dominios en la respuesta no se ofrece en ningún portal",
    !textos.includes("Poner aquí") && textos.some((x) => x.startsWith("1 de otras plataformas")), JSON.stringify(textos));

  textos = await abrirPanelEn("APP.Dokify.NET", lista());
  comprobar("la comparación no distingue mayúsculas", textos.includes("Poner aquí"));

  // Un documento rechazado antes se avisa en su fila (comportamiento de main que la fusión con E1 no debe perder).
  textos = await abrirPanelEn("app.dokify.net", [
    proveedor("Dokify", ["dokify.net"], [
      { ...documento("d2", "Seguro Dokify"), estado: "Rechazada" },
      documento("d3", "Certificado Dokify"),
    ]),
  ]);
  comprobar("un documento rechazado antes lo dice en su fila",
    textos.includes("Trabajador inventado — Seguro Dokify (rechazada antes)"), JSON.stringify(textos));
  comprobar("y uno pendiente normal no lleva el aviso",
    textos.includes("Trabajador inventado — Certificado Dokify"), JSON.stringify(textos));

  // El mismo documento puede ir a dos Centros: cada fila dice el suyo, y el canal si llega.
  textos = await abrirPanelEn("app.dokify.net", [
    proveedor("Dokify", ["dokify.net"], [
      { ...documento("c1", "Certificado Dokify"), centroNombre: "Planta Norte", canalNombre: null },
      { ...documento("c2", "Certificado Dokify"), centroNombre: "Planta Sur", canalNombre: "Obras" },
    ]),
  ]);
  comprobar("cada fila dice a qué Centro va",
    textos.includes("Trabajador inventado — Certificado Dokify (Planta Norte)")
      && textos.includes("Trabajador inventado — Certificado Dokify (Planta Sur · Obras)"), JSON.stringify(textos));

  // --- Dominios compartidos: gana el más largo y, con empate, se pregunta ---------------------------
  // Sembrados (ProveedorPlataformaCaeSeedData): Twind posee app.twind.io y ctaima.com; Sabentis y Quirón
  // Prevención comparten quironprevencion.com a propósito (el único empate real de hoy).
  // «CTAIMA» (también dueño de ctaima.com) es sintético: el segundo Proveedor que el piloto podría dar de
  // alta sobre el mismo dominio; no está sembrado, pero la regla tiene que cubrirlo.
  const ID = { twind: "t-1", ctaima: "c-1", sabentis: "s-1", quiron: "q-1", dokify: "d-1", ecoordina: "e-1", ctaimaLegacy: "l-1" };
  const real = (id, nombre, dominios, solapados, documentos) => ({
    ...proveedor(nombre, dominios, documentos), proveedorPlataformaCaeId: id,
    proveedoresSolapados: solapados.map(([otroId, otroNombre, otrosDominios]) =>
      ({ proveedorPlataformaCaeId: otroId, nombre: otroNombre, dominios: otrosDominios })),
  });
  const twind = () => real(ID.twind, "Twind", ["app.twind.io", "ctaima.com"], [[ID.ctaima, "CTAIMA", ["ctaima.com"]]],
    [{ ...documento("tw1", "Certificado Twind"), centroNombre: "Planta Norte", canalNombre: "Obras" }]);
  const ctaima = () => real(ID.ctaima, "CTAIMA", ["ctaima.com"], [[ID.twind, "Twind", ["app.twind.io", "ctaima.com"]]],
    [documento("ct1", "Certificado CTAIMA")]);
  const botonesEsEsta = () => {
    const botones = [];
    (function recoger(n) {
      if (n.textContent === "Es esta") botones.push(n);
      for (const h of [...n.hijos, ...(n.sombra ? [n.sombra] : [])]) recoger(h);
    })(documentoSimulado.documentElement);
    return botones;
  };
  const hayPonerAqui = (xs) => xs.includes("Poner aquí");

  // Tras `abrirPanelEn`, para poder elegir hace falta el mismo panel abierto: se vuelve a leer su texto.
  textos = await abrirPanelEn("ctaima.com", [twind(), ctaima()]);
  comprobar("Twind y CTAIMA sobre ctaima.com (mismo largo): no se ofrece ningún documento", !hayPonerAqui(textos), JSON.stringify(textos.slice(-6)));
  comprobar("y se pregunta nombrando a los dos Proveedores",
    textos.some((x) => x === "Twind") && textos.some((x) => x === "CTAIMA") && botonesEsEsta().length === 2);
  botonesEsEsta()[0].oyentes.click[0](); // «Es esta» de Twind
  await reposar();
  textos = textosDelPanel();
  comprobar("elegido Twind, solo se ofrece su documento", textos.some((x) => x.includes("Certificado Twind")) && !textos.some((x) => x.includes("Certificado CTAIMA")));
  comprobar("y el de CTAIMA se cuenta como de otra plataforma", textos.some((x) => x.startsWith("1 de otras plataformas")));
  documentoSimulado.documentElement.buscarPorTexto("Poner aquí").oyentes.click[0]();
  await reposar();
  const envio = mensajesEnviados.filter((m) => m.accion === "subirDocumento").at(-1);
  comprobar("el panel reserva el campo al pulsar Poner aquí", Boolean(envio?.campoId));
  comprobar("al poner el documento se manda a background qué Proveedor eligió la persona",
    envio?.proveedorElegidoId === ID.twind, JSON.stringify(envio));
  comprobar("el destino de la pregunta no lo pone la página", envio !== undefined && !("destino" in envio), JSON.stringify(envio));

  textos = await abrirPanelEn("ctaima.com", [twind(), ctaima()]);
  botonesEsEsta()[1].oyentes.click[0](); // «Es esta» de CTAIMA
  await reposar();
  textos = textosDelPanel();
  comprobar("elegido CTAIMA, el documento de Twind no se ofrece en ese portal",
    textos.some((x) => x.includes("Certificado CTAIMA")) && !textos.some((x) => x.includes("Certificado Twind")));

  textos = await abrirPanelEn("app.twind.io", [twind(), ctaima()]);
  comprobar("en app.twind.io solo casa Twind: se ofrece sin preguntar",
    hayPonerAqui(textos) && botonesEsEsta().length === 0 && textos.some((x) => x.includes("Certificado Twind")) && !textos.some((x) => x.includes("Certificado CTAIMA")));

  textos = await abrirPanelEn("quironprevencion.com", [
    real(ID.sabentis, "Sabentis", ["sabentis.com", "quironprevencion.com"], [[ID.quiron, "Quirón Prevención", ["quironprevencion.com"]]], [documento("sa1", "Certificado Sabentis")]),
  ]);
  comprobar("Sabentis y Quirón Prevención sobre quironprevencion.com: se pregunta aunque Quirón no tenga documentos",
    !hayPonerAqui(textos) && textos.includes("Sabentis") && textos.includes("Quirón Prevención"));

  textos = await abrirPanelEn("rrhh.sabentis.com", [
    real(ID.sabentis, "Sabentis", ["sabentis.com", "quironprevencion.com"], [[ID.quiron, "Quirón Prevención", ["quironprevencion.com"]]], [documento("sa1", "Certificado Sabentis")]),
  ]);
  comprobar("en sabentis.com solo casa Sabentis: sin pregunta", hayPonerAqui(textos) && botonesEsEsta().length === 0);

  // Gana el dominio más largo: el portal de un subdominio propio de otro Proveedor no es del genérico.
  const general = () => real("g-1", "General", ["ejemplo.test"], [["p-1", "Propio", ["app.ejemplo.test"]]], [documento("g1", "Certificado General")]);
  const propio = () => real("p-1", "Propio", ["app.ejemplo.test"], [["g-1", "General", ["ejemplo.test"]]], [documento("p1", "Certificado Propio")]);
  textos = await abrirPanelEn("app.ejemplo.test", [general(), propio()]);
  comprobar("gana el dominio más largo: solo el documento del Proveedor del subdominio, sin preguntar",
    textos.some((x) => x.includes("Certificado Propio")) && !textos.some((x) => x.includes("Certificado General")) && botonesEsEsta().length === 0,
    JSON.stringify(textos.slice(-5)));

  // El resto del piloto, con sus dominios reales, no se estorba entre sí.
  const solos = [
    real(ID.dokify, "Dokify", ["dokify.net"], [], [documento("dk1", "Certificado Dokify")]),
    real(ID.ecoordina, "e-coordina", ["e-coordina.es"], [], [documento("ec1", "Certificado e-coordina")]),
    real(ID.ctaimaLegacy, "CTAIMACAE (legacy)", ["ctaimacae.net"], [], [documento("cl1", "Certificado CTAIMACAE")]),
  ];
  for (const [host, esperado] of [["app.dokify.net", "Dokify"], ["acme.e-coordina.es", "e-coordina"], ["portal.ctaimacae.net", "CTAIMACAE"]]) {
    textos = await abrirPanelEn(host, solos);
    comprobar(`en ${host} solo se ofrece ${esperado}, sin preguntar`,
      textos.filter((x) => x.startsWith("Trabajador inventado — Certificado")).length === 1
        && textos.some((x) => x.includes(`Certificado ${esperado}`)) && botonesEsEsta().length === 0);
  }
  respuestaDeListarPendientes = { ok: true, proveedores: [] };
}

// 5b. «Lo he enviado» (E1): tras poner el archivo, la página pregunta, y solo la
//     respuesta de la persona manda la confirmación al service worker.
{
  respuestaDeEnviosPendientes = {
    ok: true,
    pendientes: [{ acreditacionId: "22222222-2222-2222-2222-222222222222", documento: "Reconocimiento médico", intento: "e-1" }],
  };
  mensajesEnviados.length = 0;
  const r = responder();
  manejadorDeMensajes({ accion: "pedirConfirmacionEnvio" }, {}, r.enviar);
  await reposar();

  const enviado = documentoSimulado.documentElement.buscarPorTexto("Lo he enviado");
  comprobar("la página pregunta «Lo he enviado» por lo puesto", enviado !== null);
  comprobar("y ofrece «No lo he enviado»", documentoSimulado.documentElement.buscarPorTexto("No lo he enviado") !== null);
  comprobar("sin pulsarlo, no se confirma nada", !mensajesEnviados.some((m) => m.accion === "confirmarEnvio"));

  for (const fn of enviado?.oyentes.click ?? []) fn();
  await reposar();
  const confirmacion = mensajesEnviados.find((m) => m.accion === "confirmarEnvio");
  comprobar("al pulsarlo se confirma esa acreditación", confirmacion?.intento === "e-1");
  comprobar("y se dice «Pendiente de validar» con «Deshacer»",
    documentoSimulado.documentElement.buscarPorTexto("Anotado en TALVEG: Pendiente de validar.") !== null
      && documentoSimulado.documentElement.buscarPorTexto("Deshacer") !== null);

  // «Deshacer» pulsado: pide al service worker deshacer ESA acreditación (el cambio y la versión los pone él) y
  // dice que volvió a estar como antes.
  const deshacer = documentoSimulado.documentElement.buscarPorTexto("Deshacer");
  for (const fn of deshacer?.oyentes.click ?? []) fn();
  await reposar();
  const peticionDeshacer = mensajesEnviados.find((m) => m.accion === "deshacerEnvio");
  comprobar("al pulsar «Deshacer» se pide deshacer esa acreditación",
    peticionDeshacer?.intento === "e-1"
      && peticionDeshacer.cambioId === undefined && peticionDeshacer.version === undefined, JSON.stringify(peticionDeshacer));
  comprobar("y se dice que vuelve a estar como antes",
    documentoSimulado.documentElement.buscarPorTexto("Deshecho: en TALVEG vuelve a estar como antes.") !== null);
  comprobar("el botón «Deshacer» desaparece tras usarlo", documentoSimulado.documentElement.buscarPorTexto("Deshacer") === null);

  // Si TALVEG no lo deshace (Centro 360 lo cambió después), se muestra su motivo, no un «Deshecho» falso.
  mensajesEnviados.length = 0;
  // Otra acreditación: la fila de la primera sigue mostrando «Deshecho» hasta que se va sola.
  respuestaDeEnviosPendientes = { ok: true, pendientes: [{ acreditacionId: "55555555-5555-5555-5555-555555555555", documento: "Formación PRL", intento: "e-2" }] };
  respuestaDeDeshacerEnvio = { ok: false, error: "El estado ya ha vuelto a cambiar: no se puede deshacer. Corrígelo desde Centro 360." };
  manejadorDeMensajes({ accion: "pedirConfirmacionEnvio" }, {}, () => {});
  await reposar();
  const enviadoOtraVez = documentoSimulado.documentElement.buscarPorTexto("Lo he enviado");
  for (const fn of enviadoOtraVez?.oyentes.click ?? []) fn();
  await reposar();
  for (const fn of documentoSimulado.documentElement.buscarPorTexto("Deshacer")?.oyentes.click ?? []) fn();
  await reposar();
  comprobar("si no se pudo deshacer, se muestra el motivo de TALVEG",
    documentoSimulado.documentElement.buscarPorTexto(respuestaDeDeshacerEnvio.error) !== null
      && mensajesEnviados.some((m) => m.accion === "deshacerEnvio" && m.intento === "e-2"));

  // TALVEG no lo acepta y ya no queda pendiente: motivo a la vista y ningún botón para repetirlo.
  respuestaDeEnviosPendientes = { ok: true, pendientes: [{ acreditacionId: "66666666-6666-6666-6666-666666666666", documento: "Entrega de EPI", intento: "e-3" }] };
  respuestaDeConfirmarEnvio = { ok: false, definitivo: true, error: "Este documento ya consta como validado en TALVEG." };
  manejadorDeMensajes({ accion: "pedirConfirmacionEnvio" }, {}, () => {});
  await reposar();
  for (const fn of documentoSimulado.documentElement.buscarPorTexto("Lo he enviado")?.oyentes.click ?? []) fn();
  await reposar();
  const avisoDefinitivo = `«Entrega de EPI»: ${respuestaDeConfirmarEnvio.error}`;
  comprobar("un rechazo definitivo dice de qué documento es y el motivo, y no ofrece repetirlo",
    documentoSimulado.documentElement.buscarPorTexto(avisoDefinitivo) !== null
      && documentoSimulado.documentElement.buscarPorTexto("Lo he enviado") === null);
  for (const fn of documentoSimulado.documentElement.buscarPorTexto("Cerrar")?.oyentes.click ?? []) fn();
  comprobar("y se queda hasta que la persona lo cierra",
    documentoSimulado.documentElement.buscarPorTexto(avisoDefinitivo) === null);

  const raiz = () => documentoSimulado.documentElement;
  const pulsar = (nodo) => { for (const fn of nodo?.oyentes.click ?? []) fn(); };
  const preguntaPor = (documento) => raiz().buscarPorTexto(
    `«${documento}» está puesto en el formulario. Revísalo y pulsa Enviar en la plataforma; el estado en TALVEG no cambia hasta que lo confirmes.`);
  const pedirConfirmacion = async () => {
    manejadorDeMensajes({ accion: "pedirConfirmacionEnvio" }, {}, () => {});
    await reposar();
  };

  // La misma acreditación se vuelve a poner con el aviso definitivo aún a la vista: tiene su propia pregunta.
  const REPETIDA = "77777777-7777-7777-7777-777777777777";
  respuestaDeEnviosPendientes = { ok: true, pendientes: [{ acreditacionId: REPETIDA, documento: "Seguro (Planta Norte)", intento: "e-4" }] };
  await pedirConfirmacion();
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  const avisoRepetida = `«Seguro (Planta Norte)»: ${respuestaDeConfirmarEnvio.error}`;
  const cerrarViejo = raiz().buscarPorTexto("Cerrar");
  comprobar("el aviso definitivo conserva el destino", raiz().buscarPorTexto(avisoRepetida) !== null);
  respuestaDeEnviosPendientes = { ok: true, pendientes: [{ acreditacionId: REPETIDA, documento: "Seguro (Planta Norte)", intento: "e-4b" }] };
  await pedirConfirmacion();
  comprobar("otra entrega de esa acreditación tiene su pregunta, sin borrar el resultado de la anterior",
    preguntaPor("Seguro (Planta Norte)") !== null && raiz().buscarPorTexto(avisoRepetida) !== null);
  pulsar(cerrarViejo);
  comprobar("y el «Cerrar» del aviso anterior no quita la pregunta nueva",
    preguntaPor("Seguro (Planta Norte)") !== null && raiz().buscarPorTexto(avisoRepetida) === null);

  // Una lista pedida antes del rechazo y recibida después no sustituye el aviso.
  const enviarDeSiempre = chromeSimulado.runtime.sendMessage;
  let soltarLista;
  const retenerLista = () => {
    const retenida = respuestaDeEnviosPendientes;
    chromeSimulado.runtime.sendMessage = (mensaje) => mensaje.accion === "obtenerEnviosPendientes"
      ? new Promise((resolver) => { soltarLista = () => resolver(retenida); })
      : enviarDeSiempre(mensaje);
  };
  retenerLista();
  await pedirConfirmacion();
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  soltarLista();
  await reposar();
  comprobar("una lista pedida antes del rechazo no quita el aviso", raiz().buscarPorTexto(avisoRepetida) !== null);
  chromeSimulado.runtime.sendMessage = enviarDeSiempre;

  // La conexión que caduca conserva la barra; el «Desconectar» del popup la vacía.
  respuestaDeEnviosPendientes = { ok: true, pendientes: [{ acreditacionId: "88888888-8888-8888-8888-888888888888", documento: "Formación (Planta Sur)", intento: "e-5" }] };
  await pedirConfirmacion();
  manejadorDeMensajes({ accion: "conexionCambiada", conectado: false, enviosBorrados: false }, {}, () => {});
  comprobar("si la conexión caduca, la barra se queda para reintentar", preguntaPor("Formación (Planta Sur)") !== null);
  retenerLista();
  await pedirConfirmacion();
  manejadorDeMensajes({ accion: "conexionCambiada", conectado: false, enviosBorrados: true }, {}, () => {});
  comprobar("«Desconectar» quita la barra entera, avisos incluidos",
    preguntaPor("Formación (Planta Sur)") === null && raiz().buscarPorTexto(avisoRepetida) === null);
  soltarLista();
  await reposar();
  comprobar("y una lista pedida antes no la vuelve a pintar", preguntaPor("Formación (Planta Sur)") === null);
  chromeSimulado.runtime.sendMessage = enviarDeSiempre;
  await pedirConfirmacion();
  comprobar("lo que se ponga después de volver a conectar sí se pregunta", preguntaPor("Formación (Planta Sur)") !== null);
  respuestaDeConfirmarEnvio = { ok: true, puedeDeshacer: true };
  respuestaDeDeshacerEnvio = { ok: true };
  respuestaDeEnviosPendientes = { ok: true, pendientes: [] };
}

// El documento se pone otra vez con la pregunta anterior a la vista: se cambia por la del último intento.
{
  const raiz = () => documentoSimulado.documentElement;
  const pulsar = (nodo) => { for (const fn of nodo?.oyentes.click ?? []) fn(); };
  const id = "99999999-9999-9999-9999-999999999999";
  const preguntar = async (intento) => {
    respuestaDeEnviosPendientes = { ok: true, pendientes: [{ acreditacionId: id, documento: "Carné de operador", intento }] };
    manejadorDeMensajes({ accion: "pedirConfirmacionEnvio" }, {}, () => {});
    await reposar();
  };
  const AVISO = "Has vuelto a poner este documento. Responde sobre este último envío; si el anterior lo enviaste, anótalo en Centro 360 antes de enviar este.";
  manejadorDeMensajes({ accion: "conexionCambiada", conectado: false, enviosBorrados: true }, {}, () => {});
  await preguntar("intento-1");
  const botonViejo = raiz().buscarPorTexto("Lo he enviado");
  comprobar("la primera pregunta no lleva aviso", raiz().buscarPorTexto(AVISO) === null);
  await preguntar("intento-2");
  comprobar("otro intento cambia la pregunta y lo dice",
    raiz().buscarPorTexto("Lo he enviado") !== botonViejo && raiz().buscarPorTexto(AVISO) !== null);
  mensajesEnviados.length = 0;
  respuestaDeConfirmarEnvio = { ok: true, puedeDeshacer: false };
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  comprobar("y se confirma con el intento de la pregunta que se ve",
    mensajesEnviados.find((m) => m.accion === "confirmarEnvio")?.intento === "intento-2");
}

// Volver a poner el documento con «Lo he enviado» sin responder, listas que llegan tarde y el intento de cada mensaje.
{
  const raiz = () => documentoSimulado.documentElement;
  const pulsar = (nodo) => { for (const fn of nodo?.oyentes.click ?? []) fn(); };
  const id = "abababab-abab-abab-abab-abababababab";
  const AVISO = "Has vuelto a poner este documento. Responde sobre este último envío; si el anterior lo enviaste, anótalo en Centro 360 antes de enviar este.";
  const AVISO_CORTO = "Has vuelto a poner este documento. Responde sobre este último envío.";
  const lista = (intento) => ({ ok: true, pendientes: [{ acreditacionId: id, documento: "Seguro RC", intento, orden: Number(intento.split("-")[1]) }] });
  const pedirConfirmacion = async () => {
    manejadorDeMensajes({ accion: "pedirConfirmacionEnvio" }, {}, () => {});
    await reposar();
  };
  const preguntar = async (intento) => { respuestaDeEnviosPendientes = lista(intento); await pedirConfirmacion(); };
  const vaciar = () => manejadorDeMensajes({ accion: "conexionCambiada", conectado: false, enviosBorrados: true }, {}, () => {});
  const enviarDeSiempre = chromeSimulado.runtime.sendMessage;
  const retener = (accion) => {
    const sueltas = [];
    chromeSimulado.runtime.sendMessage = (mensaje) => mensaje.accion === accion
      ? new Promise((resolver) => sueltas.push(resolver))
      : enviarDeSiempre(mensaje);
    return sueltas;
  };

  for (const [nombre, respuesta, esperado] of [
    ["un rechazo que pide anotarlo", { ok: false, definitivo: true, error: "Ya no vale. Si lo enviaste, anótalo en Centro 360." },
      "Envío anterior de «Seguro RC»: Ya no vale. Si lo enviaste, anótalo en Centro 360."],
    ["un rechazo que no se anota a mano", { ok: false, definitivo: true, error: "Ya consta como validado." },
      "Envío anterior de «Seguro RC»: Ya consta como validado."],
    ["un fallo de conexión", { ok: false, error: "Sin conexión." },
      "Envío anterior de «Seguro RC»: Sin conexión. Si lo enviaste, anótalo en Centro 360."],
    ["un envío anotado", { ok: true, puedeDeshacer: true },
      "Envío anterior de «Seguro RC»: anotado en TALVEG como Pendiente de validar."],
  ]) {
    vaciar();
    await preguntar("intento-1");
    const sueltas = retener("confirmarEnvio");
    pulsar(raiz().buscarPorTexto("Lo he enviado"));
    await preguntar("intento-2");
    comprobar(`con la anterior sin respuesta, la pregunta nueva sale sola (${nombre})`,
      raiz().buscarPorTexto(AVISO_CORTO) !== null && raiz().buscarPorTexto("Anotando…") === null);
    sueltas[0](respuesta);
    await reposar();
    comprobar(`${nombre} de la entrega anterior se ve, con la pregunta nueva`,
      raiz().buscarPorTexto(esperado) !== null && raiz().buscarPorTexto(AVISO_CORTO) !== null);
    if (respuesta.ok) {
      comprobar(`lo anotado de la anterior ofrece «Deshacer» sin tocar la pregunta nueva (${nombre})`,
        raiz().buscarPorTexto("Deshacer") !== null && raiz().buscarPorTexto("Lo he enviado") !== null);
    } else {
      pulsar(raiz().buscarPorTexto("Cerrar"));
      comprobar(`y «Cerrar» quita solo lo anterior (${nombre})`,
        raiz().buscarPorTexto(esperado) === null && raiz().buscarPorTexto("Lo he enviado") !== null);
    }
    chromeSimulado.runtime.sendMessage = enviarDeSiempre;
  }

  // Un «Deshacer» que falla se sigue viendo aunque el documento se vuelva a poner mientras tanto.
  vaciar();
  await preguntar("intento-1");
  respuestaDeConfirmarEnvio = { ok: true, puedeDeshacer: true };
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  const deshaciendo = retener("deshacerEnvio");
  pulsar(raiz().buscarPorTexto("Deshacer"));
  await preguntar("intento-2");
  deshaciendo[0]({ ok: false, error: "No se pudo deshacer." });
  await reposar();
  comprobar("el fallo de «Deshacer» de la entrega anterior no lo borra la nueva",
    raiz().buscarPorTexto("Envío anterior de «Seguro RC»: No se pudo deshacer.") !== null && raiz().buscarPorTexto("Lo he enviado") !== null);
  chromeSimulado.runtime.sendMessage = enviarDeSiempre;

  // Una pregunta ya contestada no vuelve aunque llegue tarde una lista vieja.
  vaciar();
  await preguntar("intento-1");
  respuestaDeConfirmarEnvio = { ok: false, definitivo: true, error: "Ya consta como validado." };
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  pulsar(raiz().buscarPorTexto("Cerrar"));
  await preguntar("intento-1");
  comprobar("una pregunta contestada no reaparece", raiz().buscarPorTexto("Lo he enviado") === null);

  // Se descarta la pregunta nueva con la anterior aún en curso: la barra no se lleva lo que falta por saber.
  vaciar();
  await preguntar("intento-1");
  const enCurso = retener("confirmarEnvio");
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await preguntar("intento-2");
  respuestaDeEnviosPendientes = { ok: true, pendientes: [] };
  const enseguida = globalThis.setTimeout;
  const plazos = [];
  globalThis.setTimeout = (fn) => plazos.push(fn);
  pulsar(raiz().buscarPorTexto("No lo he enviado"));
  await reposar();
  globalThis.setTimeout = enseguida;
  plazos.forEach((fn) => fn());
  enCurso[0]({ ok: false, error: "Sin conexión." });
  await reposar();
  comprobar("cerrar la pregunta nueva no se lleva la anterior en curso",
    raiz().buscarPorTexto("Envío anterior de «Seguro RC»: Sin conexión. Si lo enviaste, anótalo en Centro 360.") !== null);
  chromeSimulado.runtime.sendMessage = enviarDeSiempre;

  // Al descartar tras recargar, la confirmación de la página anterior puede seguir en curso.
  vaciar();
  await preguntar("intento-1");
  const descartes = retener("descartarEnvio");
  pulsar(raiz().buscarPorTexto("No lo he enviado"));
  comprobar("el descarte en curso no ofrece la acción contraria ni un segundo descarte",
    ["Lo he enviado", "No lo he enviado"].every(texto => {
      const boton = raiz().buscarPorTexto(texto);
      return !boton || boton.disabled;
    }));
  descartes[0]({ ok: false, error: "Sin conexión." });
  await reposar();
  comprobar("sin respuesta al descarte no se asegura que no se anotó nada",
    raiz().buscarPorTexto("De acuerdo, no hemos anotado nada.") === null
    && raiz().buscarPorTexto("«Seguro RC»: No se pudo comprobar el resultado. Revísalo en Centro 360.") !== null);
  chromeSimulado.runtime.sendMessage = enviarDeSiempre;

  // Página recargada: «No lo he enviado» sobre lo que ya se anotó enseña lo que pasó.
  vaciar();
  await preguntar("intento-1");
  chromeSimulado.runtime.sendMessage = (mensaje) => mensaje.accion === "descartarEnvio"
    ? Promise.resolve({ ok: true, yaResuelto: { ok: false, definitivo: true, error: "Ya consta como validado." } })
    : enviarDeSiempre(mensaje);
  pulsar(raiz().buscarPorTexto("No lo he enviado"));
  await reposar();
  comprobar("«No lo he enviado» no dice «no hemos anotado nada» si ya tenía respuesta",
    raiz().buscarPorTexto("«Seguro RC»: Ya consta como validado.") !== null
    && raiz().buscarPorTexto("De acuerdo, no hemos anotado nada.") === null);
  chromeSimulado.runtime.sendMessage = enviarDeSiempre;

  // Un fallo sin respuesta devuelve la fila a pregunta: una entrega nueva la sustituye.
  vaciar();
  await preguntar("intento-1");
  respuestaDeConfirmarEnvio = { ok: false, error: "Sin conexión." };
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  await preguntar("intento-2");
  comprobar("tras un fallo, la entrega nueva sustituye la pregunta anterior",
    raiz().buscarPorTexto("Sin conexión.") === null && raiz().buscarPorTexto(AVISO) !== null);

  // «Deshacer» para el plazo: la fila no se va antes de decir si se deshizo.
  vaciar();
  await preguntar("intento-1");
  respuestaDeConfirmarEnvio = { ok: true, puedeDeshacer: true };
  const relojDeSiempre = [globalThis.setTimeout, globalThis.clearTimeout];
  const vivos = new Map();
  globalThis.setTimeout = (fn) => { const id = vivos.size + 1; vivos.set(id, fn); return id; };
  globalThis.clearTimeout = (id) => vivos.delete(id);
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  const lentos = retener("deshacerEnvio");
  pulsar(raiz().buscarPorTexto("Deshacer"));
  [...vivos.values()].forEach((fn) => fn());
  [globalThis.setTimeout, globalThis.clearTimeout] = relojDeSiempre;
  lentos[0]({ ok: false, error: "No se pudo deshacer." });
  await reposar();
  comprobar("el plazo no se lleva la fila mientras se deshace", raiz().buscarPorTexto("No se pudo deshacer.") !== null);
  chromeSimulado.runtime.sendMessage = enviarDeSiempre;

  // Lo ya anotado y vuelto a poner es una pregunta normal, sin pedir que se anote nada.
  vaciar();
  respuestaDeConfirmarEnvio = { ok: true, puedeDeshacer: false };
  await preguntar("intento-1");
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  await preguntar("intento-2");
  comprobar("tras un envío ya anotado, la pregunta nueva no lleva aviso",
    raiz().buscarPorTexto("Lo he enviado") !== null && raiz().buscarPorTexto(AVISO) === null
      && raiz().buscarPorTexto(AVISO_CORTO) === null);

  vaciar();
  const listas = retener("obtenerEnviosPendientes");
  await pedirConfirmacion();
  await pedirConfirmacion();
  listas[1](lista("intento-2"));
  await reposar();
  const botonNuevo = raiz().buscarPorTexto("Lo he enviado");
  listas[0](lista("intento-1"));
  await reposar();
  comprobar("una lista pedida antes y recibida después no devuelve la pregunta anterior",
    raiz().buscarPorTexto("Lo he enviado") === botonNuevo);
  chromeSimulado.runtime.sendMessage = enviarDeSiempre;

  mensajesEnviados.length = 0;
  pulsar(raiz().buscarPorTexto("No lo he enviado"));
  await reposar();
  comprobar("«No lo he enviado» manda el intento de la pregunta que se ve",
    mensajesEnviados.find((m) => m.accion === "descartarEnvio")?.intento === "intento-2");
  comprobar("con el descarte confirmado se comunica que no se anotó nada",
    raiz().buscarPorTexto("De acuerdo, no hemos anotado nada.") !== null);

  // Un fallo sin respuesta de la entrega vigente devuelve los botones para reintentar.
  vaciar();
  await preguntar("intento-9");
  respuestaDeConfirmarEnvio = { ok: false, error: "Sin conexión." };
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  comprobar("un fallo sin respuesta deja reintentar y dice por qué",
    raiz().buscarPorTexto("Lo he enviado")?.disabled === false && raiz().buscarPorTexto("Sin conexión.") !== null);

  chromeSimulado.runtime.sendMessage = () => Promise.reject(new Error("Extension context invalidated."));
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  comprobar("con la extensión recién actualizada se dice qué hacer",
    raiz().buscarPorTexto("La extensión se ha actualizado. Si lo enviaste, anótalo en Centro 360 y recarga la página.") !== null);
  chromeSimulado.runtime.sendMessage = enviarDeSiempre;
  vaciar();
  respuestaDeConfirmarEnvio = { ok: true, puedeDeshacer: true };
  await preguntar("intento-9");
  pulsar(raiz().buscarPorTexto("Lo he enviado"));
  await reposar();
  chromeSimulado.runtime.sendMessage = () => Promise.reject(new Error("Extension context invalidated."));
  pulsar(raiz().buscarPorTexto("Deshacer"));
  await reposar();
  comprobar("si lo que falla es deshacer, no pide anotarlo",
    raiz().buscarPorTexto("La extensión se ha actualizado y no se ha podido deshacer. Corrígelo en Centro 360 y recarga la página.") !== null);
  chromeSimulado.runtime.sendMessage = enviarDeSiempre;
  vaciar();
  respuestaDeEnviosPendientes = { ok: true, pendientes: [] };
}

// 6. CONTROL POSITIVO DEL ARNÉS. Si el simulado no fuera capaz de registrar una
//    inyección, todos los casos de arriba darían verde sin observar nada.
{
  const campo = new InputArchivoSimulado("control");
  comprobar("control: un campo simulado empieza sin archivo", campo.files === null);
  campo.files = ["algo"];
  comprobar("control: el arnés SÍ ve un archivo cuando lo hay", campo.files !== null);
  comprobar(
    "control: el arnés registra los eventos de un input",
    (campo.dispatchEvent({ type: "change" }), campo.eventosDespachados.includes("change"))
  );
}

console.log(`\n${pasadas} de ${pasadas + fallos} comprobaciones pasan.\n`);
process.exit(fallos > 0 ? 1 : 0);
