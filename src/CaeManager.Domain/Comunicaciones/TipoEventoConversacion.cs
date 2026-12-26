namespace CaeManager.Domain.Comunicaciones;

/// <summary>
/// Tipo de hecho del sistema registrado en el timeline de una Conversacion
/// (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.3/§ 16.7 — "Eventos del sistema en el
/// timeline: Visitas + Documentos en v1").
/// </summary>
public enum TipoEventoConversacion
{
    VisitaCreada = 0,
    DocumentoActualizado = 1,

    /// <summary>
    /// Registrado en la conversación DESTINO al confirmar una propuesta del
    /// Conversation Matching Engine (§ 13.2) — <c>ReferenciaId</c> guarda el
    /// Id de la conversación ORIGEN, ya cerrada y sin mensajes propios.
    /// </summary>
    ConversacionVinculada = 2,

    /// <summary>
    /// Un lote de reclamación documental salió por esta conversación —
    /// <c>ReferenciaId</c> guarda el Id de la <c>ReclamacionDocumental</c>, que
    /// es quien sabe qué documentos se reclamaron. A diferencia de los otros
    /// tres, este evento nace en la MISMA conversación que el mensaje saliente
    /// que lo provocó: sirve para distinguir en el timeline un correo redactado
    /// a mano de uno que salió de la operación documental.
    /// </summary>
    ReclamacionEnviada = 3,

    /// <summary>ReferenciaId identifica la MacroRespuesta aplicada al borrador; no identifica al Gestor CAE.</summary>
    PlantillaAplicada = 4,

    /// <summary>ReferenciaId identifica el AdjuntoMensaje rechazado; el motivo vive en el adjunto, no en el timeline.</summary>
    AdjuntoRechazado = 5,

    /// <summary>ReferenciaId identifica el AdjuntoMensaje descartado.</summary>
    AdjuntoDescartado = 6,

    /// <summary>ReferenciaId identifica el AdjuntoMensaje que vuelve a estar pendiente.</summary>
    AdjuntoReabierto = 7,

    /// <summary>ReferenciaId identifica el AdjuntoMensaje dividido; cada Documento resultante deja su propio DocumentoActualizado.</summary>
    AdjuntoDividido = 8,

    /// <summary>
    /// <c>ReferenciaId</c> identifica el Mensaje recibido al que le falta un archivo que traía. Hay uno por archivo. Se
    /// retiran según se guardan, sin que queden menos que archivos del correo sin constar; el detalle de la conversación los enseña
    /// como uno solo.
    /// </summary>
    AdjuntosSinGuardar = 9,

    /// <summary>
    /// <c>ReferenciaId</c> identifica el Mensaje recibido que no se terminó de procesar: pueden faltar sus participantes o las
    /// propuestas que salen de él. Se retira si un reintento lo completa.
    /// </summary>
    CorreoSinCompletar = 10
}
