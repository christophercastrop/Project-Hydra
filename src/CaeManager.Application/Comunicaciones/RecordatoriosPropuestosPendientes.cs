using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Qué es un «recordatorio propuesto pendiente»: una <see cref="PropuestaRecordatorioConversacion"/> en estado Pendiente cuya
/// espera sigue vigente, es decir, la conversación sigue en <see cref="EstadoConversacion.EsperandoRespuestaExterna"/> desde el mismo
/// instante con que entró en la espera a la que responde la propuesta (<see cref="PropuestaRecordatorioConversacion.SigueVigentePara(EstadoConversacion, DateTime)"/>).
/// Una propuesta cuya espera terminó no cuenta aunque el proceso de fondo todavía no la haya descartado.
///
/// Es la única definición: la usan la fila «Propuesto» del hilo (<c>ObtenerRecordatorioPropuestoConversacionQuery</c>) y la vista
/// «Propuestas» de la bandeja (<c>ObtenerConversacionesQuery.SoloConRecordatorioPropuesto</c>), de modo que la lista, su recuento y la fila
/// que se abre al revisar no pueden discrepar. Son filtros sobre los contextos de lectura que ya acotan por Tenant (y por RLS): no
/// abren ninguna vía de lectura nueva, y la visibilidad por cartera la sigue decidiendo quien llama.
/// </summary>
public static class RecordatoriosPropuestosPendientes
{
    /// <summary>
    /// Las propuestas Pendientes de una espera vigente. <paramref name="conversaciones"/> es el contexto de lectura de conversaciones
    /// (la misma lectura con su filtro de Tenant), no un conjunto ya acotado por cartera: quien llama acota las conversaciones que
    /// enseña, esto solo dice cuáles de ellas tienen propuesta.
    /// </summary>
    public static IQueryable<PropuestaRecordatorioConversacion> PendientesDeEsperaVigente(
        this IQueryable<PropuestaRecordatorioConversacion> propuestas, IQueryable<Conversacion> conversaciones) =>
        propuestas.Where(p => p.Estado == EstadoPropuestaRecordatorio.Pendiente
                              && conversaciones.Any(c => c.Id == p.ConversacionId
                                                         && c.Estado == EstadoConversacion.EsperandoRespuestaExterna
                                                         && c.EstadoDesdeUtc == p.EsperaDesdeUtc));

    /// <summary>
    /// Los mensajes a los que responde el recordatorio al aprobarse: los entrantes de correo con id externo, el mismo filtro que
    /// el envío (<c>ResponderConversacionCommandHandler</c>). El último de ellos da el «Para» que ve el Gestor CAE. Un hilo de
    /// correo al que se vinculó uno de WhatsApp tiene también entrantes de WhatsApp, y a esos no se responde por correo.
    /// </summary>
    public static IQueryable<Mensaje> AQuienResponderia(this IQueryable<Mensaje> mensajes) =>
        mensajes.Where(m => m.Direccion == DireccionMensaje.Entrante && m.Canal == CanalConversacion.Correo && m.MensajeExternoId != null);
}
