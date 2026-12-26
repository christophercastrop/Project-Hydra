using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadorContratoAcceso;

/// <summary>
/// El Administrador del Tenant TEC asigna uno de sus Trabajadores a un contrato de acceso de un Tenant TCE y a su Centro
/// (<see cref="AsignacionTrabajadorContratoAcceso"/>, CA-22, condición C4). La asignación nace pendiente de confirmar por el
/// Tenant TCE (D3): el Tenant TEC no se la confirma a sí mismo. Con las demás condiciones, el Tenant TCE lee los Documentos
/// de ese Trabajador por ese contrato solo cuando la confirma; mientras está pendiente, el Tenant TEC ya ve sus
/// requerimientos y sube (D5). Devuelve el Id de la asignación.
/// </summary>
/// <param name="CentroId">El Centro que la pantalla mostró para el contrato: tiene que seguir siendo el suyo.</param>
[AreaDelEncargo("AutorizacionesLectura")]
public record AsignarTrabajadorContratoAccesoCommand(Guid ContratoAccesoId, Guid CentroId, Guid TrabajadorId) : ICommand<Guid>;

public class AsignarTrabajadorContratoAccesoCommandValidator : AbstractValidator<AsignarTrabajadorContratoAccesoCommand>
{
    public AsignarTrabajadorContratoAccesoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.TrabajadorId).NotEmpty();
    }
}

/// <summary>
/// Autoridad en <see cref="AutoridadDecisionTenantTec"/>, antes de leer nada y otra vez antes de confirmar.
/// Lo demás (contrato vinculado y no propio, su
/// Centro, el Trabajador propio y vivo releído con su fila bloqueada, y ninguna asignación vigente al contrato) es el criterio
/// de <see cref="AsignacionTrabajadoresTec"/>, el mismo que el del lote. Una Rechazada no ocupa el hueco y se puede volver a
/// asignar (otra fila, que nace pendiente).
/// </summary>
public class AsignarTrabajadorContratoAccesoCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ILectorContratosVinculadosTec contratosVinculados,
    ITrabajadoresQueryContext trabajadoresContext,
    IDecisionesTenantTecRepository repositorio,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    IBloqueoTrabajadoresAsignables bloqueo,
    TimeProvider reloj)
    : IRequestHandler<AsignarTrabajadorContratoAccesoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(AsignarTrabajadorContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        var autoridad = await ComprobarAutoridadAsync(cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo<Guid>(autoridad.Error);

        if (tenantActual.TenantId is not { } tenantPropio)
            return Result.Fallo<Guid>(DecisionesTenantTecErrores.ContratoNoEncontrado);

        var asignadas = await AsignacionTrabajadoresTec.AsignarAsync(
            autoridad.Valor, ComprobarAutoridadAsync, tenantPropio, request.ContratoAccesoId, request.CentroId, [request.TrabajadorId], contratosVinculados,
            trabajadoresContext, repositorio, unitOfWork, descarteCambios, bloqueo, reloj, cancellationToken);
        return asignadas.EsFallido ? Result.Fallo<Guid>(asignadas.Error) : Result.Exito(asignadas.Valor.Single());
    }

    private Task<Result<Guid>> ComprobarAutoridadAsync(CancellationToken cancellationToken) =>
        AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);
}
