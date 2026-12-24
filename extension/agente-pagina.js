// Lo que el asistente ve y hace DENTRO de la página de la plataforma, según el
// contrato del paso del agente (demo local). Cuatro reglas que no dependen de lo
// que mande el servidor:
//   - nunca lee contraseñas, campos ocultos, cookies ni almacenamiento;
//   - solo lee el texto que vería una persona en la página, y no pulsa lo que
//     una persona no vería;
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

  // --- Lo que ve una persona --------------------------------------------------
  // El texto que nadie puede ver (transparente, minúsculo, del color del fondo,
  // recortado o fuera de la página) no se lee. Ante la duda —una imagen de fondo,
  // un color que no se sabe interpretar— el texto se da por visible: perder texto
  // legítimo dejaría al asistente sin entender la página.
  const OPACIDAD_MINIMA = 0.1;
  const ALTO_MINIMO = 7; // px de una línea; el texto legible más pequeño ronda los 10
  const CONTRASTE_MINIMO = 1.25; // WCAG pide 4,5; el gris más claro en uso ronda 1,6
  const DIFERENCIA_MINIMA = 48; // por canal: rojo sobre verde contrasta poco y se lee

  const colores = new Map();
  let lienzo = null;

  // [r, g, b, alfa] o null si no se sabe interpretar.
  function colorDe(texto) {
    const rgb = /^rgba?\(([\d.]+), ([\d.]+), ([\d.]+)(?:, ([\d.]+))?\)$/.exec(texto ?? "");
    if (rgb) return [Number(rgb[1]), Number(rgb[2]), Number(rgb[3]), Number(rgb[4] ?? 1)];
    if (!colores.has(texto)) {
      let color = null;
      try {
        // oklch(), color()…: lo convierte el navegador pintando un píxel.
        lienzo ??= new OffscreenCanvas(1, 1).getContext("2d", { willReadFrequently: true });
        lienzo.clearRect(0, 0, 1, 1);
        lienzo.fillStyle = texto;
        lienzo.fillRect(0, 0, 1, 1);
        const [r, g, b, a] = lienzo.getImageData(0, 0, 1, 1).data;
        color = [r, g, b, a / 255];
      } catch { /* sin conversión: no se sabe */ }
      colores.set(texto, color);
    }
    return colores.get(texto);
  }

  const mezclar = ([r, g, b, a], fondo) => [r, g, b].map((c, i) => c * a + fondo[i] * (1 - a)).concat(1);

  function luminancia(color) {
    const [r, g, b] = color.slice(0, 3).map((c) => (c / 255 <= 0.04045 ? c / 255 / 12.92 : ((c / 255 + 0.055) / 1.055) ** 2.4));
    return 0.2126 * r + 0.7152 * g + 0.0722 * b;
  }

  function seDistinguen(uno, otro) {
    const [claro, oscuro] = [luminancia(uno), luminancia(otro)].sort((a, b) => b - a);
    return (claro + 0.05) / (oscuro + 0.05) >= CONTRASTE_MINIMO
      || [0, 1, 2].some((i) => Math.abs(uno[i] - otro[i]) >= DIFERENCIA_MINIMA);
  }

  // Los colores de una capa de imagen: [] si no pinta nada, null si no se sabe.
  function coloresDeImagen(imagen) {
    if (!imagen || imagen === "none") return [];
    if (/url\(|image|element\(|paint\(/i.test(imagen)) return null;
    const tonos = (imagen.match(/rgba?\([^)]*\)/g) ?? []).map(colorDe);
    if (tonos.length === 0) return null;
    if (tonos.every((c) => c[3] === 0)) return [];
    return tonos.every((c) => c[3] >= 0.99) ? tonos : null;
  }

  // Recortes que dejan un elemento en nada, el patrón de los textos solo para lectores.
  function recortadoDelTodo(estilo) {
    const clip = /^rect\(([-\d.]+)px, ([-\d.]+)px, ([-\d.]+)px, ([-\d.]+)px\)$/.exec(estilo.clip ?? "");
    if (clip && estilo.position !== "static" && (clip[2] - clip[4] <= 1 || clip[3] - clip[1] <= 1)) return true;
    const inset = /^inset\(([\d.]+)%/.exec(estilo.clipPath ?? "");
    return Boolean(inset && Number(inset[1]) >= 50) || /^circle\(0(px|%)?[ )]/.test(estilo.clipPath ?? "");
  }

  // Una mirada a la página: guarda los estilos ya consultados, así que vale para
  // una sola lectura y no se conserva entre dos.
  function mirar() {
    const estilos = new Map();
    const opacidades = new Map();
    const rango = document.createRange();
    let pintados = null;

    const estilo = (el) => {
      if (!estilos.has(el)) estilos.set(el, getComputedStyle(el));
      return estilos.get(el);
    };

    function opacidad(el) {
      if (!el) return 1;
      if (!opacidades.has(el)) opacidades.set(el, Number(estilo(el).opacity ?? 1) * opacidad(el.parentElement));
      return opacidades.get(el);
    }

    function fondoDeLaPagina() {
      const esquema = getComputedStyle(document.documentElement).colorScheme ?? "";
      const oscuro = /dark/.test(esquema) && (!/light/.test(esquema) || matchMedia("(prefers-color-scheme: dark)").matches);
      return oscuro ? [18, 18, 18, 1] : [255, 255, 255, 1];
    }

    // Los colores que puede haber detrás del texto de un elemento, o null si no se sabe.
    function fondosDe(el) {
      const capas = [];
      let bases = null;
      for (let nodo = el; nodo && !bases; nodo = nodo.parentElement) {
        const { backgroundColor, backgroundImage, backgroundClip } = estilo(nodo);
        if (/text/.test(backgroundClip ?? "")) continue; // pinta las letras, no lo de detrás
        const imagen = coloresDeImagen(backgroundImage);
        const color = colorDe(backgroundColor);
        if (!imagen || !color) return null;
        if (imagen.length) bases = imagen;
        else if (color[3] >= 0.99) bases = [color];
        else if (color[3] > 0) capas.unshift(color);
      }
      return (bases ?? [fondoDeLaPagina()]).map((base) => capas.reduce((fondo, capa) => mezclar(capa, fondo), base));
    }

    // Lo que pinta un fondo sin ser antepasado del texto: una foto o un velo colocados detrás.
    function destacaSobre(tinta, { backgroundColor, backgroundImage }) {
      const imagen = coloresDeImagen(backgroundImage);
      const color = colorDe(backgroundColor);
      return !imagen || !color || imagen.some((c) => seDistinguen(tinta, c)) || (color[3] > 0.1 && seDistinguen(tinta, color));
    }

    function fondoAjeno(el, tinta, caja) {
      for (let nodo = el; nodo; nodo = nodo.parentElement) {
        for (const parte of ["::before", "::after"]) {
          const adorno = getComputedStyle(nodo, parte);
          if (adorno.content && !["none", "normal"].includes(adorno.content) && destacaSobre(tinta, adorno)) return true;
        }
      }
      pintados ??= [...document.querySelectorAll("body *")].filter((otro) =>
        /^(img|video|canvas|svg|picture)$/i.test(otro.tagName) || estilo(otro).backgroundImage !== "none"
        || (colorDe(estilo(otro).backgroundColor)?.[3] ?? 1) > 0.1);
      const [x, y] = [(caja.left + caja.right) / 2, (caja.top + caja.bottom) / 2];
      return pintados.some((otro) => {
        if (otro.contains(el) || el.contains(otro) || opacidad(otro) < OPACIDAD_MINIMA) return false;
        const r = otro.getBoundingClientRect();
        return r.left <= x && x <= r.right && r.top <= y && y <= r.bottom
          && (/^(img|video|canvas|svg|picture)$/i.test(otro.tagName) || destacaSobre(tinta, estilo(otro)));
      });
    }

    function colorSeVe(el, caja) {
      const { webkitTextFillColor, color, backgroundClip } = estilo(el);
      const tinta = colorDe(webkitTextFillColor || color);
      if (!tinta || (tinta[3] < 1 && /text/.test(backgroundClip ?? ""))) return true;
      const fondos = fondosDe(el);
      if (!fondos || fondos.some((fondo) => seDistinguen(mezclar(tinta, fondo), fondo))) return true;
      return tinta[3] >= OPACIDAD_MINIMA && fondoAjeno(el, tinta, caja);
    }

    // Si una persona puede llegar a ver esa caja, aunque tenga que desplazarse: ni
    // recortada por un contenedor ni fuera de la página.
    function alcanzable(el, { left, top, right, bottom }) {
      let colocacion = "";
      for (let nodo = el; nodo; nodo = nodo.parentElement) {
        const propio = estilo(nodo);
        if (recortadoDelTodo(propio)) return false;
        if (nodo === document.body || nodo === document.documentElement) continue; // desplazan la ventana
        const contiene = colocacion === ""
          || (colocacion === "absolute" && (propio.position !== "static" || (propio.transform ?? "none") !== "none"));
        if (!contiene) continue;
        colocacion = "";
        const [enX, enY] = [propio.overflowX ?? "visible", propio.overflowY ?? "visible"];
        if (propio.display !== "inline" && (enX !== "visible" || enY !== "visible")) {
          const caja = nodo.getBoundingClientRect();
          if (/auto|scroll/.test(enX)) {
            if (propio.direction !== "rtl" && right - caja.left + nodo.scrollLeft <= 0) return false;
            [left, right] = [caja.left, caja.right];
          } else if (enX !== "visible") [left, right] = [Math.max(left, caja.left), Math.min(right, caja.right)];
          if (/auto|scroll/.test(enY)) {
            if (bottom - caja.top + nodo.scrollTop <= 0) return false;
            [top, bottom] = [caja.top, caja.bottom];
          } else if (enY !== "visible") [top, bottom] = [Math.max(top, caja.top), Math.min(bottom, caja.bottom)];
          if (right - left <= 1 || bottom - top <= 1) return false;
        }
        if (propio.position === "absolute" || propio.position === "fixed") colocacion = propio.position;
      }

      if (colocacion === "fixed") return right > 0 && bottom > 0 && left < innerWidth && top < innerHeight;
      const raiz = document.documentElement;
      const x = scrollX + (document.body?.scrollLeft || 0);
      const y = scrollY + (document.body?.scrollTop || 0);
      const sinDesplazarX = [raiz, document.body].some((n) => n && /hidden|clip/.test(estilo(n).overflowX ?? ""));
      const ancho = sinDesplazarX ? raiz.clientWidth : raiz.scrollWidth;
      return (raiz.dir === "rtl" || right + x > 0) && bottom + y > 0 && !(left + x >= ancho);
    }

    function textoSeVe(nodo) {
      const el = nodo.parentElement;
      if ((estilo(el).visibility ?? "visible") !== "visible" || opacidad(el) < OPACIDAD_MINIMA) return false;
      if (el.checkVisibility?.() === false && estilo(el).display !== "contents") return false; // content-visibility: hidden
      rango.selectNodeContents(nodo);
      const linea = [...rango.getClientRects()].find((r) => r.width > 0 && r.height > 0);
      if (!linea || linea.height < ALTO_MINIMO) return false;
      const caja = rango.getBoundingClientRect();
      return alcanzable(el, caja) && colorSeVe(el, caja);
    }

    // El innerText de un elemento, solo con lo que se ve.
    function textoVisible(raiz) {
      const trozos = [];
      const recorrer = (nodo) => {
        if (nodo.nodeType === 3) {
          if (!nodo.nodeValue.trim()) trozos.push(" ");
          else if (textoSeVe(nodo)) trozos.push(nodo.nodeValue.replace(/\s+/g, " "));
          return;
        }
        if (nodo.nodeType !== 1 || /^(script|style|noscript|template|textarea)$/i.test(nodo.tagName)) return;
        const { display } = estilo(nodo);
        if (display === "none") return;
        if (/^br$/i.test(nodo.tagName)) return void trozos.push("\n");
        if (/^select$/i.test(nodo.tagName)) {
          // Las opciones no tienen caja propia mientras la lista está cerrada.
          if (visible(nodo) && opacidad(nodo) >= OPACIDAD_MINIMA) trozos.push("\n", [...nodo.options].map(textoDe).join("\n"), "\n");
          return;
        }
        const separador = display === "table-cell" ? "\t" : /^(inline|contents)/.test(display ?? "inline") ? "" : "\n";
        trozos.push(separador);
        // Un desplegable cerrado solo enseña su resumen.
        const cerrado = /^details$/i.test(nodo.tagName) && !nodo.open;
        (cerrado ? [...nodo.children].filter((h) => /^summary$/i.test(h.tagName)).slice(0, 1) : nodo.childNodes).forEach(recorrer);
        trozos.push(separador);
      };
      recorrer(raiz);
      return trozos.join("").replace(/[^\S\n]+/g, " ").replace(/ ?\n\s*/g, "\n").trim();
    }

    // Un botón o un enlace que una persona no encontraría no existe para el asistente.
    // Los campos no pasan por aquí: muchos portales esconden el de archivo tras un botón
    // propio, y lo que lleven dentro se envía igual, así que hay que comprobarlo.
    function mandoSeVe(el) {
      let caja = el.getBoundingClientRect();
      if (caja.width <= 1 || caja.height <= 1) caja = [...(el.children ?? [])].map((h) => h.getBoundingClientRect())
        .find((r) => r.width > 1 && r.height > 1) ?? caja;
      if (opacidad(el) < OPACIDAD_MINIMA || !alcanzable(el, caja)) return false;
      return !textoDe(el) || textoVisible(el) !== "" || tieneDibujo(el);
    }

    const tieneDibujo = (el) => Boolean(el.querySelector("img, svg, canvas, picture, i"))
      || estilo(el).backgroundImage !== "none"
      || ["::before", "::after"].some((p) => !["none", "normal", undefined].includes(getComputedStyle(el, p).content));

    return { textoVisible, mandoSeVe };
  }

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

  const esMando = (tipo) => tipo === "boton" || tipo === "enlace";
  const disponible = (el, mirada) => visible(el) && (!esMando(tipoDe(el)) || mirada.mandoSeVe(el));
  const controles = (mirada = mirar()) =>
    [...document.querySelectorAll(SELECTOR)].filter((el) => tipoDe(el) && disponible(el, mirada));

  // Un control puede tener el rótulo solo para lectores de pantalla: a falta de texto
  // visible vale ese, porque sin rótulo no se sabría qué es.
  function etiquetaDe(el, mirada = mirar()) {
    const rotulo = (nodo) => nodo ? mirada.textoVisible(nodo).replace(/\s+/g, " ") || textoDe(nodo) : "";
    const tipo = tipoDe(el);
    const propia = atributo(el, "aria-label");
    const candidatas = esMando(tipo)
      ? [propia, rotulo(el), el.tagName.toUpperCase() === "INPUT" ? el.value : "", atributo(el, "title")]
      : [propia, rotulo(el.labels?.[0]), atributo(el, "placeholder"), atributo(el, "name"), atributo(el, "title")];
    return String(candidatas.find((c) => c) ?? "").slice(0, 200);
  }

  function valorDe(el, tipo) {
    if (esMando(tipo)) return "";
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

  // Lo que cubre la huella: todo el texto del formulario (también el que no se ve),
  // valores visibles y nombres de archivo. Síncrono a propósito: se vuelve a comparar
  // justo antes de pulsar.
  function contenidoDe(formulario) {
    const mirada = mirar();
    return JSON.stringify([
      textoDe(formulario),
      controles(mirada)
        .filter((el) => el.form === formulario)
        .map((el) => [tipoDe(el), etiquetaDe(el, mirada), valorDe(el, tipoDe(el))]),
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
        texto: mirar().textoVisible(formulario).replace(/\s+/g, " ").slice(0, 1500),
        huella: await sha256(contenidoDe(formulario)),
      });
    }

    const mirada = mirar(); // después del último await: nada cambia mientras se lee
    const elementos = controles(mirada).slice(0, 150).map((el) => {
      const tipo = tipoDe(el);
      return {
        ref: referencia(el, "e"),
        tipo,
        etiqueta: etiquetaDe(el, mirada),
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
      texto: document.body ? mirada.textoVisible(document.body).slice(0, 6000) : "",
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
    const tipo = el?.isConnected && disponible(el, mirar()) ? tipoDe(el) : null;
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
        if (PROHIBIDO.test(`${etiquetaDe(el)} ${textoDe(el)}`)) return fallo("El asistente no da de baja, quita ni sustituye nada.");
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
    /* «Parar» va siempre primero y en la esquina que no se mueve: la barra crece hacia arriba y, si los
       botones no caben en una fila, los demás suben. Donde está «Parar» no sale nunca otro botón. */
    .acciones { display: flex; gap: 8px; flex-wrap: wrap-reverse; }
    .aparte { margin-left: auto; }
    /* Sin sitio para esta barra y la de «Lo he enviado» una junto a otra, esta va arriba y crece hacia abajo. */
    @media (max-width: 880px) {
      .barra { top: 16px; bottom: auto; display: flex; flex-direction: column; }
      .acciones { order: -1; flex-wrap: wrap; margin-bottom: 8px; }
    }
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
        boton("Parar", "", () => parar(tareaId)),
        boton("Confirmar", "principal", responder(true)),
        boton("No enviar", "", responder(false)));
    } else if (modo === "progreso") {
      caja.append(crear("p", texto));
      acciones.append(boton("Parar", "", () => parar(tareaId)));
      // Si Chrome duerme el service worker a mitad, esto lo despierta y la gestión sigue.
      latido = setInterval(() => avisar({ accion: "agenteLatido", tareaId }), 5000);
    } else {
      caja.append(crear("p", texto));
      acciones.append(boton("Cerrar", "aparte", quitarBarra));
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
