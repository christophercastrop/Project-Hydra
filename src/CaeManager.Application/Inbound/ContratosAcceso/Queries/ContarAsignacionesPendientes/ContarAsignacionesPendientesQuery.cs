using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;

[AreaDelEncargo("ContratosAcceso")]
public record ContarAsignacionesPendientesQuery : IRequest<int?>;

public interface IContadorAsignacionesPendientesTce
{
    Task<int> ContarAsync(IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken);
}

public class ContarAsignacionesPendientesQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    IContadorAsignacionesPendientesTce contador)
    : IRequestHandler<ContarAsignacionesPendientesQuery, int?>
{
    public async Task<int?> Handle(ContarAsignacionesPendientesQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || tenantActual.TenantId is not { } tenantId
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken)
            || await sesionPrivilegiada.RevalidarAsync(cancellationToken) is not null)
            return null;

        var actor = await actorAuditoria.ObtenerAsync();
        if (actor.UsuarioSimuladoId is { } simulado && simulado != actor.ActorRealUsuarioId)
            return null;

        // La ficha no permite decidir en un contrato cerrado. La función vuelve a comprobar la vigencia
        // del contrato, de la Participación y de la línea Inbound con el reloj de PostgreSQL.
        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(
            contratosContext.ContratosAcceso.AsNoTracking()
                .Where(c => c.TenantId == tenantId && c.Estado == EstadoContratoAcceso.Activo
                    && c.FechaCierreReal == null && c.TenantContratistaId != null),
            alcanceDatos, cancellationToken);
        var centros = await alcanceDatos.CentrosVisiblesAsync(cancellationToken);
        if (centros is not null)
            visibles = visibles.Where(c => centros.Contains(c.CentroId));

        return await contador.ContarAsync(visibles.Select(c => c.Id), cancellationToken);
    }
}
