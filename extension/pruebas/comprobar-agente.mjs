// El asistente de la demo local, de punta a punta: background.js + agente-bucle.js
// en un contexto y content.js + agente-pagina.js en otro, unidos por una
// mensajería simulada y con un servidor falso. Sin navegador y sin dependencias.
//
//   node extension/pruebas/comprobar-agente.mjs

import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import vm from "node:vm";

const extension = join(dirname(fileURLToPath(import.meta.url)), "..");
const fuente = (nombre) => new vm.Script(readFileSync(join(extension, nombre), "utf8"), { filename: nombre });
const [configReal, pagina, contenido, bucle, fondo] =
  ["agente-config.js", "agente-pagina.js", "content.js", "agente-bucle.js", "background.js"].map(fuente);

let pasadas = 0;
let fallos = 0;
function comprobar(nombre, condicion, detalle = "") {
  if (condicion) pasadas++;
  else fallos++;
  console.log(`  ${condicion ? "ok   " : "FALLA"} ${nombre}${!condicion && detalle ? ` — ${detalle}` : ""}`);
}

const dormir = (ms) => new Promise((r) => setTimeout(r, ms));
async function hasta(condicion, que = "") {
  for (let i = 0; i < 400; i++) {
    if (await condicion()) return true;
    await dormir(2);
  }
  console.log(`  (no llegó a pasar: ${que})`);
  return false;
}
const copia = (valor) => (valor === undefined ? undefined : JSON.parse(JSON.stringify(valor)));

const PORTAL = "http://localhost:5190";
const APP = "http://localhost:5186";
const TENANT = "11111111-1111-1111-1111-111111111111";
const SECRETOS = ["clave-super-secreta", "token-oculto-42"];

// --- DOM simulado ------------------------------------------------------------

let lecturasProhibidas = 0;

class El {
  constructor(tag, { attrs = {}, ...resto } = {}) {
    Object.assign(this, {
      tagName: tag.toUpperCase(), attrs, hijos: [], oyentes: {}, textContent: "", value: "",
      isConnected: true, visible: true, disabled: false, checked: false, clics: 0, labels: [],
      form: null, eventos: [],
    }, resto);
    this.type ??= attrs.type ?? (tag === "button" ? "submit" : "text");
  }
  getAttribute(n) { return this.attrs[n] ?? null; }
  setAttribute(n, v) { this.attrs[n] = v; }
  getClientRects() { return this.visible ? [1] : []; }
  appendChild(n) { this.hijos.push(n); n.padre = this; n.isConnected = true; return n; }
  append(...ns) { ns.forEach((n) => this.appendChild(n)); }
  remove() {
    this.isConnected = false;
    if (this.padre) this.padre.hijos = this.padre.hijos.filter((h) => h !== this);
  }
  replaceChildren() { this.hijos = []; }
  attachShadow() { return (this.sombra = new El("shadow")); }
  addEventListener(tipo, fn) { (this.oyentes[tipo] ??= []).push(fn); }
  removeEventListener() {}
  dispatchEvent(e) { this.eventos.push(e.type); return true; }
  click() { this.clics++; this.alPulsar?.(); }
  buscar(texto) {
    if (this.textContent === texto) return this;
    for (const hijo of [...this.hijos, ...(this.sombra ? [this.sombra] : [])]) {
      const hallado = hijo.buscar(texto);
      if (hallado) return hallado;
    }
    return null;
  }
}

// Campo cuyo valor no debe leer nadie.
function prohibido(tipo, secreto) {
  const el = new El("input", { attrs: { type: tipo, name: tipo } });
  Object.defineProperty(el, "value", { get: () => (lecturasProhibidas++, secreto) });
  return el;
}

const formulario = (metodo, texto, accion = "") =>
  new El("form", { attrs: { method: metodo, action: accion }, innerText: texto });
const campo = (form, tipo, nombre, extra = {}) =>
  new El("input", { attrs: { type: tipo, name: nombre }, form, ...extra });
const botonDe = (form, texto, extra = {}) => new El("button", { textContent: texto, form, ...extra });

function paginaDeAlta() {
  const buscar = formulario("get", "Buscar por DNI");
  const alta = formulario("post", "Alta de trabajador DNI 12345678Z");
  const c = {
    consulta: campo(buscar, "text", "consulta"),
    irBuscar: botonDe(buscar, "Buscar"),
    dni: campo(alta, "text", "dni", { value: "12345678Z" }),
    centro: new El("select", { form: alta, attrs: { name: "centro" } }),
    pdf: campo(alta, "file", "pdf", { files: [] }),
    enviar: botonDe(alta, "Enviar"),
    baja: botonDe(alta, "Dar de baja", { attrs: { type: "button" } }),
    clave: prohibido("password", SECRETOS[0]),
    oculto: prohibido("hidden", SECRETOS[1]),
  };
  c.clave.form = c.oculto.form = alta;
  c.centro.options = [new El("option", { textContent: "Elige", value: "" }),
    new El("option", { textContent: "Obra Norte", value: "norte" })];
  c.centro.selectedIndex = 0;
  Object.defineProperty(c.centro, "value", {
    get: () => c.centro.options[c.centro.selectedIndex].value,
    set: (v) => (c.centro.selectedIndex = c.centro.options.findIndex((o) => o.value === v)),
  });
  return { ruta: "/agente/alta.html", formularios: [buscar, alta], controles: Object.values(c), ...c };
}

const paginaDeResultado = () => ({ ruta: "/agente/resultado.html", formularios: [], controles: [] });

// --- El mundo: dos contextos, una mensajería y un servidor --------------------

function crearMundo({ dom = paginaDeAlta(), guion = () => ({ tipo: "leer" }), config } = {}) {
  const mundo = {
    peticiones: [], almacen: { hydraUrl: APP, token: "t", expiraEnUtc: new Date(Date.now() + 3600e3).toISOString() },
    guion, alConfirmar: null, url: null, pendiente: null,
  };
  const ajustes = config ?? {
    activo: true, origenesTalveg: [APP], origenesPortal: [PORTAL, "http://127.0.0.1:5190"], pausaMs: 2,
  };
  let oyentesFondo = [];
  let oyentesPagina = [];
  let pasos = 0;

  const enviar = (oyentes, mensaje, remitente) => new Promise((resolver, rechazar) => {
    if (oyentes.length === 0) return rechazar(new Error("sin receptor"));
    let asincrono = false;
    for (const oyente of oyentes)
      asincrono = oyente(copia(mensaje), remitente, (r) => resolver(copia(r))) || asincrono;
    if (!asincrono) resolver(undefined);
  });

  const area = (datos) => ({
    get: async (claves) => copia(Object.fromEntries(
      [claves].flat().filter((k) => k in datos).map((k) => [k, datos[k]]))),
    set: async (nuevo) => void Object.assign(datos, copia(nuevo)),
    remove: async (claves) => [claves].flat().forEach((k) => delete datos[k]),
  });

  const json = (cuerpo, status = 200) => ({
    status, ok: status < 300, type: "basic",
    headers: { get: (n) => (n === "X-Tenant-Efectivo" ? TENANT : null) },
    json: async () => copia(cuerpo), arrayBuffer: async () => new TextEncoder().encode("%PDF").buffer,
    clone() { return this; },
  });

  async function servidor(url, opciones = {}) {
    const ruta = url.slice(APP.length);
    const cuerpo = opciones.body ? JSON.parse(opciones.body) : null;
    mundo.peticiones.push({ ruta, cuerpo, crudo: opciones.body ?? "" });
    const responder = (accion) => json({ estado: `e${++pasos}`, accion, progreso: { paso: pasos, tope: 40, texto: "Trabajando" } });
    if (ruta === "/extension/tenants-beneficiarios") return json({ tenants: [{ tenantId: TENANT }], porDefecto: TENANT });
    if (ruta === "/extension/agente/tareas")
      return json({ tareaId: "T1", estado: "e0", resumen: { documentos: [{ acreditacionId: "A1", nombre: "Formacion" }] }, topePasos: 40 });
    if (ruta.endsWith("/paso")) {
      const accion = await mundo.guion(cuerpo.lectura, cuerpo);
      return responder(accion);
    }
    if (ruta.endsWith("/confirmacion")) return responder(mundo.alConfirmar(cuerpo));
    if (ruta.endsWith("/parada")) return json(null, 204);
    if (ruta.endsWith("/entrega")) return json({ ticket: "k" });
    return json({});
  }

  mundo.arrancarFondo = () => {
    oyentesFondo = [];
    const contexto = vm.createContext({
      TALVEG_AGENTE: ajustes, URL, TextEncoder, atob, btoa, console, setTimeout, clearTimeout, fetch: servidor,
      chrome: {
        storage: { session: area(mundo.almacen), local: area({}) },
        tabs: {
          query: async () => [{ id: 7, url: mundo.url }],
          sendMessage: (_id, m) => enviar(oyentesPagina, m, {}),
          onRemoved: { addListener() {} },
        },
        runtime: {
          onMessage: { addListener: (f) => oyentesFondo.push(f) },
          onMessageExternal: { addListener() {} },
          getManifest: () => ({ version: "0" }),
        },
      },
    });
    bucle.runInContext(contexto);
    fondo.runInContext(contexto);
  };

  mundo.cargarPagina = (nuevo, origen = PORTAL) => {
    mundo.dom?.anfitriones.forEach((a) => (a.isConnected = false));
    oyentesPagina = [];
    mundo.url = origen + nuevo.ruta;
    mundo.dom = nuevo;
    nuevo.anfitriones = [];
    const html = new El("html");
    const añadir = html.appendChild.bind(html);
    html.appendChild = (n) => (nuevo.anfitriones.push(n), añadir(n));
    const location = { get href() { return mundo.url; }, origin: origen, hostname: new URL(origen).hostname,
      assign: (u) => (mundo.asignada = u) };
    class Evento { constructor(type) { this.type = type; } }
    const contexto = vm.createContext({
      TALVEG_AGENTE: ajustes, location, URL, TextEncoder, crypto, atob, console, Event: Evento,
      setTimeout, clearTimeout, setInterval: () => 0, clearInterval() {},
      getComputedStyle: () => ({ visibility: "visible" }),
      HTMLInputElement: El,
      File: class { constructor(_partes, name) { this.name = name; } },
      DataTransfer: class { constructor() { this.files = []; this.items = { add: (f) => this.files.push(f) }; } },
      document: {
        title: "Portal de prueba", body: { innerText: "Portal de prueba" }, documentElement: html,
        createElement: (t) => new El(t), addEventListener() {}, removeEventListener() {},
        querySelectorAll: (s) => (s === "form" ? nuevo.formularios : nuevo.controles),
      },
      chrome: {
        runtime: {
          sendMessage: (m) => enviar(oyentesFondo, m, { tab: { id: 7 }, url: mundo.url }),
          onMessage: { addListener: (f) => oyentesPagina.push(f) },
        },
      },
    });
    mundo.contextoPagina = contexto;
    contenido.runInContext(contexto);
    pagina.runInContext(contexto);
    mundo.oyentesDePagina = () => oyentesPagina.length;
  };

  mundo.barra = (texto) => {
    for (const anfitrion of mundo.dom.anfitriones) {
      const hallado = anfitrion.isConnected && anfitrion.buscar(texto);
      if (hallado) return hallado;
    }
    return null;
  };
  mundo.pulsarBarra = (texto, isTrusted = true) =>
    mundo.barra(texto).oyentes.click.forEach((f) => f({ isTrusted }));
  mundo.tarea = () => mundo.almacen.agenteTareas?.["7"];
  mundo.de = (sufijo) => mundo.peticiones.filter((p) => p.ruta.endsWith(sufijo));
  mundo.tramitar = () => enviar(oyentesFondo, { accion: "agenteTramitar", acreditacionId: "A1" }, {});
  mundo.arrancarFondo();
  mundo.cargarPagina(dom);
  return mundo;
}

const refDe = (lectura, etiqueta) => lectura.elementos.find((e) => e.etiqueta === etiqueta)?.ref;
const huellaDe = (lectura, ref) => {
  const f = lectura.elementos.find((e) => e.ref === ref).formulario;
  return lectura.formularios.find((x) => x.ref === f).huella;
};
const pedirEnvio = (lectura) => {
  const ref = refDe(lectura, "Enviar");
  return { tipo: "pedirConfirmacion", ref, huella: huellaDe(lectura, ref),
    confirmacion: { id: "c1", clase: "envio", titulo: "Enviar el alta", detalle: "Se enviará el formulario" } };
};
// Ejecuta una lista de acciones, una por paso, y termina.
const enOrden = (...acciones) => {
  let i = 0;
  return (lectura) => {
    const accion = acciones[i++];
    return accion ? (typeof accion === "function" ? accion(lectura) : accion) : { tipo: "terminar", motivo: "Hecho" };
  };
};
const terminado = (m) => hasta(() => !m.tarea(), "la tarea termina");
const resultados = (m) => m.de("/paso").map((p) => p.cuerpo.resultadoAnterior);

// Pide la confirmación y devuelve el mundo con la barra «Confirmar» a la vista.
async function hastaConfirmar(preparar = () => {}) {
  const m = crearMundo({ guion: enOrden(pedirEnvio) });
  preparar(m);
  m.alConfirmar = () => {
    const pedida = m.peticiones.filter((p) => p.ruta.endsWith("/paso"))[0].cuerpo.lectura;
    const ref = refDe(pedida, "Enviar");
    return { tipo: "pulsar", ref, huella: huellaDe(pedida, ref) };
  };
  await m.tramitar();
  await hasta(() => m.barra("Confirmar"), "sale Confirmar");
  return m;
}

console.log("\nCatálogo");
{
  const m = crearMundo();
  const d = m.dom;
  m.guion = enOrden(
    (l) => ({ tipo: "rellenar", ref: refDe(l, "consulta"), valor: "12345678Z" }),
    (l) => {
      const lista = l.elementos.find((e) => e.tipo === "lista");
      return { tipo: "elegir", ref: lista.ref, opcionRef: lista.opciones[1].ref };
    },
    (l) => ({ tipo: "pulsar", ref: refDe(l, "Buscar") }),
    (l) => ({ tipo: "adjuntar", ref: refDe(l, "pdf"), acreditacionId: "A1" }),
    { tipo: "adjuntar", ref: "e1", acreditacionId: "OTRA" },
    { tipo: "irA", url: `${PORTAL}/agente/buscar.html` },
    { tipo: "irA", url: "http://otro.test/agente/" },
    { tipo: "irA", url: "javascript:alert(1)" },
    { tipo: "evaluar", ref: "e1", valor: "alert(1)" },
    { tipo: "leer" },
  );
  await m.tramitar();
  comprobar("la tarea se abre con la Acreditación y el dominio de la pestaña",
    m.de("/tareas")[0].cuerpo.acreditacionId === "A1" && m.de("/tareas")[0].cuerpo.dominio === "localhost");
  const segunda = await m.tramitar();
  comprobar("una sola tarea por pestaña", segunda?.ok === false);
  await terminado(m);
  comprobar("rellenar escribe y avisa a la página", d.consulta.value === "12345678Z" && d.consulta.eventos.includes("change"));
  comprobar("elegir selecciona la opción", d.centro.value === "norte");
  comprobar("el envío de un formulario GET se pulsa sin confirmación", d.irBuscar.clics === 1);
  comprobar("adjuntar pone el archivo con la entrega que ya existe",
    d.pdf.files[0]?.name === "Formacion.pdf" && m.de("/A1/entrega").length === 1 && m.de("/A1/archivo").length === 1);
  comprobar("no se entrega un documento ajeno a la tarea", m.de("/OTRA/entrega").length === 0);
  comprobar("irA al mismo origen navega", m.asignada === `${PORTAL}/agente/buscar.html`);
  const r = resultados(m);
  comprobar("irA a otro origen y javascript: se rechazan", r[7].ok === false && r[8].ok === false);
  comprobar("una acción fuera del catálogo se rechaza", r[9].ok === false);
  comprobar("nada se anota como subido", m.de("/subida").length === 0);
}

console.log("\nLo que nunca se lee");
{
  lecturasProhibidas = 0;
  const m = crearMundo({ guion: enOrden() });
  await m.tramitar();
  await terminado(m);
  const enviado = m.peticiones.map((p) => p.crudo).join("");
  const lectura = m.de("/paso")[0].cuerpo.lectura;
  comprobar("contraseña y ocultos: su valor no se consulta", lecturasProhibidas === 0, `${lecturasProhibidas} lecturas`);
  comprobar("ni viaja al servidor", SECRETOS.every((s) => !enviado.includes(s)));
  comprobar("ni aparecen como elementos (control: sí se leyó el DNI)",
    !lectura.elementos.some((e) => ["password", "hidden"].includes(e.etiqueta)) && enviado.includes("12345678Z"));
  comprobar("exigeConfirmacion: falso en buscar (GET), verdadero en enviar (POST) y en un botón suelto",
    ["Buscar", "Enviar", "Dar de baja"].map((t) => lectura.elementos.find((e) => e.etiqueta === t).exigeConfirmacion).join() === "false,true,true");
}

console.log("\nConfirmación");
{
  const m = crearMundo();
  m.guion = enOrden((l) => ({ tipo: "pulsar", ref: refDe(l, "Enviar") }), (l) => ({ tipo: "pulsar", ref: refDe(l, "Dar de baja") }));
  await m.tramitar();
  await terminado(m);
  comprobar("un botón que exige confirmación no se pulsa sin ella", m.dom.enviar.clics === 0 && resultados(m)[1].ok === false);
  comprobar("un botón de baja no se pulsa", m.dom.baja.clics === 0);
}
{
  const m = await hastaConfirmar();
  comprobar("la barra enseña título, detalle, «No enviar» y «Parar»",
    ["Enviar el alta", "Se enviará el formulario", "No enviar", "Parar"].every((t) => m.barra(t)));
  m.pulsarBarra("Confirmar", false);
  await dormir(30);
  comprobar("un clic no fiable en «Confirmar» no hace nada", m.de("/confirmacion").length === 0 && m.dom.enviar.clics === 0);
  m.pulsarBarra("Confirmar");
  await terminado(m);
  comprobar("un clic de la persona pulsa una sola vez", m.dom.enviar.clics === 1 && m.de("/confirmacion")[0].cuerpo.aceptada === true);
}
{
  const m = await hastaConfirmar();
  m.dom.dni.value = "99999999R";
  m.pulsarBarra("Confirmar");
  await terminado(m);
  comprobar("si la huella cambió, no se pulsa e informa ok: false",
    m.dom.enviar.clics === 0 && resultados(m).at(-1).ok === false);
}
{
  const m = await hastaConfirmar();
  m.pulsarBarra("No enviar");
  await terminado(m);
  comprobar("«No enviar»: aunque el servidor mande pulsar, no se pulsa", m.dom.enviar.clics === 0);
}
{
  const m = await hastaConfirmar();
  m.alConfirmar = () => ({ tipo: "pulsar", ref: refDe(m.de("/paso")[0].cuerpo.lectura, "Buscar"), huella: "x" });
  m.pulsarBarra("Confirmar");
  await terminado(m);
  comprobar("confirmar no autoriza otro botón", m.dom.enviar.clics === 0 && m.dom.irBuscar.clics === 0);
}

console.log("\nParada");
{
  let soltar;
  const m = crearMundo();
  m.guion = () => new Promise((r) => (soltar = r));
  await m.tramitar();
  await hasta(() => soltar, "el paso está en vuelo");
  m.pulsarBarra("Parar");
  await hasta(() => !m.tarea() && m.de("/parada").length === 1, "parada");
  comprobar("«Parar» borra la tarea y avisa sin esperar al paso", !m.tarea() && m.de("/parada").length === 1);
  soltar({ tipo: "pulsar", ref: "e2" });
  await dormir(30);
  comprobar("lo que conteste después el servidor no se ejecuta", m.dom.irBuscar.clics === 0 && m.de("/paso").length === 1);
  comprobar("y se puede empezar otra gestión", (await m.tramitar()).ok === true);
}

console.log("\nCambios de sitio y de empresa");
{
  const m = crearMundo();
  await m.tramitar();
  await hasta(() => m.de("/paso").length > 0);
  m.cargarPagina(paginaDeAlta(), "http://127.0.0.1:5190");
  await terminado(m);
  comprobar("si cambia el origen, se para", !m.tarea() && m.barra("La pestaña ha cambiado de sitio, así que se ha parado."));
}
{
  const m = await hastaConfirmar();
  m.almacen.tenantSeleccionado = "22222222-2222-2222-2222-222222222222";
  m.pulsarBarra("Confirmar");
  await terminado(m);
  comprobar("si cambia la empresa gestionada, se para sin pulsar", m.dom.enviar.clics === 0 && m.de("/confirmacion").length === 0);
}

console.log("\nEnvío con archivo, recarga y reinicio");
{
  const m = crearMundo();
  m.guion = enOrden((l) => ({ tipo: "adjuntar", ref: refDe(l, "pdf"), acreditacionId: "A1" }), pedirEnvio);
  m.alConfirmar = () => {
    const l = m.de("/paso").at(-1).cuerpo.lectura;
    const ref = refDe(l, "Enviar");
    return { tipo: "pulsar", ref, huella: huellaDe(l, ref) };
  };
  await m.tramitar();
  await hasta(() => m.barra("Confirmar"), "sale Confirmar");
  comprobar("antes de enviar no hay nada pendiente de anotar", !m.almacen.enviosPendientes);
  m.dom.enviar.alPulsar = () => m.cargarPagina(paginaDeResultado());
  m.arrancarFondo(); // el service worker se reinicia mientras la persona lee
  m.pulsarBarra("Confirmar");
  await terminado(m);
  comprobar("tras el reinicio la confirmación sigue valiendo", m.dom.ruta === "/agente/resultado.html");
  comprobar("la página de resultado ofrece «Lo he enviado»", await hasta(() => m.barra("Lo he enviado")));
  comprobar("y no se anota como subido sin que la persona lo diga",
    m.almacen.enviosPendientes?.["7"]?.A1 && m.de("/subida").length === 0);
}

console.log("\nPaquete normal: apagado");
{
  const contexto = vm.createContext({});
  configReal.runInContext(contexto);
  const real = copia(contexto.TALVEG_AGENTE);
  const m = crearMundo({ config: { ...real, pausaMs: 2 } });
  const respuesta = await m.tramitar();
  comprobar("la configuración distribuida está apagada y sin orígenes",
    real.activo === false && real.origenesPortal.length === 0 && real.origenesTalveg.length === 0);
  comprobar("apagado: no abre tarea", respuesta?.ok === false && m.peticiones.length === 0);
  comprobar("apagado: la página no escucha al asistente (solo content.js)", m.oyentesDePagina() === 1);

  const manifiesto = (ruta) => JSON.parse(readFileSync(join(extension, ruta), "utf8"));
  const normal = manifiesto("manifest.json");
  comprobar("el manifiesto normal no conoce orígenes locales", !/localhost|127\.0\.0\.1/.test(JSON.stringify(normal)));
  execFileSync(process.execPath, [join(extension, "herramientas", "preparar-demo.mjs")], { stdio: "ignore" });
  const demo = manifiesto("herramientas/demo-local/manifest.json");
  comprobar("la copia de prueba los añade, con el mismo ID y sin asistente sobre la aplicación",
    demo.host_permissions.includes("http://localhost/*") && demo.key === normal.key
    && demo.content_scripts.at(-1).include_globs.every((g) => g.includes(":5190/")));
}

console.log(`\n${pasadas + fallos} comprobaciones, ${fallos} fallos.`);
process.exit(fallos ? 1 : 0);
