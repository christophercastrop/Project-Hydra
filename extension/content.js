// Content script inyectado en las plataformas CAE externas declaradas en
// manifest.json (ver Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 14.1, repositorio de
// negocio, para el mecanismo completo). Dos trabajos, y los dos nacen de un
// gesto real del Gestor CAE:
//
//   1. Cuando pincha un campo de archivo del portal, ofrecerle ahí mismo los
//      documentos que tiene pendientes en TALVEG, en vez de dejar que se abra
//      el explorador del sistema para buscar un PDF que ni siquiera está
//      descargado.
//   2. Recibir del service worker el fichero elegido y depositarlo en ESE
//      campo — el que pinchó, no otro.
//
// Nunca decide por su cuenta cuándo subir algo, y nunca envía el formulario.

// EL CAMPO ELEGIDO. Antes esto era «el último input de archivo que se tocó», y
// cuando no se había tocado ninguno se caía al primero que hubiera en el DOM.
// Ese respaldo era silencioso y podía depositar el documento en la fila
// equivocada de un formulario de varias filas —una por tipo de documento—, que
// es precisamente donde más daño hace: el portal acepta el archivo, pero
// acreditado contra otro requisito.
//
// Ahora hay una sola forma de que este valor se rellene: que el Gestor CAE
// pinche un campo. Si está vacío, la subida falla diciéndolo, porque no hay
// ninguna respuesta razonable a «¿en cuál de los seis campos lo pongo?».
let campoElegido = null;
let campoIdVigente = null;

function elegirCampo(campo) {
  if (campo !== campoElegido) campoIdVigente = null;
  campoElegido = campo;
}

function campoDisponible() {
  return campoElegido?.isConnected && campoElegido.type === "file" && !campoElegido.disabled;
}

// El Gestor CAE puede elegir un archivo local en el mismo campo mientras llega el PDF.
// La inyección propia consume la reserva antes de emitir estos eventos.
function invalidarReservaAlEditar(evento) {
  if (evento.target === campoElegido) campoIdVigente = null;
}

document.addEventListener("input", invalidarReservaAlEditar, true);
document.addEventListener("change", invalidarReservaAlEditar, true);

// Si el portal abre su propio explorador (el Gestor eligió «Buscar en mi
// equipo»), no se intercepta ese clic. Se marca el campo justo antes de
// reenviar el clic y se limpia al recibirlo.
let campoConPasoLibre = null;

// Se consulta al arrancar y después de cada subida. Sin conexión no se
// intercepta NADA: la extensión no tiene documentos que ofrecer, así que
// quedarse en medio del camino solo estorbaría a quien está trabajando.
let hayConexion = false;

// Sello de generación. La consulta de arranque es asíncrona, y mientras está en
// vuelo puede llegar el aviso de `conexionCambiada` del service worker: sin este
// contador, la respuesta vieja —pedida ANTES de conectar— aterrizaba después y
// dejaba `hayConexion` en false. La pestaña se quedaba dormida, sin error
// visible, hasta que alguien la recargara. Cada escritura del estado se queda
// con su número; la que llega con un número caducado se descarta.
let selloDeConexion = 0;

// El token vence a una hora conocida, y ese vencimiento no genera ningún aviso:
// si el Gestor CAE deja la pestaña abierta y no hace nada, nadie se entera. Sin
// esto, el primer clic tras la hora se interceptaba igual y abría un panel que
// ya no podía listar nada. Como la decisión de interceptar tiene que ser
// síncrona (preventDefault no espera), no vale preguntar en ese momento: hay que
// haberse apagado antes.
let relojDeCaducidad = null;

function programarCaducidad(expiraEnUtc) {
  clearTimeout(relojDeCaducidad);
  relojDeCaducidad = null;
  if (!hayConexion || !expiraEnUtc) return;

  const queda = Date.parse(expiraEnUtc) - Date.now();
  if (Number.isNaN(queda)) return;
  if (queda <= 0) {
    hayConexion = false;
    return;
  }

  relojDeCaducidad = setTimeout(() => {
    hayConexion = false;
    avisarEnPanelDeConexionPerdida();
  }, queda);
}

async function refrescarConexionAsync() {
  const selloPropio = ++selloDeConexion;

  try {
    const conexion = await chrome.runtime.sendMessage({ accion: "obtenerConexion" });
    if (selloPropio !== selloDeConexion) return;
    hayConexion = Boolean(conexion?.conectado);
    programarCaducidad(conexion?.expiraEnUtc);
  } catch {
    if (selloPropio !== selloDeConexion) return;
    // El service worker puede estar dormido o recargándose. Ante la duda, no
    // interceptar: el coste de equivocarse hacia «no hacer nada» es que el
    // Gestor abre el explorador como siempre.
    hayConexion = false;
  }
}

refrescarConexionAsync();

document.addEventListener(
  "click",
  (evento) => {
    const campo = evento.target;
    if (!(campo instanceof HTMLInputElement) || campo.type !== "file") return;

    elegirCampo(campo);

    if (campo === campoConPasoLibre) {
      campoConPasoLibre = null;
      return; // el Gestor pidió el explorador del sistema: se deja pasar.
    }

    if (!hayConexion) return;

    // Aquí es donde se evita el explorador de archivos. Tiene que ser síncrono
    // —preventDefault no admite esperar a una respuesta asíncrona—, y por eso
    // `hayConexion` se mantiene al día por su cuenta en vez de preguntarse en
    // este momento.
    evento.preventDefault();
    evento.stopPropagation();
    abrirPanel(campo);
  },
  true
);

// El foco por teclado (tabulador + Enter) no pasa por este `click` en todos los
// navegadores, así que se recuerda igualmente cuál es el campo en juego. Esto
// NO rellena el campo elegido para la inyección automática, solo para que un
// Gestor que navegue con teclado no se quede sin panel.
document.addEventListener(
  "focusin",
  (evento) => {
    if (evento.target instanceof HTMLInputElement && evento.target.type === "file")
      elegirCampo(evento.target);
  },
  true
);

function base64AArchivo(base64, nombreArchivo, tipoMime) {
  const binario = atob(base64);
  const bytes = new Uint8Array(binario.length);
  for (let i = 0; i < binario.length; i++) bytes[i] = binario.charCodeAt(i);
  return new File([bytes], nombreArchivo, { type: tipoMime });
}

function inyectarEnInput(input, archivo) {
  // El truco DataTransfer, no una asignación directa a `.files` (esa
  // propiedad no tiene setter propio salvo el que los navegadores exponen
  // específicamente para este caso, compatible con la semántica de
  // arrastrar-y-soltar). Un input controlado por React puede no reaccionar a
  // esto en todas las plataformas — riesgo ya documentado, no resuelto aquí
  // por plataforma.
  const transferencia = new DataTransfer();
  transferencia.items.add(archivo);
  input.files = transferencia.files;

  input.dispatchEvent(new Event("input", { bubbles: true }));
  input.dispatchEvent(new Event("change", { bubbles: true }));
}

// --- El panel -------------------------------------------------------------
//
// Vive en un Shadow DOM cerrado sobre un contenedor propio: el CSS del portal
// no puede deformarlo y el nuestro no puede romper el suyo. Son páginas de
// terceros que no controlamos y que a veces llevan hojas de estilo agresivas.

let anfitrionPanel = null;
let raizPanel = null;
// Se guarda para poder escribir en el panel abierto desde fuera de abrirPanel,
// que es lo que hace falta cuando la conexión se pierde con el panel delante.
let cuerpoPanel = null;

const ESTILOS_PANEL = `
  :host { all: initial; }
  .fondo {
    position: fixed; inset: 0; z-index: 2147483647;
    background: rgba(12, 16, 18, .45);
    display: flex; align-items: center; justify-content: center;
    font-family: system-ui, -apple-system, "Segoe UI", sans-serif;
  }
  .panel {
    background: #fff; color: #161e27;
    width: min(520px, calc(100vw - 32px));
    max-height: min(600px, calc(100vh - 64px));
    border-radius: 10px; box-shadow: 0 12px 40px rgba(0,0,0,.3);
    display: flex; flex-direction: column; overflow: hidden;
  }
  header { padding: 16px 18px 12px; border-bottom: 1px solid #cfd8e3; }
  h2 { margin: 0 0 4px; font-size: 15px; font-weight: 600; }
  .sub { margin: 0; font-size: 12.5px; color: #46566c; }
  .cuerpo { overflow-y: auto; padding: 8px 0; flex: 1; }
  .grupo { padding: 8px 18px 4px; font-size: 11px; letter-spacing: .08em;
           text-transform: uppercase; color: #46566c; }
  .fila { display: flex; align-items: center; gap: 12px; padding: 8px 18px; }
  .fila span { flex: 1; font-size: 13.5px; }
  button {
    font: inherit; font-size: 13px; padding: 6px 12px; border-radius: 6px;
    border: 1px solid #bcc7d4; background: #fff; color: #161e27; cursor: pointer;
  }
  button.principal { background: #235bc2; border-color: #235bc2; color: #fff; }
  button:disabled { opacity: .55; cursor: default; }
  footer { padding: 12px 18px; border-top: 1px solid #cfd8e3;
           display: flex; gap: 10px; justify-content: space-between; }
  .aviso { padding: 12px 18px; font-size: 13px; color: #b45309; }
  .vacio { padding: 16px 18px; font-size: 13px; color: #46566c; }
`;

function cerrarPanel() {
  anfitrionPanel?.remove();
  anfitrionPanel = null;
  raizPanel = null;
  cuerpoPanel = null;
}

// La conexión se ha perdido con el panel abierto. No se cierra: el clic que lo
// abrió ya se gastó, así que cerrarlo dejaría al Gestor CAE delante de un campo
// que no reacciona. Se vacía la lista —esos documentos ya no se pueden bajar— y
// se le deja escrito qué pasó, con «Buscar en mi equipo» intacto en el pie.
function avisarEnPanelDeConexionPerdida() {
  if (!anfitrionPanel || !cuerpoPanel) return;

  cuerpoPanel.replaceChildren();
  const aviso = document.createElement("p");
  aviso.className = "aviso";
  aviso.textContent =
    "Se perdió la conexión con TALVEG. Vuelve a conectar la extensión desde su icono, " +
    "o busca el archivo en tu equipo.";
  cuerpoPanel.appendChild(aviso);
}

function abrirPanel(campo) {
  cerrarPanel();

  anfitrionPanel = document.createElement("div");
  raizPanel = anfitrionPanel.attachShadow({ mode: "closed" });
  document.documentElement.appendChild(anfitrionPanel);

  const estilos = document.createElement("style");
  estilos.textContent = ESTILOS_PANEL;
  raizPanel.appendChild(estilos);

  const fondo = document.createElement("div");
  fondo.className = "fondo";
  fondo.addEventListener("click", (e) => {
    if (e.target === fondo) cerrarPanel();
  });
  raizPanel.appendChild(fondo);

  const panel = document.createElement("div");
  panel.className = "panel";
  fondo.appendChild(panel);

  const cabecera = document.createElement("header");
  const titulo = document.createElement("h2");
  titulo.textContent = "Elegir documento de TALVEG";
  const sub = document.createElement("p");
  sub.className = "sub";
  sub.textContent = "Se descargará y se pondrá en el campo que acabas de pulsar. El formulario lo envías tú.";
  cabecera.append(titulo, sub);
  panel.appendChild(cabecera);

  const cuerpo = document.createElement("div");
  cuerpo.className = "cuerpo";
  const cargando = document.createElement("p");
  cargando.className = "vacio";
  cargando.textContent = "Buscando tus documentos pendientes…";
  cuerpo.appendChild(cargando);
  panel.appendChild(cuerpo);
  cuerpoPanel = cuerpo;

  const pie = document.createElement("footer");
  const botonEquipo = document.createElement("button");
  botonEquipo.type = "button";
  botonEquipo.textContent = "Buscar en mi equipo";
  botonEquipo.addEventListener("click", () => abrirExploradorDelSistema(campo));
  const botonCancelar = document.createElement("button");
  botonCancelar.type = "button";
  botonCancelar.textContent = "Cancelar";
  botonCancelar.addEventListener("click", cerrarPanel);
  pie.append(botonEquipo, botonCancelar);
  panel.appendChild(pie);

  document.addEventListener("keydown", cerrarConEscape, true);

  cargarPendientesEnPanelAsync(cuerpo, campo);
}

function cerrarConEscape(evento) {
  if (evento.key !== "Escape" || !anfitrionPanel) return;
  document.removeEventListener("keydown", cerrarConEscape, true);
  cerrarPanel();
}

// La salida. Sin esto, interceptar el clic convertiría la extensión en un
// secuestro del campo de archivo: el Gestor no podría subir un documento que
// tenga en su disco y no esté en TALVEG, que es un caso real y frecuente.
function abrirExploradorDelSistema(campo) {
  cerrarPanel();
  campoConPasoLibre = campo;
  campo.click();
}

async function cargarPendientesEnPanelAsync(cuerpo, campo) {
  // Mismo sello que la consulta de conexión, y por el mismo motivo: esta lista
  // tarda en llegar, y si entre medias se cae la conexión, pintarla encima del
  // aviso le devolvería al Gestor CAE unos botones que ya no pueden terminar
  // ninguna subida.
  const selloPropio = selloDeConexion;
  let resultado;
  try {
    resultado = await chrome.runtime.sendMessage({ accion: "listarPendientes" });
  } catch (error) {
    resultado = { ok: false, error: `No pudimos hablar con la extensión (${error.message}).` };
  }

  if (!anfitrionPanel) return; // lo cerraron mientras cargaba.
  if (selloPropio !== selloDeConexion) return; // la conexión cambió mientras cargaba.
  cuerpo.replaceChildren();

  if (!resultado?.ok) {
    const aviso = document.createElement("p");
    aviso.className = "aviso";
    aviso.textContent = `${resultado?.error ?? "No pudimos leer tus documentos."} Puedes buscar el archivo en tu equipo.`;
    cuerpo.appendChild(aviso);
    return;
  }

  // Pinta la lista para el host de la pestaña. Con un portal que casa con dos
  // Proveedores a la vez (mismo dominio más largo), NO se ofrece ningún documento
  // hasta que la persona dice cuál es: elegir a ciegas pondría el documento de una
  // Plataforma CAE en el formulario de otra.
  const pintar = (proveedorElegidoId) => {
    cuerpo.replaceChildren();
    const { filas, deOtrasPlataformas, opcionesDeEmpate } = aplanarDocumentos(
      resultado.proveedores, location.hostname, proveedorElegidoId);

    if (proveedorElegidoId === undefined && opcionesDeEmpate.length > 0) {
      pintarPreguntaDeEmpate(cuerpo, opcionesDeEmpate, pintar);
      return;
    }

    if (filas.length === 0) {
      const vacio = document.createElement("p");
      vacio.className = "vacio";
      vacio.textContent = deOtrasPlataformas > 0
        ? "No tienes documentos pendientes de subir a esta plataforma. Si el portal te pide otra cosa, búscala en tu equipo."
        : "No tienes documentos pendientes de subir. Si el portal te pide otra cosa, búscala en tu equipo.";
      cuerpo.appendChild(vacio);
      anadirRecuentoDeOtrasPlataformas(cuerpo, deOtrasPlataformas);
      return;
    }

    let grupoActual = null;
    for (const fila of filas) {
      if (fila.grupo !== grupoActual) {
        grupoActual = fila.grupo;
        const encabezado = document.createElement("p");
        encabezado.className = "grupo";
        encabezado.textContent = grupoActual;
        cuerpo.appendChild(encabezado);
      }

      cuerpo.appendChild(construirFila(fila.documento, fila.proveedorActivo, campo, proveedorElegidoId));
    }

    anadirRecuentoDeOtrasPlataformas(cuerpo, deOtrasPlataformas);
  };

  pintar(undefined);
}

function pintarPreguntaDeEmpate(cuerpo, opciones, alElegir) {
  const pregunta = document.createElement("p");
  pregunta.className = "aviso";
  pregunta.textContent = "Este portal puede ser de más de una plataforma. ¿De cuál es?";
  cuerpo.appendChild(pregunta);

  for (const opcion of opciones) {
    const fila = document.createElement("div");
    fila.className = "fila";
    const nombre = document.createElement("span");
    nombre.textContent = opcion.nombre;
    const boton = document.createElement("button");
    boton.type = "button";
    boton.textContent = "Es esta";
    boton.addEventListener("click", () => alElegir(opcion.id));
    fila.append(nombre, boton);
    cuerpo.appendChild(fila);
  }
}
// Lo que no se ofrece aquí no desaparece sin decir nada: el Gestor CAE ve cuántos
// documentos suyos son de otra Plataforma CAE y entiende por qué faltan.
function anadirRecuentoDeOtrasPlataformas(cuerpo, deOtrasPlataformas) {
  if (!(deOtrasPlataformas > 0)) return;
  const nota = document.createElement("p");
  nota.className = "vacio";
  nota.textContent = `${deOtrasPlataformas} de otras plataformas: no se ofrecen en este portal.`;
  cuerpo.appendChild(nota);
}

// ¿Es `host` el dominio del Proveedor o uno de sus subdominios? Exacto o por
// sufijo con punto delimitador: «cliente1.ergasia.es» coincide con «ergasia.es»,
// «notergasia.es» no. Es la misma regla que aplica el servidor
// (ResolucionProveedorPlataformaCaeService.CoincideHost) cuando comprueba el
// portal declarado al registrar la subida; si se cambia una, se cambia la otra.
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

// ¿Es este el portal del Proveedor? Un documento solo se ofrece en el portal de SU
// Plataforma CAE: el Proveedor del canal en el que está pendiente tiene que tener
// un dominio que case con el host de la pestaña. Sin dominios en la respuesta
// —catálogo sin ellos o servidor que aún no los manda— no casa con nada: ante la
// duda, no se divulga un documento a un tercero.
//
// Dos Proveedores pueden casar con el mismo host (Sabentis y Quirón Prevención
// comparten «quironprevencion.com»; Twind posee «ctaima.com»). Gana el que casa con
// el dominio MÁS LARGO. Si empatan, `empate` trae a todos los empatados (también a
// este Proveedor) para preguntar a la persona; nunca se elige uno a ciegas. Los
// demás Proveedores con dominios solapados llegan en `proveedoresSolapados`, aunque
// no tengan documentos pendientes. Misma regla en background.js (resolverPortal).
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

// Aplana proveedores → clientes → documentos conservando el orden, y trae de
// cada nivel lo que hace falta para decidir: el rótulo del grupo y si el
// conector sigue activo (kill switch remoto, MVP2 § 14.5 — misma comprobación
// que hace el popup, y por el mismo motivo: si TALVEG apagó ese conector, ni
// se ofrece el botón). Los documentos de otras plataformas no entran en `filas`:
// solo se cuentan. Con un empate de Proveedores sin resolver (`proveedorElegidoId`
// indefinido) no entra ninguna fila y `opcionesDeEmpate` dice entre quiénes elegir;
// resuelto, solo entran los documentos del Proveedor elegido.
function aplanarDocumentos(proveedores, host, proveedorElegidoId) {
  const filas = [];
  const opcionesDeEmpate = [];
  let deOtrasPlataformas = 0;

  for (const proveedor of proveedores ?? []) {
    const { esDeEstePortal, empate } = resolverPortal(proveedor, host);
    for (const opcion of empate)
      if (!opcionesDeEmpate.some((o) => o.id === opcion.id)) opcionesDeEmpate.push(opcion);
    const sinElegir = empate.length > 0 && proveedorElegidoId !== proveedor.proveedorPlataformaCaeId;

    for (const cliente of proveedor.clientes ?? []) {
      for (const documento of cliente.documentos ?? []) {
        if (!esDeEstePortal || sinElegir) {
          deOtrasPlataformas++;
          continue;
        }

        filas.push({
          grupo: `${proveedor.proveedorNombre} · ${cliente.clienteNombre}`,
          proveedorActivo: proveedor.proveedorActivo !== false,
          documento,
        });
      }
    }
  }

  return { filas, deOtrasPlataformas, opcionesDeEmpate };
}
// A qué Centro va y por qué canal: el mismo documento puede estar pendiente en
// más de uno. Un servidor anterior no lo manda.
function destinoDe(documento) {
  return [documento.centroNombre, documento.canalNombre].filter(Boolean).join(" · ");
}

function construirFila(documento, proveedorActivo, campo, proveedorElegidoId) {
  const fila = document.createElement("div");
  fila.className = "fila";

  const descripcion = document.createElement("span");
  descripcion.textContent = `${documento.propietarioNombre} — ${documento.tipoDocumentoNombre}`;
  if (destinoDe(documento)) descripcion.textContent += ` (${destinoDe(documento)})`;
  if (documento.estado === "Rechazada") descripcion.textContent += " (rechazada antes)";
  fila.appendChild(descripcion);

  // Ritmo humano (MVP2 § 14.5): un botón por documento, un clic, una subida.
  // Este panel es el SEGUNDO origen posible de esa acción —el primero es el
  // popup— y respeta la misma regla: nunca una selección múltiple, nunca un
  // «subir todos», nunca un bucle. Lo que cambia respecto al popup es solo
  // dónde está el botón, no cuántas veces se puede pulsar.
  const boton = document.createElement("button");
  boton.type = "button";
  boton.className = "principal";
  boton.textContent = "Poner aquí";
  boton.disabled = !proveedorActivo;
  boton.addEventListener("click", () => elegirDocumentoAsync(documento, boton, fila, campo, proveedorElegidoId));
  fila.appendChild(boton);

  return fila;
}

async function elegirDocumentoAsync(documento, boton, fila, campo, proveedorElegidoId) {
  boton.disabled = true;
  boton.textContent = "Poniendo…";

  // Se fija aquí, y no al abrir el panel, porque entre medias el Gestor pudo
  // pinchar en otro sitio de la página. El campo que vale es el que originó
  // este panel.
  elegirCampo(campo);
  campoIdVigente = crypto.randomUUID();

  let resultado;
  try {
    resultado = await chrome.runtime.sendMessage({
      accion: "subirDocumento",
      campoId: campoIdVigente,
      documentoId: documento.documentoId,
      acreditacionId: documento.acreditacionId,
      nombreArchivo: `${documento.tipoDocumentoNombre}.pdf`,
      // Solo si la persona tuvo que elegir entre Proveedores empatados; background.js lo exige entonces.
      proveedorElegidoId,
    });
  } catch (error) {
    resultado = { ok: false, error: `No pudimos hablar con la extensión (${error.message}).` };
  }

  if (resultado?.ok) {
    cerrarPanel();
    return;
  }

  boton.disabled = false;
  boton.textContent = "Poner aquí";
  const aviso = document.createElement("p");
  aviso.className = "aviso";
  aviso.textContent = resultado?.error ?? "No pudimos poner el documento en el formulario.";
  fila.after(aviso);
}

// --- «Lo he enviado» (E1) -------------------------------------------------
//
// Poner el archivo en el formulario no es subirlo: la persona aún lo revisa y
// pulsa Enviar en la plataforma, o no. Por eso, tras ponerlo, una barra fija
// pregunta por cada documento «Lo he enviado» / «No lo he enviado», y solo el
// primero anota en TALVEG «Pendiente de validar» (con «Deshacer» unos
// segundos). Lo pendiente lo guarda el service worker por pestaña: si la
// plataforma recarga la página al enviar, esta barra vuelve a salir. El panel
// no decide qué acreditación se anota; solo responde por las que el service
// worker dice que puso en ESTA pestaña.
//
// Patrón visual provisional (el del panel) hasta que llegue la maqueta.

const SEGUNDOS_PARA_DESHACER = 10;
let anfitrionBarra = null;
let listaBarra = null;
// Una fila por ENTREGA. Solo una pregunta sin contestar puede ser sustituida por una entrega posterior; lo que está en
// curso o enseña un resultado se queda hasta que la persona lo cierra o vence su plazo.
const filasDeEnvio = new Map(); // intento -> fila
const entregasCerradas = new Set(); // intento: una lista que llega tarde no vuelve a preguntar por ellas
const ultimaEntrega = new Map(); // acreditacionId -> orden de la última entrega preguntada

// La lista de pendientes es asíncrona: la que se pidió antes de vaciar la barra ya no vale para volver a pintar.
let ordenDeListas = 0;
let barraVaciadaEn = 0;

const ESTILOS_BARRA = `
  :host { all: initial; }
  .barra {
    position: fixed; right: 16px; bottom: 16px; z-index: 2147483647;
    width: min(420px, calc(100vw - 32px)); background: #fff; color: #161e27;
    border: 1px solid #cfd8e3; border-radius: 10px; box-shadow: 0 12px 32px rgba(0,0,0,.18);
    font: 14px/1.4 system-ui, sans-serif;
  }
  .envio { padding: 12px 16px; border-top: 1px solid #cfd8e3; }
  .envio:first-child { border-top: 0; }
  .envio p { margin: 0 0 8px; font-size: 13.5px; }
  .acciones { display: flex; gap: 8px; flex-wrap: wrap; }
  button {
    font: inherit; font-size: 13px; padding: 6px 12px; border-radius: 6px;
    border: 1px solid #bcc7d4; background: #fff; color: #161e27; cursor: pointer;
  }
  button.principal { background: #235bc2; border-color: #235bc2; color: #fff; }
  button:disabled { opacity: .55; cursor: default; }
  .aviso { color: #b45309; }
`;

function asegurarBarra() {
  if (anfitrionBarra?.isConnected) return;
  anfitrionBarra = document.createElement("div");
  const raiz = anfitrionBarra.attachShadow({ mode: "closed" });
  const estilos = document.createElement("style");
  estilos.textContent = ESTILOS_BARRA;
  raiz.appendChild(estilos);
  listaBarra = document.createElement("div");
  listaBarra.className = "barra";
  listaBarra.setAttribute?.("role", "status");
  raiz.appendChild(listaBarra);
  document.documentElement.appendChild(anfitrionBarra);
}

function quitarFilaDeEnvio(fila) {
  fila.remove();
  filasDeEnvio.delete(fila.intento);
  entregasCerradas.add(fila.intento);
  if (filasDeEnvio.size === 0) quitarBarra();
}

function quitarBarra() {
  anfitrionBarra?.remove();
  anfitrionBarra = null;
  listaBarra = null;
}

// La persona se ha desconectado desde el popup: lo que hubiera en la barra no se
// enseña ni se ofrece a quien use después la pestaña.
function vaciarBarraDeEnvios() {
  barraVaciadaEn = ++ordenDeListas;
  filasDeEnvio.clear();
  entregasCerradas.clear();
  ultimaEntrega.clear();
  quitarBarra();
}

function boton(texto, principal, alPulsar) {
  const b = document.createElement("button");
  b.type = "button";
  b.textContent = texto;
  if (principal) b.className = "principal";
  b.addEventListener("click", alPulsar);
  return b;
}

function pintarPregunta(fila) {
  fila.replaceChildren();
  const texto = document.createElement("p");
  texto.textContent = `«${fila.documento}» está puesto en el formulario. Revísalo y pulsa Enviar en la plataforma; el estado en TALVEG no cambia hasta que lo confirmes.`;
  const botones = document.createElement("div");
  botones.className = "acciones";
  const enviado = boton("Lo he enviado", true, () => confirmarEnvioAsync(fila, enviado, noEnviado));
  const noEnviado = boton("No lo he enviado", false, () => descartarEnvioAsync(fila));
  botones.append(enviado, noEnviado);
  fila.acciones = botones;
  fila.append(texto, botones);
}

function parrafo(texto, clase) {
  const p = document.createElement("p");
  p.textContent = texto;
  if (clase) p.className = clase;
  return p;
}

function acciones(...botones) {
  const caja = document.createElement("div");
  caja.className = "acciones";
  caja.append(...botones);
  return caja;
}

function pintarMensaje(fila, mensaje, segundos) {
  fila.estado = "resultado";
  fila.replaceChildren();
  fila.appendChild(parrafo(mensaje));
  setTimeout(() => quitarFilaDeEnvio(fila), segundos * 1000);
}

// Se queda hasta que la persona lo cierre: puede pedirle que anote algo en otro sitio.
function pintarFinal(fila, mensaje) {
  fila.estado = "resultado";
  fila.replaceChildren();
  fila.append(parrafo(mensaje), acciones(boton("Cerrar", false, () => quitarFilaDeEnvio(fila))));
}

// ¿Se ha preguntado ya por una entrega posterior de la misma acreditación? Entonces lo de esta se dice con su nombre.
const esAnterior = (fila) => fila.orden < ultimaEntrega.get(fila.acreditacionId);

async function preguntarAlServiceWorker(mensaje) {
  try {
    return await chrome.runtime.sendMessage(mensaje);
  } catch (error) {
    // La página sigue con la versión de la extensión que ya no está: no hay a quién preguntar ni nada guardado.
    if (String(error.message).includes("Extension context invalidated"))
      return {
        ok: false,
        error: mensaje.accion === "deshacerEnvio"
          ? "La extensión se ha actualizado y no se ha podido deshacer. Corrígelo en Centro 360 y recarga la página."
          : "La extensión se ha actualizado. Si lo enviaste, anótalo en Centro 360 y recarga la página.",
      };
    return { ok: false, error: `No pudimos hablar con la extensión (${error.message}).` };
  }
}

async function confirmarEnvioAsync(fila, enviado, noEnviado) {
  enviado.disabled = true;
  noEnviado.disabled = true;
  enviado.textContent = "Anotando…";
  fila.estado = "confirmando";
  const resultado = await preguntarAlServiceWorker({ accion: "confirmarEnvio", intento: fila.intento });
  pintarConfirmacion(fila, resultado, enviado, noEnviado);
}

// Lo que se contestó a «Lo he enviado», se haya preguntado desde esta página o desde la que se recargó.
function pintarConfirmacion(fila, resultado, enviado, noEnviado) {
  const anterior = esAnterior(fila);
  const prefijo = anterior ? `Envío anterior de «${fila.documento}»: ` : "";

  if (resultado?.ok) {
    fila.estado = "resultado";
    fila.replaceChildren();
    fila.appendChild(parrafo(anterior
      ? `${prefijo}anotado en TALVEG como Pendiente de validar.`
      : "Anotado en TALVEG: Pendiente de validar."));
    if (resultado.puedeDeshacer) {
      const deshacer = boton("Deshacer", false, () => deshacerEnvioAsync(fila, deshacer));
      fila.appendChild(acciones(deshacer));
    }
    // Pasado el plazo, el aviso se va solo: ya se corrige desde Centro 360.
    fila.plazoDeshacer = setTimeout(() => quitarFilaDeEnvio(fila), SEGUNDOS_PARA_DESHACER * 1000);
    return;
  }

  const motivo = resultado?.error ?? "No pudimos anotarlo en TALVEG.";
  // Un rechazo definitivo llega ya con lo que procede hacer: a veces es no anotarlo a mano, y ahí no se añade nada.
  if (resultado?.definitivo) {
    pintarFinal(fila, anterior ? `${prefijo}${motivo}` : `«${fila.documento}»: ${motivo}`);
    return;
  }
  // Un fallo de una entrega ya sustituida no se puede reintentar: su pregunta ya no está guardada.
  if (anterior) {
    pintarFinal(fila, `${prefijo}${motivo}${motivo.includes("Centro 360") ? "" : " Si lo enviaste, anótalo en Centro 360."}`);
    return;
  }

  fila.estado = "pregunta";
  enviado.disabled = false;
  noEnviado.disabled = false;
  enviado.textContent = "Lo he enviado";
  fila.querySelector?.(".aviso")?.remove();
  fila.appendChild(parrafo(motivo, "aviso"));
}

async function deshacerEnvioAsync(fila, deshacer) {
  clearTimeout(fila.plazoDeshacer);
  deshacer.disabled = true;
  fila.estado = "deshaciendo";
  const resultado = await preguntarAlServiceWorker({ accion: "deshacerEnvio", intento: fila.intento });
  const texto = resultado?.ok
    ? "Deshecho: en TALVEG vuelve a estar como antes."
    : (resultado?.error ?? "No pudimos deshacerlo.");
  pintarMensaje(fila, esAnterior(fila) ? `Envío anterior de «${fila.documento}»: ${texto}` : texto, resultado?.ok ? 4 : 8);
}

async function descartarEnvioAsync(fila) {
  fila.estado = "resultado";
  fila.acciones.remove();
  const respuesta = await preguntarAlServiceWorker({ accion: "descartarEnvio", intento: fila.intento });
  if (respuesta?.yaResuelto) return pintarConfirmacion(fila, respuesta.yaResuelto);
  if (!respuesta?.ok)
    return pintarFinal(fila, `«${fila.documento}»: No se pudo comprobar el resultado. Revísalo en Centro 360.`);
  pintarMensaje(fila, "De acuerdo, no hemos anotado nada.", 4);
}

// Pregunta al service worker qué hay pendiente de confirmar en esta pestaña y
// añade a la barra lo que aún no tenga. Se llama al cargar la página y cuando
// el service worker avisa de que acaba de poner un documento.
async function mostrarEnviosPendientesAsync() {
  const pedidaEn = ++ordenDeListas;
  const resultado = await preguntarAlServiceWorker({ accion: "obtenerEnviosPendientes" });
  if (!resultado?.ok || !Array.isArray(resultado.pendientes)) return;
  if (pedidaEn < barraVaciadaEn) return;

  for (const pendiente of resultado.pendientes) {
    const { intento, acreditacionId, orden } = pendiente ?? {};
    if (typeof intento !== "string" || typeof acreditacionId !== "string") continue;
    if (filasDeEnvio.has(intento) || entregasCerradas.has(intento)) continue;
    // Una lista que llega tarde no devuelve la pregunta de una entrega ya sustituida.
    if (orden < ultimaEntrega.get(acreditacionId)) continue;
    ultimaEntrega.set(acreditacionId, orden);

    let aviso = null;
    for (const otra of [...filasDeEnvio.values()].filter((f) => f.acreditacionId === acreditacionId)) {
      if (otra.estado === "pregunta") {
        quitarFilaDeEnvio(otra);
        aviso = "Has vuelto a poner este documento. Responde sobre este último envío; si el anterior lo enviaste, anótalo en Centro 360 antes de enviar este.";
      } else if (otra.estado === "confirmando") {
        otra.acciones.remove(); // ya no hay nada que pulsar en ella; queda a la espera de su respuesta
        aviso ??= "Has vuelto a poner este documento. Responde sobre este último envío.";
      }
    }

    asegurarBarra();
    const fila = Object.assign(document.createElement("div"), {
      className: "envio", intento, acreditacionId, orden, estado: "pregunta",
      documento: String(pendiente.documento ?? "Documento"),
    });
    pintarPregunta(fila);
    if (aviso) fila.appendChild(parrafo(aviso, "aviso"));
    listaBarra.appendChild(fila);
    filasDeEnvio.set(intento, fila);
  }
}

mostrarEnviosPendientesAsync();

// --- Depositar el fichero -------------------------------------------------
chrome.runtime.onMessage.addListener((mensaje, _remitente, enviarRespuesta) => {
  // El service worker avisa al conectar y al desconectar. Sin esto, quien se
  // conecta con la pestaña del portal ya abierta tendría que recargarla para
  // que la extensión hiciera algo, sin ninguna pista de por qué.
  if (mensaje?.accion === "conexionCambiada") {
    // El aviso manda sobre cualquier consulta en vuelo: invalida su sello.
    selloDeConexion++;
    hayConexion = Boolean(mensaje.conectado);
    programarCaducidad(mensaje.expiraEnUtc);
    // Solo el «Desconectar» del popup borra los envíos. Si la conexión caduca, siguen
    // guardados y la barra se queda, para reintentar al volver a conectar.
    if (mensaje.enviosBorrados) vaciarBarraDeEnvios();

    // Al perder la conexión no se cierra el panel abierto. El clic que lo abrió
    // ya se consumió —el explorador del sistema no llegó a salir—, así que
    // cerrarlo de golpe dejaría al Gestor CAE sin panel y sin explorador,
    // mirando un campo que no responde. Se le dice qué ha pasado y se le deja
    // la salida «Buscar en mi equipo», que sigue en el pie.
    if (!hayConexion) avisarEnPanelDeConexionPerdida();
    enviarRespuesta({ ok: true });
    return true;
  }

  if (mensaje?.accion === "pedirConfirmacionEnvio") {
    mostrarEnviosPendientesAsync();
    enviarRespuesta({ ok: true });
    return true;
  }

  // El popup no tiene acceso al campo. Solo la última reserva de esta página
  // puede completarse. Cambiar de campo o recargar invalida la descarga.
  if (mensaje?.accion === "fijarCampo") {
    if (!campoDisponible() || !mensaje.campoId) {
      enviarRespuesta({ ok: false, error: "Pulsa primero el campo de archivo donde quieres el documento." });
    } else {
      campoIdVigente = mensaje.campoId;
      enviarRespuesta({ ok: true });
    }
    return true;
  }

  if (mensaje?.accion === "confirmarCaducidad" || mensaje?.accion === "confirmarFirma") {
    const sigueAqui = campoDisponible() && campoIdVigente && mensaje.campoId === campoIdVigente
      && mensaje.hostEsperado === location.hostname.toLowerCase();
    const motivo = mensaje.accion === "confirmarFirma"
      ? mensaje.avisoFirma
      : `Caducó el ${mensaje.caducadaEl.split("-").reverse().join("/")}.`;
    const confirmada = sigueAqui && motivo && window.confirm(
      `TALVEG · ${mensaje.nombreArchivo}\n${motivo}\n¿Quieres colocar esta copia en el portal de todos modos?`);
    enviarRespuesta({ confirmada: confirmada === true });
    return true;
  }

  if (mensaje?.accion !== "inyectarArchivo") return false;

  try {
    // La comprobación de Plataforma CAE se hizo en background.js con el host que
    // tenía la pestaña al empezar. Si la pestaña ha navegado desde entonces, el
    // archivo ya no se pone: el host se compara aquí, en el instante de inyectar.
    // Sin `hostEsperado` tampoco se inyecta (falla cerrado).
    const hostActual = String(location.hostname ?? "").toLowerCase();
    if (typeof mensaje.hostEsperado !== "string" || mensaje.hostEsperado.toLowerCase() !== hostActual) {
      enviarRespuesta({
        ok: false,
        error: "La pestaña ha cambiado de portal mientras se descargaba el documento, así que no se pone. Vuelve a elegirlo.",
      });
      return true;
    }

    // Sin respaldo al primer input de la página. Un formulario CAE tiene una
    // fila por tipo de documento, así que «el primero que haya» es casi
    // siempre el equivocado, y equivocarse aquí no da error: el portal acepta
    // el archivo y lo acredita contra otro requisito. Mejor no hacer nada y
    // decir por qué.
    if (!campoDisponible()) {
      enviarRespuesta({
        ok: false,
        error: "Pulsa primero el campo de archivo donde quieres el documento: la extensión lo deja exactamente ahí, y no adivina cuál es.",
      });
      return true;
    }

    if (!campoIdVigente || mensaje.campoId !== campoIdVigente) {
      enviarRespuesta({ ok: false, error: "El campo ha cambiado. Vuelve a elegir el documento." });
      return true;
    }
    const campo = campoElegido;
    campoIdVigente = null;
    const archivo = base64AArchivo(mensaje.base64, mensaje.nombreArchivo, mensaje.tipoMime);
    inyectarEnInput(campo, archivo);

    // El portal puede vaciar o reemplazar el campo al procesar input o change.
    setTimeout(() => {
      const retenido = campo.isConnected && campo.type === "file"
        && campo.files?.length === 1 && campo.files[0] === archivo;
      enviarRespuesta(retenido ? { ok: true }
        : { ok: false, error: "No podemos confirmar la subida. Comprueba si el portal ya ha recibido el archivo antes de volver a subirlo." });
    }, 0);
  } catch (error) {
    enviarRespuesta({ ok: false, error: `No pudimos rellenar el formulario (${error.message}).` });
  }

  return true;
});
