using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionesDeCentro;

/// <summary>
/// Pestaña «Conversaciones» de Centro 360: los hilos ligados a ese Centro (<see cref="ConversacionesLigadasACentros"/>) que quien
/// consulta puede abrir en la bandeja, con la misma regla. Solo las <see cref="Maximo"/> con el mensaje más reciente.
/// <para>
/// Devuelve <c>null</c> si la persona no tiene esta lectura (módulo Comunicaciones cerrado, rol fuera de
/// <see cref="AccesoATriage.Roles"/>, sin política de nota interna o Centro fuera de su alcance), y entonces la pestaña no se
/// ofrece. Una lista vacía es otra cosa: la tiene, y no hay hilos que pueda abrir. De los que no puede abrir no sale ni el número.
/// </para>
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerConversacionesDeCentroQuery(Guid CentroId) : IRequest<IReadOnlyList<ConversacionDeCentroDto>?>
{
    public const int Maximo = 50;
}

public record ConversacionDeCentroDto(
    Guid Id, long NumeroTicket, string Asunto, EstadoConversacion Estado, CanalConversacion Canal, DateTime FechaUltimoMensajeUtc);

public class ObtenerConversacionesDeCentroQueryHandler(
    IComunicacionesQueryContext comunicacionesContext, IIntegracionesQueryContext integracionesContext,
    ICentrosQueryContext centrosContext, IGestionesQueryContext gestionesContext, IVisitasQueryContext visitasContext,
    IAlcanceDatosService alcanceDatos, ICurrentUserService usuarioActual, ITenantActual tenantActual,
    IDisponibilidadComunicaciones comunicacionesDisponibles, IPoliticaNotaInterna politicaNotaInterna)
    : IRequestHandler<ObtenerConversacionesDeCentroQuery, IReadOnlyList<ConversacionDeCentroDto>?>
{
    public async Task<IReadOnlyList<ConversacionDeCentroDto>?> Handle(
        ObtenerConversacionesDeCentroQuery request, CancellationToken cancellationToken)
    {
        // Lista cerrada de roles: el rol Cliente no entra en la bandeja, y una Sesión Privilegiada sin rol de negocio tampoco.
        if (!comunicacionesDisponibles.EstaActivo
            || await usuarioActual.ObtenerRolEfectivoAsync() is not { } rol || !AccesoATriage.Roles.Contains(rol)
            || !await politicaNotaInterna.PuedeLeerAsync(cancellationToken)
            || !await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken))
            return null;

        // Por el contexto de Centros: el filtro global de Tenant y de eliminados decide si ese Centro existe aquí. Con alcance
        // total, CentroVisibleAsync admite cualquier id: un Centro de otro Tenant o eliminado tampoco da la lectura.
        var centroIds = centrosContext.Centros.Where(c => c.Id == request.CentroId).Select(c => c.Id);
        if (!await centroIds.AnyAsync(cancellationToken))
            return null;
        var ligadas = ConversacionesLigadasACentros.Ids(comunicacionesContext, gestionesContext, visitasContext, centroIds);

        var visibles = await ConversacionesVisibles.FiltrarAsync(
            comunicacionesContext.Conversaciones.Where(c => ligadas.Contains(c.Id)),
            alcanceDatos, usuarioActual, integracionesContext, tenantActual, exigirConexionExistente: true, cancellationToken);

        return await visibles
            .OrderByDescending(c => c.FechaUltimoMensajeUtc).ThenBy(c => c.Id)
            .Take(ObtenerConversacionesDeCentroQuery.Maximo)
            .Select(c => new ConversacionDeCentroDto(c.Id, c.NumeroTicket, c.Asunto, c.Estado, c.Canal, c.FechaUltimoMensajeUtc))
            .ToListAsync(cancellationToken);
    }
}
