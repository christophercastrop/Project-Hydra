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

/// <summary>
/// El mismo recuento, con la misma autoridad y el mismo alcance, repartido por contrato de acceso (Id). <c>null</c> sin
/// permiso; un contrato fuera de alcance, cerrado o sin vincular no figura.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ContarAsignacionesPendientesPorContratoQuery : IRequest<IReadOnlyDictionary<Guid, int>?>;

public interface IContadorAsignacionesPendientesTce
{
    Task<int> ContarAsync(IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken);

    /// <summary>En una sola consulta. Sin contratos visibles, vacío.</summary>
    Task<IReadOnlyDictionary<Guid, int>> ContarPorContratoAsync(
        IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken);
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
        var contratos = await ContratosContablesAsync(contratosContext, alcanceDatos, autorizacionInbound, tenantActual,
            sesionPrivilegiada, actorAuditoria, cancellationToken);
        return contratos is null ? null : await contador.ContarAsync(contratos, cancellationToken);
    }

    /// <summary>
    /// La autoridad y el alcance de los dos recuentos (el total del menú y el reparto por contrato del listado): los Ids de
    /// los contratos que se pueden contar, o <c>null</c> si quien pregunta no puede recibir ninguna cifra. Un solo sitio para
    /// que no diverjan.
    /// </summary>
    internal static async Task<IQueryable<Guid>?> ContratosContablesAsync(
        IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos,
        IAutorizacionInbound autorizacionInbound, ITenantActual tenantActual, ISesionPrivilegiadaActual sesionPrivilegiada,
        IActorAuditoria actorAuditoria, CancellationToken cancellationToken)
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

        return visibles.Select(c => c.Id);
    }
}

public class ContarAsignacionesPendientesPorContratoQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    IContadorAsignacionesPendientesTce contador)
    : IRequestHandler<ContarAsignacionesPendientesPorContratoQuery, IReadOnlyDictionary<Guid, int>?>
{
    public async Task<IReadOnlyDictionary<Guid, int>?> Handle(
        ContarAsignacionesPendientesPorContratoQuery request, CancellationToken cancellationToken)
    {
        var contratos = await ContarAsignacionesPendientesQueryHandler.ContratosContablesAsync(contratosContext,
            alcanceDatos, autorizacionInbound, tenantActual, sesionPrivilegiada, actorAuditoria, cancellationToken);
        return contratos is null ? null : await contador.ContarPorContratoAsync(contratos, cancellationToken);
    }
}
