using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ConvieneComprobarPaqueteDeVisita;

/// <summary>
/// Si a quien vuelve a una Visita ya creada desde una conversación hay que recordarle que compruebe el paquete documental. Se adjunta al
/// hilo después de guardar la Visita: si la conexión se corta en medio, la Visita está y el paquete no, y nadie llegó a verlo.
///
/// <para>
/// Falso si no hace falta: la Visita está cancelada o su documentación gestionada, el Centro no la pide, se creó sin su conversación (quien
/// la creó ya lo aceptó) o el paquete está en el hilo y no consta otra Visita de la que pueda ser; una eliminada no consta. Cierto no dice
/// que falte: el paquete puede estar saliendo ahora, o no haber documentos que enviar.
/// </para>
/// </summary>
[AreaDelEncargo("Visitas")]
public record ConvieneComprobarPaqueteDeVisitaQuery(Guid VisitaId) : IRequest<bool>;

public class ConvieneComprobarPaqueteDeVisitaQueryHandler(
    IEstadoDelEnvioDeVisita envio, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ConvieneComprobarPaqueteDeVisitaQuery, bool>
{
    public async Task<bool> Handle(ConvieneComprobarPaqueteDeVisitaQuery request, CancellationToken cancellationToken)
    {
        var centrosVisibles = await alcanceDatos.CentrosVisiblesAsync(cancellationToken);
        return await envio.RequiereComprobacionAsync(request.VisitaId, centrosVisibles, cancellationToken);
    }
}

public interface IEstadoDelEnvioDeVisita
{
    Task<bool> RequiereComprobacionAsync(Guid visitaId, IReadOnlyList<Guid>? centrosVisibles, CancellationToken cancellationToken);
}

/// <summary>Lee el estado del paquete en su conversación dentro de los Centros visibles de la consulta.</summary>
public sealed class EstadoDelEnvioDeVisita(
    IVisitasQueryContext visitasContext, ICentrosQueryContext centrosContext, IComunicacionesQueryContext comunicacionesContext)
    : IEstadoDelEnvioDeVisita
{
    public async Task<bool> RequiereComprobacionAsync(Guid visitaId, IReadOnlyList<Guid>? centrosVisibles, CancellationToken cancellationToken)
    {
        var visitas = visitasContext.Visitas.Where(v => v.Id == visitaId);
        if (centrosVisibles is not null)
            visitas = visitas.Where(v => centrosVisibles.Contains(v.CentroId));

        var visita = await (
            from v in visitas
            join c in centrosContext.Centros on v.CentroId equals c.Id
            where !v.EstaCancelada && v.DocumentacionGestionadaEnUtc == null && c.GestionCae != ModalidadGestionCae.SinGestionCae
            select new { v.ConversacionOrigenId, v.CreadoEnUtc }).FirstOrDefaultAsync(cancellationToken);
        if (visita?.ConversacionOrigenId is not { } conversacionId)
            return false;

        // El mensaje del paquete no nombra su Visita: con otra nacida del mismo hilo, o de uno que se unió a él, no se sabe de cuál es.
        var puedeSerDeOtra = await visitasContext.Visitas.AnyAsync(
            v => v.Id != visitaId && v.ConversacionOrigenId == conversacionId, cancellationToken)
            || await comunicacionesContext.EventosConversacion.AnyAsync(
                e => e.Tipo == TipoEventoConversacion.ConversacionVinculada
                    && (e.ConversacionId == conversacionId || e.ReferenciaId == conversacionId), cancellationToken);
        return puedeSerDeOtra || !await comunicacionesContext.Mensajes.AnyAsync(
            m => m.ConversacionId == conversacionId && m.Direccion == DireccionMensaje.Saliente
                && m.Remitente == RemitentesSinEnvioReal.PaqueteAutomatico && m.FechaUtc >= visita.CreadoEnUtc,
            cancellationToken);
    }
}
