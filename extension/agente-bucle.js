// El bucle del asistente en el service worker: crear tarea, leer, pedir el paso,
// ejecutar y repetir (contrato del paso del agente, demo local).
//
// Sin `import` ni `export`: background.js llama a globalThis.crearAgente con sus
// funciones, así que la conexión, el Tenant y la entrega de archivo son los de
// siempre. El estado vive en chrome.storage.session, por pestaña, y el bucle se
// puede retomar tras un reinicio del service worker.
globalThis.crearAgente = function crearAgente(app) {
  const config = globalThis.TALVEG_AGENTE;
  const CLAVE = "agenteTareas";
  const TOPE_PASOS = 40;
  const pausaMs = config?.pausaMs ?? 1200;

  const enMarcha = new Set(); // pestañas con un bucle o una confirmación en curso
  const creando = new Set();
  const generaciones = new Map(); // sube al parar: lo que iba en vuelo se descarta
  const generacionDe = (id) => generaciones.get(id) ?? 0;
  const esperar = (ms) => new Promise((resolver) => setTimeout(resolver, ms));
  const origenDe = (url) => {
    try {
      return new URL(url).origin;
    } catch {
      return null;
    }
  };
  const esPortal = (url) => Boolean(config?.activo) && config.origenesPortal.includes(origenDe(url));

  let cola = Promise.resolve();
  function enSerie(tarea) {
    const resultado = cola.then(tarea);
    cola = resultado.catch(() => {});
    return resultado;
  }

  const todas = async () => (await chrome.storage.session.get(CLAVE))?.[CLAVE] ?? {};
  const leerTarea = (idPestana) => enSerie(async () => (await todas())[String(idPestana)] ?? null);

  // Solo escribe si la tarea sigue siendo la misma y nadie la ha parado entretanto.
  function guardar(idPestana, tarea, generacion) {
    return enSerie(async () => {
      if (generacion !== generacionDe(idPestana)) return false;
      const mapa = await todas();
      mapa[String(idPestana)] = tarea;
      await chrome.storage.session.set({ [CLAVE]: mapa });
      return true;
    });
  }

  function borrar(idPestana) {
    return enSerie(async () => {
      const mapa = await todas();
      delete mapa[String(idPestana)];
      await chrome.storage.session.set({ [CLAVE]: mapa });
    });
  }

  const barra = (idPestana, tareaId, datos) =>
    chrome.tabs.sendMessage(idPestana, { accion: "agenteBarra", tareaId, ...datos }).catch(() => {});

  function pedir(tarea, ruta, cuerpo) {
    return app.peticionAutenticada(ruta, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(cuerpo),
    }, tarea.tenantId);
  }

  // Se avisa al servidor sin esperar respuesta: parar no depende de que conteste.
  function avisarParada(tarea) {
    pedir(tarea, `/extension/agente/tareas/${tarea.tareaId}/parada`, { estado: tarea.estado }).catch(() => {});
  }

  // Parar de inmediato (contrato, regla 7): la generación sube antes de cualquier await.
  async function detener(idPestana, texto) {
    generaciones.set(idPestana, generacionDe(idPestana) + 1);
    const tarea = await leerTarea(idPestana);
    if (!tarea) return { ok: true };
    await borrar(idPestana);
    avisarParada(tarea);
    await barra(idPestana, tarea.tareaId, { modo: "fin", texto });
    return { ok: true };
  }

  async function terminar(idPestana, tareaId, texto) {
    await borrar(idPestana);
    await barra(idPestana, tareaId, { modo: "fin", texto });
  }

  // Lo que ha cambiado fuera y obliga a parar. null = se puede seguir.
  async function motivoParaParar(tarea) {
    const datos = await chrome.storage.session.get("tenantSeleccionado");
    if ((datos?.tenantSeleccionado ?? null) !== tarea.tenantId)
      return "Ha cambiado la empresa gestionada o la conexión, así que se ha parado.";
    return null;
  }

  function textoDeError(estado) {
    if (estado === 404) return "El asistente no está disponible para esta gestión.";
    if (estado === 409) return "La gestión ha caducado. Vuelve a pulsar «Tramitar».";
    if (estado === 429) return "Demasiadas peticiones seguidas. Espera un minuto.";
    if (estado === 502) return "El asistente ha fallado. Sigue tú desde aquí.";
    return `TALVEG respondió ${estado}. Sigue tú desde aquí.`;
  }

  // La página puede estar cargando: se reintenta antes de darla por perdida.
  async function leerPagina(idPestana, generacion) {
    for (let intento = 0; intento < 10; intento++) {
      if (generacion !== generacionDe(idPestana)) return null;
      try {
        const respuesta = await chrome.tabs.sendMessage(idPestana, { accion: "agenteLeer" });
        if (respuesta?.ok) return respuesta;
      } catch {
        // sin content script todavía
      }
      await esperar(pausaMs);
    }
    return null;
  }

  // Tras un envío confirmado CON archivo, si la página cargada después ya no es el
  // formulario de subida, se pregunta «Lo he enviado» como siempre. Nada se anota
  // en TALVEG sin esa respuesta de la persona.
  async function ofrecerAnotarEnvio(idPestana, tarea, leida) {
    const envio = tarea.envio;
    if (!envio || envio.pagina === leida.pagina) return;
    tarea.envio = null;
    if (leida.lectura.elementos.some((e) => e.tipo === "archivo")) return;
    await app.anotarEnvioPendiente(idPestana, envio.acreditacionId, envio.documento, tarea.tenantId, true);
    await chrome.tabs.sendMessage(idPestana, { accion: "pedirConfirmacionEnvio" }).catch(() => {});
  }

  async function ejecutarEnPagina(idPestana, tarea, accion, leida, autorizacion) {
    const mensaje = { accion: "agenteEjecutar", tareaId: tarea.tareaId, orden: accion, autorizacion };

    if (accion.tipo === "leer") {
      await esperar(pausaMs);
      return { ok: true, detalle: "" };
    }
    if (accion.tipo === "irA" && origenDe(accion.url) !== tarea.origen)
      return { ok: false, detalle: "Esa dirección es de otro sitio." };
    if (accion.tipo === "pulsar") {
      // Contrato, regla 1, comprobada también aquí.
      const elemento = leida?.elementos.find((e) => e.ref === accion.ref);
      if (elemento?.exigeConfirmacion && !autorizacion)
        return { ok: false, detalle: "Ese botón necesita tu confirmación." };
    }

    let documento = null;
    if (accion.tipo === "adjuntar") {
      documento = tarea.documentos.find((d) => d.acreditacionId === accion.acreditacionId);
      if (!documento) return { ok: false, detalle: "Ese documento no es de esta gestión." };
      const archivo = await app.recogerArchivo(documento.acreditacionId, new URL(tarea.url).hostname, tarea.tenantId);
      if (!archivo.ok) return { ok: false, detalle: archivo.error };
      mensaje.archivo = { base64: archivo.base64, nombre: `${documento.nombre}.pdf` };
    }

    // Parar mientras se descargaba el archivo: no llega a la página.
    if (tarea.generacion !== generacionDe(idPestana)) return { ok: false, detalle: "Parado." };
    let resultado;
    try {
      resultado = await chrome.tabs.sendMessage(idPestana, mensaje);
    } catch {
      return { ok: false, detalle: "La página no respondió." };
    }

    if (resultado?.ok && documento)
      tarea.adjunto = { acreditacionId: documento.acreditacionId, documento: documento.nombre };
    if (accion.tipo === "pulsar" || accion.tipo === "irA") await esperar(pausaMs);
    return { ok: Boolean(resultado?.ok), detalle: resultado?.detalle ?? "", archivos: resultado?.archivos ?? [] };
  }

  // Aplica la respuesta de `paso` o de `confirmacion`. Devuelve false si el bucle acaba.
  async function aplicar(idPestana, tarea, respuesta, lectura, autorizacion) {
    const { accion, progreso } = respuesta;
    const generacion = tarea.generacion;
    tarea.estado = respuesta.estado;
    tarea.texto = `Paso ${progreso?.paso ?? tarea.pasos} de ${progreso?.tope ?? TOPE_PASOS} · ${progreso?.texto ?? "Trabajando"}`;
    if (!(await guardar(idPestana, tarea, generacion))) return false;

    if (accion.tipo === "terminar" || accion.tipo === "pedirAyuda") {
      const motivo = accion.motivo ?? "";
      await terminar(idPestana, tarea.tareaId,
        accion.tipo === "terminar" ? `Terminado. ${motivo}` : `Necesito que sigas tú. ${motivo}`);
      return false;
    }

    if (accion.tipo === "pedirConfirmacion") {
      // La huella tiene que ser la del formulario que la extensión acaba de leer.
      const elemento = lectura?.elementos.find((e) => e.ref === accion.ref);
      const formulario = lectura?.formularios.find((f) => f.ref === elemento?.formulario);
      if (!formulario || formulario.huella !== accion.huella || !accion.confirmacion?.id) {
        tarea.resultadoAnterior = { ok: false, detalle: "La confirmación no corresponde a lo que hay en la página." };
        return guardar(idPestana, tarea, generacion);
      }
      tarea.fase = "confirmando";
      tarea.confirmacion = {
        id: accion.confirmacion.id,
        ref: accion.ref,
        huella: accion.huella,
        titulo: accion.confirmacion.titulo,
        detalle: accion.confirmacion.detalle,
        pagina: tarea.pagina,
      };
      if (await guardar(idPestana, tarea, generacion))
        await barra(idPestana, tarea.tareaId, {
          modo: "confirmar",
          confirmacionId: accion.confirmacion.id,
          titulo: accion.confirmacion.titulo,
          detalle: accion.confirmacion.detalle,
        });
      return false;
    }

    await barra(idPestana, tarea.tareaId, { modo: "progreso", texto: tarea.texto });
    const motivo = await motivoParaParar(tarea);
    if (motivo) {
      await detener(idPestana, motivo);
      return false;
    }

    const resultado = await ejecutarEnPagina(idPestana, tarea, accion, lectura, autorizacion);
    tarea.resultadoAnterior = { ok: resultado.ok, detalle: resultado.detalle };
    if (autorizacion && resultado.ok && tarea.adjunto && resultado.archivos?.includes(`${tarea.adjunto.documento}.pdf`)) {
      tarea.envio = { ...tarea.adjunto, pagina: tarea.pagina };
      tarea.adjunto = null;
    }
    return guardar(idPestana, tarea, generacion);
  }

  async function bucle(idPestana) {
    for (;;) {
      const generacion = generacionDe(idPestana);
      const tarea = await leerTarea(idPestana);
      if (!tarea || tarea.fase !== "activa") return;
      tarea.generacion = generacion;

      const motivo = await motivoParaParar(tarea);
      if (motivo) return void (await detener(idPestana, motivo));
      if (tarea.pasos >= TOPE_PASOS)
        return terminar(idPestana, tarea.tareaId, "Necesito que sigas tú. Se han agotado los pasos.");

      const leida = await leerPagina(idPestana, generacion);
      if (generacion !== generacionDe(idPestana)) return;
      if (!leida) return void (await detener(idPestana, "No puedo leer la página, así que se ha parado."));
      if (origenDe(leida.lectura.url) !== tarea.origen)
        return void (await detener(idPestana, "La pestaña ha cambiado de sitio, así que se ha parado."));

      await ofrecerAnotarEnvio(idPestana, tarea, leida);
      tarea.pagina = leida.pagina;
      tarea.url = leida.lectura.url;
      tarea.pasos++;
      if (!(await guardar(idPestana, tarea, generacion))) return;

      const contestado = await pedir(tarea, `/extension/agente/tareas/${tarea.tareaId}/paso`, {
        estado: tarea.estado,
        lectura: leida.lectura,
        resultadoAnterior: tarea.resultadoAnterior,
      });
      if (generacion !== generacionDe(idPestana)) return;
      if (!contestado.ok) return void (await detener(idPestana, contestado.error));
      if (!contestado.respuesta.ok)
        return void (await detener(idPestana, textoDeError(contestado.respuesta.status)));

      if (!(await aplicar(idPestana, tarea, await contestado.respuesta.json(), leida.lectura, null))) return;
    }
  }

  // Un solo bucle por pestaña. La clave lleva la generación: tras «Parar», una petición
  // antigua que aún no ha contestado no bloquea la gestión siguiente.
  const claveDe = (idPestana) => `${idPestana}:${generacionDe(idPestana)}`;

  // Un fallo inesperado para la gestión, no la deja colgada.
  async function enExclusiva(idPestana, trabajo) {
    const clave = claveDe(idPestana);
    if (enMarcha.has(clave)) return;
    enMarcha.add(clave);
    try {
      await trabajo();
    } catch (error) {
      await detener(idPestana, `Se ha interrumpido (${error.message}). Sigue tú desde aquí.`);
    } finally {
      enMarcha.delete(clave);
    }
  }

  const avanzar = (idPestana) => enExclusiva(idPestana, () => bucle(idPestana));

  async function tramitar({ acreditacionId }) {
    if (!config?.activo) return { ok: false, error: "El asistente está apagado en esta versión." };
    const pestana = (await chrome.tabs.query({ active: true, currentWindow: true }))[0];
    if (!pestana?.id || !esPortal(pestana.url))
      return { ok: false, error: "Abre primero la plataforma en esta pestaña." };
    if (creando.has(pestana.id) || await leerTarea(pestana.id))
      return { ok: false, error: "Ya hay una gestión en marcha en esta pestaña." };

    creando.add(pestana.id);
    try {
      const flujo = await app.resolverSeleccion();
      if (!flujo.ok) return flujo;
      const generacion = generacionDe(pestana.id);
      const creada = await pedir({ tenantId: flujo.tenantId }, "/extension/agente/tareas", {
        acreditacionId,
        dominio: new URL(pestana.url).hostname,
      });
      if (!creada.ok) return creada;
      if (!creada.respuesta.ok) return { ok: false, error: textoDeError(creada.respuesta.status) };

      const datos = await creada.respuesta.json();
      const tarea = {
        tareaId: datos.tareaId,
        estado: datos.estado,
        tenantId: flujo.tenantId ?? null,
        origen: origenDe(pestana.url),
        url: pestana.url,
        documentos: datos.resumen?.documentos ?? [],
        pasos: 0,
        fase: "activa",
        texto: "Empezando la gestión",
        resultadoAnterior: null,
      };
      if (!(await guardar(pestana.id, tarea, generacion))) return { ok: false, error: "Parado." };
      await barra(pestana.id, tarea.tareaId, { modo: "progreso", texto: tarea.texto });
      avanzar(pestana.id);
      return { ok: true };
    } finally {
      creando.delete(pestana.id);
    }
  }

  async function confirmar(idPestana, { confirmacionId, aceptada }) {
    // La barra puede contestar antes de que el bucle que la pintó haya soltado el turno.
    while (enMarcha.has(claveDe(idPestana))) await esperar(10);
    await enExclusiva(idPestana, async () => {
      const generacion = generacionDe(idPestana);
      const tarea = await leerTarea(idPestana);
      if (!tarea || tarea.fase !== "confirmando" || tarea.confirmacion.id !== confirmacionId) return;
      const pendiente = tarea.confirmacion;
      tarea.generacion = generacion;
      tarea.fase = "respondiendo"; // una confirmación se usa una sola vez
      tarea.confirmacion = null;
      if (!(await guardar(idPestana, tarea, generacion))) return;
      await barra(idPestana, tarea.tareaId, { modo: "progreso", texto: aceptada ? "Enviando" : "No se envía" });

      const motivo = await motivoParaParar(tarea);
      if (motivo) return void (await detener(idPestana, motivo));
      const contestado = await pedir(tarea, `/extension/agente/tareas/${tarea.tareaId}/confirmacion`, {
        estado: tarea.estado,
        confirmacionId,
        aceptada: aceptada === true,
      });
      if (generacion !== generacionDe(idPestana)) return;
      if (!contestado.ok) return void (await detener(idPestana, contestado.error));
      if (!contestado.respuesta.ok)
        return void (await detener(idPestana, textoDeError(contestado.respuesta.status)));
      const respuesta = await contestado.respuesta.json();

      if (aceptada !== true) {
        // Lo que diga el servidor da igual: con un «No enviar» no se pulsa nada.
        await terminar(idPestana, tarea.tareaId, "De acuerdo, no se ha enviado nada.");
        return;
      }

      // Solo se autoriza justo lo que la persona vio: mismo botón y mismo formulario.
      const autorizada = respuesta.accion.tipo === "pulsar" && respuesta.accion.ref === pendiente.ref
        && respuesta.accion.huella === pendiente.huella;
      if (respuesta.accion.tipo === "pulsar" && !autorizada)
        return void (await detener(idPestana, "Lo que se iba a pulsar no es lo que confirmaste, así que se ha parado."));

      tarea.fase = "activa";
      tarea.pagina = pendiente.pagina;
      await aplicar(idPestana, tarea, respuesta, null,
        autorizada ? { ref: pendiente.ref, huella: pendiente.huella } : null);
    });
    await avanzar(idPestana);
  }

  async function paginaLista(idPestana, url) {
    const tarea = await leerTarea(idPestana);
    if (!tarea) return { ok: true };
    if (origenDe(url) !== tarea.origen)
      return detener(idPestana, "La pestaña ha cambiado de sitio, así que se ha parado.");
    if (tarea.fase === "confirmando")
      return detener(idPestana, "La página ha cambiado mientras esperaba tu confirmación. No se ha enviado nada.");
    await barra(idPestana, tarea.tareaId, { modo: "progreso", texto: tarea.texto });
    avanzar(idPestana);
    return { ok: true };
  }

  async function latido(idPestana) {
    const tarea = await leerTarea(idPestana);
    // «respondiendo» sin nadie trabajando: el service worker se reinició a mitad.
    if (tarea?.fase === "respondiendo" && !enMarcha.has(claveDe(idPestana)))
      return detener(idPestana, "Se ha interrumpido. Revisa la página antes de seguir.");
    avanzar(idPestana);
    return { ok: true };
  }

  chrome.tabs?.onRemoved?.addListener?.((idPestana) => {
    generaciones.set(idPestana, generacionDe(idPestana) + 1);
    borrar(idPestana);
  });

  chrome.runtime.onMessage.addListener((mensaje, remitente, responder) => {
    const idPestana = remitente?.tab?.id;
    // Tramitar solo desde el popup; lo demás, solo desde la pestaña de la gestión.
    const manejadores = idPestana
      ? {
          agenteParar: () => detener(idPestana, "Parado. No se ha hecho nada más."),
          agenteConfirmar: () => {
            confirmar(idPestana, mensaje);
            return Promise.resolve({ ok: true });
          },
          agentePaginaLista: () => paginaLista(idPestana, remitente.url),
          agenteLatido: () => latido(idPestana),
        }
      : {
          agenteDisponible: () => Promise.resolve({ activo: Boolean(config?.activo) }),
          agenteTramitar: () => tramitar(mensaje),
        };

    const manejador = manejadores[mensaje?.accion];
    if (!manejador) return false;
    manejador().then(responder, (error) => responder({ ok: false, error: error.message }));
    return true;
  });
};
