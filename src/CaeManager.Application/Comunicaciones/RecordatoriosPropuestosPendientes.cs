using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Qué es un «recordatorio propuesto pendiente»: una <see cref="PropuestaRecordatorioConversacion"/> en estado Pendiente cuya
/// espera sigue vigente, es decir, la conversación sigue en <see cref="EstadoConversacion.EsperandoRespuestaExterna"/> desde el mismo
/// instante con que entró en la espera a la que responde la propuesta (<see cref="PropuestaRecordatorioConversacion.SigueVigentePara(EstadoConversacion, DateTime)"/>).
/// Una propuesta cuya espera terminó no cuenta aunque el proceso de fondo todavía no la haya descartado, y tampoco la de una
/// conversación en la que hoy no hay a quién responder (<see cref="ConAQuienResponder"/>): aprobarla fallaría siempre.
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
    /// enseña, esto solo dice cuáles de ellas tienen propuesta. <paramref name="mensajes"/> es el mismo contexto de lectura.
    /// </summary>
    public static IQueryable<PropuestaRecordatorioConversacion> PendientesDeEsperaVigente(
        this IQueryable<PropuestaRecordatorioConversacion> propuestas, IQueryable<Conversacion> conversaciones, IQueryable<Mensaje> mensajes)
    {
        // Capturada fuera de la expresión: EF no expande un método de extensión dentro de ella, sí un IQueryable capturado.
        var conAQuienResponder = conversaciones.ConAQuienResponder(mensajes);
        return propuestas.Where(p => p.Estado == EstadoPropuestaRecordatorio.Pendiente
                                     && conAQuienResponder.Any(c => c.Id == p.ConversacionId
                                                                    && c.Estado == EstadoConversacion.EsperandoRespuestaExterna
                                                                    && c.EstadoDesdeUtc == p.EsperaDesdeUtc));
    }

    /// <summary>
    /// Las conversaciones en las que una respuesta por correo tiene a quién ir: con buzón conectado sale como respuesta a un
    /// mensaje de <see cref="AQuienResponderia"/>, así que hace falta uno; sin buzón, el remitente simulado no responde a
    /// ninguno. La usa también el proceso de fondo que propone los recordatorios, para no proponer uno imposible de aprobar.
    /// </summary>
    public static IQueryable<Conversacion> ConAQuienResponder(
        this IQueryable<Conversacion> conversaciones, IQueryable<Mensaje> mensajes)
    {
        var aQuienResponderia = mensajes.AQuienResponderia();
        return conversaciones.Where(c =>
            c.ConexionIntegracionId == null || aQuienResponderia.Any(m => m.ConversacionId == c.Id));
    }

    /// <summary>
    /// Los mensajes a los que se responde por correo: los entrantes de correo con id externo. Es el filtro del envío
    /// (<c>ResponderConversacionCommandHandler</c>), y el último de ellos da el «Para» que ve el Gestor CAE. Un hilo de
    /// correo al que se vinculó uno de WhatsApp tiene también entrantes de WhatsApp, y a esos no se responde por correo.
    /// </summary>
    public static IQueryable<Mensaje> AQuienResponderia(this IQueryable<Mensaje> mensajes) =>
        mensajes.Where(m => m.Direccion == DireccionMensaje.Entrante && m.Canal == CanalConversacion.Correo && m.MensajeExternoId != null);
}
