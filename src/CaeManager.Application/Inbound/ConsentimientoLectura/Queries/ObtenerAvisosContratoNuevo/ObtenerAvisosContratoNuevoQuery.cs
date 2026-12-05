using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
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
/// lista vacía sin leer los contratos vinculados: no poder decidir el par no es un fallo, sino que no hay nada que
/// preguntarle, y un fallo en cada carga de Requerimientos acabaría en LoggingBehavior y en la ventana de salud.
/// Solo la puerta de capacidad (sin <c>ParticipanteTec</c>) responde su fallo <c>SinCapacidad</c>, como todo handler
/// de Inbound (<c>HandlersInboundDeniegaSinCapacidadTests</c>).
/// </para>
/// <para>
/// Responde un <see cref="Result{T}"/> para que <see cref="ExclusionesDelEncargoBehavior{TRequest,TResponse}"/> (área
/// AutorizacionesLectura, excluida del encargo no pleno) devuelva su fallo en vez de lanzar
/// <see cref="ActoExcluidoDelEncargoException"/>: la pantalla trata cualquier fallo como «sin avisos».
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerAvisosContratoNuevoQuery : IRequest<Result<IReadOnlyList<AvisoContratoNuevoDto>>>;

public class ObtenerAvisosContratoNuevoQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ILectorContratosVinculadosTec contratosVinculados,
    IConsentimientoLecturaQueryContext contexto)
    : IRequestHandler<ObtenerAvisosContratoNuevoQuery, Result<IReadOnlyList<AvisoContratoNuevoDto>>>
{
    private const string Pendiente = "PendienteDeConfirmar";

    public async Task<Result<IReadOnlyList<AvisoContratoNuevoDto>>> Handle(
        ObtenerAvisosContratoNuevoQuery request, CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);
        if (autoridad.EsFallido)
            return autoridad.Error.Codigo == AutorizacionInboundErrores.SinCapacidad.Codigo
                ? Result.Fallo<IReadOnlyList<AvisoContratoNuevoDto>>(autoridad.Error)
                : Result.Exito<IReadOnlyList<AvisoContratoNuevoDto>>([]);
        if (tenantActual.TenantId is not { } tenantPropio)
            return Result.Exito<IReadOnlyList<AvisoContratoNuevoDto>>([]);

        var pendientes = (await contratosVinculados.ContratosVinculadosAsync(cancellationToken))
            .Where(c => c.Estado == Pendiente && c.TenantTceId != tenantPropio)
            .ToList();
        if (pendientes.Count == 0)
            return Result.Exito<IReadOnlyList<AvisoContratoNuevoDto>>([]);

        var decididos = (await contexto.ConfirmacionesTenantTce
                .Where(c => c.SustituidaEnUtc == null)
                .Select(c => c.TenantTceId)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        IReadOnlyList<AvisoContratoNuevoDto> avisos = pendientes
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
        return Result.Exito(avisos);
    }
}
