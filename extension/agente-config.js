// Indicador del asistente que tramita en la plataforma (solo demo local).
//
// En el paquete que se distribuye está APAGADO y sin ningún origen local: ni el
// bucle ni el lector de página registran nada. La copia de prueba que genera
// herramientas/preparar-demo.mjs sustituye este fichero entero.
globalThis.TALVEG_AGENTE = Object.freeze({
  activo: false,
  origenesTalveg: [], // orígenes de TALVEG además de los de producción
  origenesPortal: [], // únicos orígenes donde el asistente lee y actúa
});
