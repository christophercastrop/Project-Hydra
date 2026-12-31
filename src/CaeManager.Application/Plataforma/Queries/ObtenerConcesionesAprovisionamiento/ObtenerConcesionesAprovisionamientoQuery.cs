using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Plataforma;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Plataforma.Queries.ObtenerConcesionesAprovisionamiento;

public record ConcesionAprovisionamientoDto(
    Guid ConcesionId, Guid TenantObjetivoId, string Organizacion, DateTime? HastaUtc);

/// <summary>Null fuera del contexto de origen. Una lista vacía indica que no hay concesiones vigentes.</summary>
[AreaDelEncargo("Plataforma")]
public record ObtenerConcesionesAprovisionamientoQuery
    : IRequest<IReadOnlyList<ConcesionAprovisionamientoDto>?>
{
    public CapacidadPrivilegio Capacidad { get; init; } = CapacidadPrivilegio.Aprovisionamiento;
}

public class ObtenerConcesionesAprovisionamientoQueryHandler(
    IConcesionesAprovisionamientoQueryContext contexto,
    IActorAuditoria actorAuditoria,
    ICurrentUserService usuario,
    ITenantActual tenantActual,
    ISesionPrivilegiadaActual sesionPrivilegiada)
    : IRequestHandler<ObtenerConcesionesAprovisionamientoQuery, IReadOnlyList<ConcesionAprovisionamientoDto>?>
{
    public async Task<IReadOnlyList<ConcesionAprovisionamientoDto>?> Handle(
        ObtenerConcesionesAprovisionamientoQuery request, CancellationToken cancellationToken)
    {
        if (!ConcesionesEnPantalla.Admiten(request.Capacidad)) return null;
        var actor = await actorAuditoria.ObtenerAsync();
        if (actor.ActorRealUsuarioId is not { } actorId || actorId == Guid.Empty
            || actor.UsuarioSimuladoId is not null || actor.Via != TipoViaAcceso.Normal
            || await sesionPrivilegiada.RevalidarAsync(cancellationToken) is not null
            || await usuario.ObtenerUsuarioActualIdAsync() != actorId
            || await usuario.ObtenerTenantOrigenIdAsync() is not { } origenId || origenId == Guid.Empty
            || tenantActual.TenantId != origenId)
            return null;

        // CubreEn en SQL. Las tres capacidades solo admiten objetivos explícitos.
        // La apertura vuelve a comprobar la concesión y el contexto de la petición.
        var ahora = DateTime.UtcNow;
        return await (from c in contexto.ConcesionesPrivilegio
                      join objetivo in contexto.ObjetivosDeConcesion on c.Id equals objetivo.ConcesionId
                      where c.UsuarioPlataformaId == actorId
                          && c.Capacidad == request.Capacidad
                          && c.Estado == EstadoConcesionPrivilegio.Vigente
                          && c.VigenciaDesde <= ahora
                          && (c.VigenciaHasta == null || ahora < c.VigenciaHasta)
                          && objetivo.TenantObjetivoId != origenId
                      orderby objetivo.Nombre, c.VigenciaHasta, c.Id
                      select new ConcesionAprovisionamientoDto(
                          c.Id, objetivo.TenantObjetivoId, objetivo.Nombre, c.VigenciaHasta))
            .ToListAsync(cancellationToken);
    }
}
