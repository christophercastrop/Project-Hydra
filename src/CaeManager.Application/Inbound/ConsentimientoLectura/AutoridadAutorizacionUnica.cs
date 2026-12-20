using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>
/// Quién responde a la autorización única por la Empresa contratista, la dé o continúe sin darla: la autoridad de
/// <see cref="AutoridadDecisionTenantTec"/> (capacidad ParticipanteTec, sin Sesión Privilegiada, rol efectivo Administrador y
/// cuenta Administrador activa del propio Tenant) y, además, que el Actor real sea esa misma cuenta y no haya Usuario simulado.
/// Sin identidad de auditoría resuelta falla cerrado. Quien enseña la ventana y quien guarda preguntan lo mismo.
/// </summary>
internal static class AutoridadAutorizacionUnica
{
    public static async Task<Result<Guid>> ComprobarAsync(
        IAutorizacionInbound autorizacionInbound,
        ISesionPrivilegiadaActual sesionPrivilegiada,
        IActorAuditoria actorAuditoria,
        ICurrentUserService currentUserService,
        ITenantActual tenantActual,
        IAdministradorDelTenantPropietario administradorDelTenant,
        CancellationToken cancellationToken)
    {
        var usuario = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant,
            cancellationToken);
        if (usuario.EsFallido)
            return usuario.Error.Codigo == DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo
                ? Result.Fallo<Guid>(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia)
                : usuario;

        var actor = await actorAuditoria.ObtenerAsync();
        return actor.UsuarioSimuladoId is null && actor.ActorRealUsuarioId == usuario.Valor
            ? usuario
            : Result.Fallo<Guid>(DecisionesTenantTecErrores.SinActuarEnNombreDeOtro);
    }

    /// <summary>
    /// La regla de <see cref="GateComercialTenantBehavior{TRequest,TResponse}"/> para el propio Tenant, otra vez y después del
    /// candado: entre aquel control y este punto el Tenant propietario pudo quedar suspendido o en solo lectura.
    /// Sin la excepción de aquel control para el Tenant de TALVEG, que no es una Empresa contratista y aquí no tiene nada que dar.
    /// </summary>
    public static async Task<Error?> BloqueoDeEscrituraAsync(
        ITenantsQueryContext tenants, Guid tenantId, CancellationToken cancellationToken)
    {
        var tenant = await tenants.Tenants
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.Estado, t.EstadoComercial })
            .SingleOrDefaultAsync(cancellationToken);
        return tenant is null ? null : BloqueoEscrituraPorEstadoTenant.ErrorDe(tenant.Estado, tenant.EstadoComercial);
    }
}
