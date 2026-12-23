// Lo que el asistente ve y hace DENTRO de la página de la plataforma, según el
// contrato del paso del agente (demo local). Tres reglas que no dependen de lo
// que mande el servidor:
//   - nunca lee contraseñas, campos ocultos, cookies ni almacenamiento;
//   - nunca ejecuta código recibido: solo un catálogo cerrado de acciones;
//   - un botón que exige confirmación no se pulsa sin la autorización de la
//     persona y sin que el formulario siga igual (huella).
//
// Va envuelto en una función porque comparte mundo aislado con content.js, del que
// reutiliza base64AArchivo e inyectarEnInput para adjuntar.
(() => {
  const config = globalThis.TALVEG_AGENTE;
  if (!config?.activo || !config.origenesPortal.includes(location.origin)) return;

  const SELECTOR = "input, select, textarea, button, a[href]";
  // Contrato, regla 8: ni bajas, ni desasignaciones, ni sustituciones.
  const PROHIBIDO = /(\bbaja\b|desasign|sustitu|reemplaz|elimin|borrar|\bquitar\b|anular|revocar)/i;

  const pagina = crypto.randomUUID(); // distingue una carga de la página de la siguiente
  const refDeNodo = new WeakMap();
  const nodoDeRef = new Map();
  const contadores = { e: 0, f: 0, o: 0 };
  let tareaParada = null;

  // Referencias estables: releer no cambia la de un elemento que sigue ahí.
  function referencia(nodo, prefijo) {
    let ref = refDeNodo.get(nodo);
    if (!ref) {
      ref = `${prefijo}${++contadores[prefijo]}`;
      refDeNodo.set(nodo, ref);
      nodoDeRef.set(ref, nodo);
    }
    return ref;
  }

  const textoDe = (nodo) => String(nodo?.innerText ?? nodo?.textContent ?? "").replace(/\s+/g, " ").trim();
  const atributo = (el, nombre) => el.getAttribute(nombre) ?? "";
  const visible = (el) => el.getClientRects().length > 0 && getComputedStyle(el).visibility !== "hidden";

  // null = no se lee ni se toca. Se decide por el tipo ANTES de mirar ningún valor.
  function tipoDe(el) {
    const etiqueta = el.tagName.toUpperCase();
    if (etiqueta === "A") return "enlace";
    if (etiqueta === "BUTTON") return "boton";
    if (etiqueta === "SELECT") return "lista";
    if (etiqueta === "TEXTAREA") return "texto";
    if (etiqueta !== "INPUT") return null;
    const tipo = String(el.type ?? "text").toLowerCase();
    if (tipo === "password" || tipo === "hidden") return null;
    if (/password|cc-|one-time-code/i.test(atributo(el, "autocomplete"))) return null;
    if (["submit", "button", "image", "reset"].includes(tipo)) return "boton";
    if (tipo === "checkbox" || tipo === "radio") return "casilla";
    if (tipo === "file") return "archivo";
    if (tipo === "date") return "fecha";
    return "texto";
  }

  const controles = () => [...document.querySelectorAll(SELECTOR)].filter((el) => tipoDe(el) && visible(el));

  function etiquetaDe(el) {
    const tipo = tipoDe(el);
    const propia = atributo(el, "aria-label");
    const candidatas = tipo === "boton" || tipo === "enlace"
      ? [propia, textoDe(el), el.tagName.toUpperCase() === "INPUT" ? el.value : "", atributo(el, "title")]
      : [propia, textoDe(el.labels?.[0]), atributo(el, "placeholder"), atributo(el, "name"), atributo(el, "title")];
    return String(candidatas.find((c) => c) ?? "").slice(0, 200);
  }

  function valorDe(el, tipo) {
    if (tipo === "boton" || tipo === "enlace") return "";
    if (tipo === "casilla") return el.checked ? "marcada" : "";
    if (tipo === "archivo") return [...(el.files ?? [])].map((f) => f.name).join(", ");
    if (tipo === "lista") return el.value ? textoDe(el.options[el.selectedIndex]) : "";
    return String(el.value ?? "").slice(0, 200);
  }

  function mismoOrigen(url) {
    try {
      const destino = new URL(url, location.href);
      return (destino.protocol === "http:" || destino.protocol === "https:") && destino.origin === location.origin;
    } catch {
      return false;
    }
  }

  // Falso solo en el envío de un formulario GET (buscar) y en un enlace normal del
  // mismo origen. Ante la duda, verdadero.
  function exigeConfirmacion(el, tipo) {
    if (tipo === "enlace") {
      const destino = atributo(el, "href");
      return !mismoOrigen(destino) || destino.startsWith("#") || Boolean(el.getAttribute("onclick"))
        || Boolean(el.getAttribute("role"));
    }
    if (tipo !== "boton") return false;
    const porDefecto = el.tagName.toUpperCase() === "BUTTON" ? "submit" : "";
    const tipoBoton = (atributo(el, "type") || porDefecto).toLowerCase();
    if (!el.form || (tipoBoton !== "submit" && tipoBoton !== "image")) return true;
    const metodo = (atributo(el, "formmethod") || atributo(el.form, "method") || "get").toLowerCase();
    return metodo !== "get" || !destinoPropio(el) || Boolean(el.getAttribute("onclick"));
  }

  const destinoPropio = (el) =>
    mismoOrigen(atributo(el, "formaction") || atributo(el.form, "action") || location.href);

  // Lo que cubre la huella: texto visible del formulario, valores visibles y nombres
  // de archivo. Síncrono a propósito: se vuelve a comparar justo antes de pulsar.
  function contenidoDe(formulario) {
    return JSON.stringify([
      textoDe(formulario),
      controles()
        .filter((el) => el.form === formulario)
        .map((el) => [tipoDe(el), etiquetaDe(el), valorDe(el, tipoDe(el))]),
    ]);
  }

  async function sha256(texto) {
    const resumen = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(texto));
    return [...new Uint8Array(resumen)].map((b) => b.toString(16).padStart(2, "0")).join("");
  }

  async function leerPagina() {
    const formularios = [];
    for (const formulario of [...document.querySelectorAll("form")].filter(visible)) {
      formularios.push({
        ref: referencia(formulario, "f"),
        metodo: (atributo(formulario, "method") || "get").toLowerCase(),
        texto: textoDe(formulario).slice(0, 1500),
        huella: await sha256(contenidoDe(formulario)),
      });
    }

    const elementos = controles().slice(0, 150).map((el) => {
      const tipo = tipoDe(el);
      return {
        ref: referencia(el, "e"),
        tipo,
        etiqueta: etiquetaDe(el),
        formulario: el.form ? referencia(el.form, "f") : null,
        valor: valorDe(el, tipo),
        opciones: tipo === "lista"
          ? [...el.options].map((o) => ({ ref: referencia(o, "o"), texto: textoDe(o) }))
          : [],
        deshabilitado: Boolean(el.disabled),
        exigeConfirmacion: exigeConfirmacion(el, tipo),
      };
    });

    return {
      url: location.href,
      titulo: document.title,
      texto: String(document.body?.innerText ?? "").slice(0, 6000),
      formularios,
      elementos,
    };
  }

  const fallo = (detalle) => ({ ok: false, detalle });

  function escribir(el, valor) {
    const escritor = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(el), "value")?.set;
    if (escritor) escritor.call(el, valor);
    else el.value = valor;
    el.dispatchEvent(new Event("input", { bubbles: true }));
    el.dispatchEvent(new Event("change", { bubbles: true }));
  }

  async function ejecutar({ tareaId, orden: accion, autorizacion, archivo }) {
    const parada = () => tareaParada === tareaId;
    if (parada()) return fallo("La gestión está parada.");

    if (accion.tipo === "irA") {
      if (!mismoOrigen(accion.url)) return fallo("Esa dirección es de otro sitio.");
      location.assign(new URL(accion.url, location.href).href);
      return { ok: true, detalle: "" };
    }

    const el = nodoDeRef.get(accion.ref);
    const tipo = el?.isConnected && visible(el) ? tipoDe(el) : null;
    if (!tipo) return fallo("Ese elemento ya no está en la página.");
    if (el.disabled) return fallo("Ese elemento está desactivado.");

    switch (accion.tipo) {
      case "rellenar":
        if (tipo !== "texto" && tipo !== "fecha") return fallo("Ahí no se puede escribir.");
        escribir(el, String(accion.valor ?? ""));
        return { ok: true, detalle: "" };

      case "elegir": {
        const opcion = nodoDeRef.get(accion.opcionRef);
        if (tipo !== "lista" || !opcion || ![...el.options].includes(opcion))
          return fallo("Esa opción no está en la lista.");
        escribir(el, opcion.value);
        return { ok: true, detalle: "" };
      }

      case "adjuntar":
        if (tipo !== "archivo" || !archivo) return fallo("Ahí no se puede adjuntar el documento.");
        inyectarEnInput(el, base64AArchivo(archivo.base64, archivo.nombre, "application/pdf"));
        return { ok: true, detalle: "" };

      case "pulsar": {
        if (tipo !== "boton" && tipo !== "enlace" && tipo !== "casilla") return fallo("Eso no se pulsa.");
        if (PROHIBIDO.test(etiquetaDe(el))) return fallo("El asistente no da de baja, quita ni sustituye nada.");
        if (tipo === "enlace" && !mismoOrigen(atributo(el, "href"))) return fallo("Ese enlace lleva a otro sitio.");
        if (tipo === "boton" && el.form && !destinoPropio(el)) return fallo("Ese formulario se envía a otro sitio.");

        if (exigeConfirmacion(el, tipo)) {
          if (!autorizacion || autorizacion.ref !== accion.ref || !el.form)
            return fallo("Ese botón necesita tu confirmación.");
          const contenido = contenidoDe(el.form);
          if (await sha256(contenido) !== autorizacion.huella)
            return fallo("El formulario ha cambiado, así que no se envía.");
          // Desde aquí hasta el clic no hay ningún await: nada puede cambiar en medio.
          if (parada()) return fallo("La gestión está parada.");
          if (!el.isConnected || contenidoDe(el.form) !== contenido)
            return fallo("El formulario ha cambiado, así que no se envía.");
        }

        const archivos = el.form
          ? controles().filter((c) => c.form === el.form && tipoDe(c) === "archivo")
              .flatMap((c) => [...(c.files ?? [])].map((f) => f.name))
          : [];
        el.click();
        return { ok: true, detalle: "", archivos };
      }

      default:
        return fallo("Acción no admitida.");
    }
  }

  // --- La barra -------------------------------------------------------------
  // Shadow DOM cerrado, mismo patrón visual que la barra de «Lo he enviado». Va
  // abajo a la izquierda para no taparla.
  const ESTILOS = `
    :host { all: initial !important; }
    .barra {
      position: fixed; left: 16px; bottom: 16px; z-index: 2147483647;
      width: min(420px, calc(100vw - 32px)); box-sizing: border-box; padding: 12px 16px;
      background: #fff; color: #15191b; border: 1px solid #e3e2dc; border-radius: 10px;
      box-shadow: 0 12px 32px rgba(0,0,0,.18); font: 14px/1.4 system-ui, sans-serif;
    }
    p { margin: 0 0 8px; font-size: 13.5px; white-space: pre-line; }
    h2 { margin: 0 0 6px; font-size: 15px; }
    .acciones { display: flex; gap: 8px; flex-wrap: wrap; }
    button {
      font: inherit; font-size: 13px; padding: 6px 12px; border-radius: 6px;
      border: 1px solid #c9c8c0; background: #fff; color: #15191b; cursor: pointer;
    }
    button.principal { background: #1d5b57; border-color: #1d5b57; color: #fff; }
  `;

  let anfitrion = null;
  let caja = null;
  let latido = null;

  function crear(etiqueta, texto, clase) {
    const nodo = document.createElement(etiqueta);
    if (texto) nodo.textContent = texto;
    if (clase) nodo.className = clase;
    return nodo;
  }

  function boton(texto, clase, alPulsar) {
    const b = crear("button", texto, clase);
    b.type = "button";
    b.addEventListener("click", alPulsar);
    return b;
  }

  function quitarBarra() {
    clearInterval(latido);
    anfitrion?.remove();
    anfitrion = null;
    caja = null;
  }

  function asegurarBarra() {
    if (anfitrion?.isConnected) return;
    anfitrion = document.createElement("div");
    const raiz = anfitrion.attachShadow({ mode: "closed" });
    raiz.appendChild(crear("style", ESTILOS));
    caja = crear("div", "", "barra");
    caja.setAttribute("role", "status");
    raiz.appendChild(caja);
    document.documentElement.appendChild(anfitrion);
  }

  const avisar = (mensaje) => chrome.runtime.sendMessage(mensaje).catch(() => {});

  function parar(tareaId) {
    tareaParada = tareaId; // corta aquí mismo, sin esperar a nadie
    avisar({ accion: "agenteParar", tareaId });
    pintarBarra({ tareaId, modo: "fin", texto: "Parado. No se ha hecho nada más." });
  }

  function pintarBarra({ tareaId, modo, texto, titulo, detalle, confirmacionId }) {
    if (tareaParada === tareaId && modo !== "fin") return;
    clearInterval(latido);
    asegurarBarra();
    caja.replaceChildren();
    const acciones = crear("div", "", "acciones");

    if (modo === "confirmar") {
      let respondida = false;
      const responder = (aceptada) => (evento) => {
        // La página no puede confirmar por la persona.
        if (!evento.isTrusted || respondida) return;
        respondida = true;
        avisar({ accion: "agenteConfirmar", tareaId, confirmacionId, aceptada });
      };
      caja.append(crear("h2", titulo), crear("p", detalle));
      acciones.append(
        boton("Confirmar", "principal", responder(true)),
        boton("No enviar", "", responder(false)),
        boton("Parar", "", () => parar(tareaId)));
    } else if (modo === "progreso") {
      caja.append(crear("p", texto));
      acciones.append(boton("Parar", "", () => parar(tareaId)));
      // Si Chrome duerme el service worker a mitad, esto lo despierta y la gestión sigue.
      latido = setInterval(() => avisar({ accion: "agenteLatido", tareaId }), 5000);
    } else {
      caja.append(crear("p", texto));
      acciones.append(boton("Cerrar", "", quitarBarra));
    }
    caja.appendChild(acciones);
  }

  chrome.runtime.onMessage.addListener((mensaje, _remitente, responder) => {
    if (mensaje?.accion === "agenteLeer") {
      leerPagina().then(
        (lectura) => responder({ ok: true, lectura, pagina }),
        (error) => responder({ ok: false, detalle: error.message }));
      return true;
    }
    if (mensaje?.accion === "agenteEjecutar") {
      ejecutar(mensaje).then(responder, (error) => responder(fallo(error.message)));
      return true;
    }
    if (mensaje?.accion === "agenteBarra") {
      pintarBarra(mensaje);
      responder({ ok: true });
      return true;
    }
    return false;
  });

  avisar({ accion: "agentePaginaLista", url: location.href });
})();
