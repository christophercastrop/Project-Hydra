using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;

[AreaDelEncargo("Comunicaciones")]
public record ObtenerRecordatorioPropuestoConversacionQuery(Guid ConversacionId) : IRequest<RecordatorioPropuestoDto?>;

/// <param name="Destinatario">
/// A quién sale si se aprueba: el remitente del último mensaje entrante de correo con id externo (FechaUtc descendente y, a igual
/// FechaUtc, Id descendente con el orden de uuid de PostgreSQL), el mismo al que responde
/// <see cref="Commands.ResponderConversacion.ResponderConversacionCommandHandler"/>. Nulo si no hay ninguno.
/// </param>
public record RecordatorioPropuestoDto(Guid PropuestaId, DateTime EsperaDesdeUtc, DateTime PropuestaEnUtc, string? Destinatario = null);

/// <summary>
/// La propuesta de recordatorio Pendiente de una conversación, si sigue vigente (ver
/// <see cref="PropuestaRecordatorioConversacion"/>). Una propuesta cuya espera ya terminó no se devuelve aunque el proceso
/// de fondo todavía no la haya descartado, ni la de un hilo en el que no hay a quién responder: el Gestor CAE nunca ve un
/// recordatorio que ya no toca o que no podría enviar.
/// Mismo alcance que el propio hilo (<see cref="AlcanceDatosServiceExtensions.ConversacionVisibleAsync"/>); fuera de
/// alcance devuelve <c>null</c>, igual que sin propuesta, para no delatar si la hay. El alcance, la propuesta y el
/// destinatario se leen en la misma instantánea (<see cref="LecturaConVisibilidad"/>): el destinatario nunca es el remitente
/// de un correo que entró cuando el hilo ya no estaba en la Asignación de Cartera de quien lee.
/// </summary>
public class ObtenerRecordatorioPropuestoConversacionQueryHandler(
    IComunicacionesQueryContext comunicacionesContext,
    IAlcanceDatosService alcanceDatos,
    LecturaConVisibilidad lecturaConVisibilidad)
    : IRequestHandler<ObtenerRecordatorioPropuestoConversacionQuery, RecordatorioPropuestoDto?>
{
    public Task<RecordatorioPropuestoDto?> Handle(
        ObtenerRecordatorioPropuestoConversacionQuery request, CancellationToken cancellationToken) =>
        lecturaConVisibilidad is not null ? LeerAsync(request, cancellationToken) : lecturaConVisibilidad!.EjecutarAsync(dentro => LeerAsync(request, dentro), sinAcceso: null, cancellationToken);

    private async Task<RecordatorioPropuestoDto?> LeerAsync(
        ObtenerRecordatorioPropuestoConversacionQuery request, CancellationToken cancellationToken)
    {
        var conversacion = await comunicacionesContext.Conversaciones
            .Where(c => c.Id == request.ConversacionId)
            .Select(c => new { c.ClienteId, c.EmpresaId, c.ConexionIntegracionId, c.Estado, c.EstadoDesdeUtc })
            .FirstOrDefaultAsync(cancellationToken);

        if (conversacion is null || !await alcanceDatos.ConversacionVisibleAsync(
                conversacion.ClienteId, conversacion.EmpresaId, conversacion.ConexionIntegracionId, cancellationToken))
            return null;

        if (conversacion.Estado != EstadoConversacion.EsperandoRespuestaExterna)
            return null;

        // La definición de «pendiente y vigente» es la de la vista «Propuestas» de la bandeja (RecordatoriosPropuestosPendientes).
        var propuesta = await comunicacionesContext.PropuestasRecordatorioConversacion
            .PendientesDeEsperaVigente(comunicacionesContext.Conversaciones, comunicacionesContext.Mensajes)
            .Where(p => p.ConversacionId == request.ConversacionId)
            .Select(p => new RecordatorioPropuestoDto(p.Id, p.EsperaDesdeUtc, p.PropuestaEnUtc, null))
            .FirstOrDefaultAsync(cancellationToken);
        if (propuesta is null)
            return null;

        // Mismo filtro que el envío (ResponderConversacionCommandHandler.EnviarPorGraphAsync): responde al último entrante
        // de correo con id externo, así que el «Para» que ve el Gestor CAE es el de verdad.
        var destinatario = await comunicacionesContext.Mensajes
            .AQuienResponderia()
            .Where(m => m.ConversacionId == request.ConversacionId)
            .OrderByDescending(m => m.FechaUtc)
            .ThenByDescending(m => m.Id)
            .Select(m => m.Remitente)
            .FirstOrDefaultAsync(cancellationToken);

        return propuesta with { Destinatario = destinatario };
    }
}
