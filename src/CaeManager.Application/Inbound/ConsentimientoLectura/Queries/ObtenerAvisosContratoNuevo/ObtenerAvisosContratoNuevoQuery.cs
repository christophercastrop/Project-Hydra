using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo;

/// <summary>Un contrato de acceso Pendiente de confirmar del Tenant TCE del aviso, con lo que da la lectura vinculada.</summary>
public sealed record ContratoAvisoDto(
    Guid ContratoAccesoId, Guid CentroId, string? CentroNombre, DateOnly FechaInicio, DateOnly? FechaFin);

/// <summary>
/// Un Tenant TCE que ha dado de alta contratos de acceso con el Tenant TEC y espera que el Administrador del Tenant TEC lo
/// confirme o lo rechace (<c>DecidirTenantTceCommand</c>).
/// </summary>
/// <param name="Nombre">Razón social de la Empresa propia única del Tenant TCE; null si no la hay. La pantalla pone un texto neutro.</param>
public sealed record AvisoContratoNuevoDto(Guid TenantTceId, string? Nombre, IReadOnlyList<ContratoAvisoDto> Contratos);

/// <summary>
/// Los avisos de contrato nuevo del Tenant TEC (B-09b, PLAN-B09 § aviso de contrato nuevo): por cada Tenant TCE sin una
/// confirmación del par vigente y con algún contrato de acceso Pendiente de confirmar, sus contratos pendientes. Un par
/// ya decidido (Confirmado o Rechazado) no avisa: el aviso pregunta una vez, y un par rechazado no vuelve a preguntar
/// aunque su Tenant TCE dé de alta otro contrato. Un contrato ya aceptado, rechazado (final) o dado de baja tampoco avisa.
/// <para>
/// Misma autoridad que <c>DecidirTenantTceCommand</c> (<see cref="AutoridadDecisionTenantTec"/>, B9-2): solo un
/// Administrador con cuenta del propio Tenant TEC, sin Sesión Privilegiada ni impersonación. El Administrador de un
/// Operador CAE externo, ni con encargo pleno, no recibe el aviso porque no puede responderlo. Para cualquier otro, una
/// lista vacía, sin leer los contratos vinculados.
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerAvisosContratoNuevoQuery : IRequest<IReadOnlyList<AvisoContratoNuevoDto>>;

public class ObtenerAvisosContratoNuevoQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ILectorContratosVinculadosTec contratosVinculados,
    IConsentimientoLecturaQueryContext contexto)
    : IRequestHandler<ObtenerAvisosContratoNuevoQuery, IReadOnlyList<AvisoContratoNuevoDto>>
{
    private const string Pendiente = "PendienteDeConfirmar";

    public async Task<IReadOnlyList<AvisoContratoNuevoDto>> Handle(
        ObtenerAvisosContratoNuevoQuery request, CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);
        if (autoridad.EsFallido || tenantActual.TenantId is not { } tenantPropio)
            return [];

        var pendientes = (await contratosVinculados.ContratosVinculadosAsync(cancellationToken))
            .Where(c => c.Estado == Pendiente && c.TenantTceId != tenantPropio)
            .ToList();
        if (pendientes.Count == 0)
            return [];

        var decididos = (await contexto.ConfirmacionesTenantTce
                .Where(c => c.SustituidaEnUtc == null)
                .Select(c => c.TenantTceId)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        return pendientes
            .Where(c => !decididos.Contains(c.TenantTceId))
            .GroupBy(c => c.TenantTceId)
            .Select(g => new AvisoContratoNuevoDto(
                g.Key,
                g.Select(c => c.NombreTce).FirstOrDefault(n => n is not null),
                g.OrderBy(c => c.FechaInicio).ThenBy(c => c.ContratoAccesoId)
                    .Select(c => new ContratoAvisoDto(c.ContratoAccesoId, c.CentroId, c.CentroNombre, c.FechaInicio, c.FechaFin))
                    .ToList()))
            .OrderBy(a => a.Contratos[0].FechaInicio).ThenBy(a => a.TenantTceId)
            .ToList();
    }
}
