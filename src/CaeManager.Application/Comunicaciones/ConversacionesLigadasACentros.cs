using CaeManager.Application.Gestiones;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Qué hilos liga el esquema a unos Centros. Hoy no hay un vínculo estructurado Conversación-Centro, así que sale de los cinco que
/// ya existen: (1) un Centro participante del hilo; (2) una intención que propone un Centro y que una persona confirmó sin
/// cambiarla (confirmarla no confirma por separado el Centro: una propuesta aceptada tal cual con un Centro mal leído sí liga);
/// (3) una Gestión nacida de un mensaje del hilo; (4) una sugerencia de visita aceptada tal cual; (5) una Visita creada desde el
/// hilo, en el Centro real de la Visita. La usan la búsqueda de la bandeja y la pestaña «Conversaciones» de Centro 360, para que
/// la regla sea una sola. No decide nada de visibilidad: quien llama la suma con AND a <see cref="ConversacionesVisibles"/>.
/// </summary>
internal static class ConversacionesLigadasACentros
{
    /// <summary>
    /// Los ids de las conversaciones ligadas (con repetidos), como consulta sin ejecutar. <paramref name="centroIds"/> ya viene
    /// acotado por Tenant y cartera.
    /// </summary>
    public static IQueryable<Guid> Ids(
        IComunicacionesQueryContext comunicacionesContext, IGestionesQueryContext gestionesContext,
        IVisitasQueryContext visitasContext, IQueryable<Guid> centroIds)
    {
        // Vínculo 1: un Centro es participante del hilo (el Centro de la visita en copia).
        var porParticipante = comunicacionesContext.ParticipantesConversacion
            .Where(p => p.TipoOrigen == TipoParticipanteOrigen.Centro
                && p.EntidadRelacionadaId != null && centroIds.Contains(p.EntidadRelacionadaId.Value))
            .Select(p => p.ConversacionId);
        // Vínculo 2: ConfirmadaPorPersona y la intención actual sigue siendo la propuesta (!CambiadaPorPersona; esa propiedad no
        // está mapeada, así que la comparación se escribe aquí). La que nadie confirmó y la confirmada cambiándola no ligan.
        var porIntencion = comunicacionesContext.IntencionesConversacion
            .Where(i => i.ConfirmadaPorPersona && i.IntencionActual == i.IntencionPropuesta
                && i.TipoEntidadPropuesta == TipoEntidadIntencion.Centro
                && i.EntidadPropuestaId != null && centroIds.Contains(i.EntidadPropuestaId.Value))
            .Select(i => i.ConversacionId);
        // Vínculo 3: una Gestión nacida de un mensaje del hilo, en el Centro de esa Gestión.
        var porGestion = gestionesContext.Gestiones
            .Where(g => g.MensajeOrigenId != null && centroIds.Contains(g.CentroId))
            .Join(comunicacionesContext.Mensajes, g => g.MensajeOrigenId!.Value, m => m.Id, (g, m) => m.ConversacionId);
        // Vínculo 4: solo la aceptada tal cual (Confirmada: el Centro propuesto es el de la Visita creada). Con la pendiente, la
        // descartada o la aceptada con edición, el Centro es solo una propuesta de la IA o esta fila no guarda cuál quedó.
        var porSugerencia = comunicacionesContext.SugerenciasVisitaCorreo
            .Where(s => s.Resuelta && s.Resolucion == ResolucionSugerencia.Confirmada
                && s.CentroId != null && centroIds.Contains(s.CentroId.Value))
            .Join(comunicacionesContext.Mensajes, s => s.MensajeId, m => m.Id, (s, m) => m.ConversacionId);
        // Vínculo 5: el evento VisitaCreada, en el Centro real de la Visita, también si el Gestor corrigió el propuesto. Una
        // Visita eliminada deja de ligar por este vínculo (el 4 sigue ligando).
        var porVisita = comunicacionesContext.EventosConversacion
            .Where(e => e.Tipo == TipoEventoConversacion.VisitaCreada)
            .Join(visitasContext.Visitas.Where(v => centroIds.Contains(v.CentroId)), e => e.ReferenciaId, v => v.Id,
                (e, v) => e.ConversacionId);

        return porParticipante.Concat(porIntencion).Concat(porGestion).Concat(porSugerencia).Concat(porVisita);
    }
}
