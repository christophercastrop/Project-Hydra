using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;

/// <summary>
/// El Administrador del Tenant TEC retira la asignación de un Trabajador a un contrato de acceso, en cualquier estado de
/// confirmación: si estaba Confirmada, el Tenant TCE deja de leer los Documentos de ese Trabajador por ese contrato
/// (<see cref="AsignacionTrabajadorContratoAcceso.Retirar"/>, una vez).
/// Volver a asignarlo es otra fila (<c>AsignarTrabajadorContratoAccesoCommand</c>).
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record RetirarTrabajadorContratoAccesoCommand(Guid AsignacionId) : ICommand;

public class RetirarTrabajadorContratoAccesoCommandValidator : AbstractValidator<RetirarTrabajadorContratoAccesoCommand>
{
    public RetirarTrabajadorContratoAccesoCommandValidator()
    {
        RuleFor(c => c.AsignacionId).NotEmpty();
    }
}

/// <summary>
/// Autoridad en <see cref="AutoridadDecisionTenantTec"/>, antes de leer nada. La asignación se busca en el Tenant activo
/// (filtro de Tenant y RLS): la de otro Tenant no existe para él y responde lo mismo que una inexistente. Retirar no exige que
/// el contrato siga vinculado ni vigente: quitar lectura siempre se puede. El disparador de inmutabilidad (una retirada, una
/// vez) cierra la carrera entre dos retiradas.
/// </summary>
public class RetirarTrabajadorContratoAccesoCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    IDecisionesTenantTecRepository repositorio,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj)
    : IRequestHandler<RetirarTrabajadorContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(RetirarTrabajadorContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo(autoridad.Error);

        var asignacion = await repositorio.ObtenerAsignacionPorIdAsync(request.AsignacionId, cancellationToken);
        if (asignacion is null)
            return Result.Fallo(DecisionesTenantTecErrores.AsignacionNoEncontrada);
        if (!asignacion.EstaVigente)
            return Result.Fallo(DecisionesTenantTecErrores.YaRetirada);

        try
        {
            asignacion.Retirar(autoridad.Valor, reloj.GetUtcNow().UtcDateTime);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(DecisionesTenantTecErrores.Invalido(ex.Message));
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (ConsentimientoLecturaErrores.EsCarrera(excepcion))
        {
            // Dos retiradas a la vez: el disparador asignacion_trabajador_contrato_inmutable deja pasar una.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(DecisionesTenantTecErrores.YaRetirada);
        }

        return Result.Exito();
    }
}
