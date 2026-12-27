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

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso;

/// <summary>
/// El Administrador del Tenant TEC asigna varios de sus Trabajadores a la vez a un contrato de acceso de un Tenant TCE y a su
/// Centro: el drawer «Asignar Trabajadores» (maqueta «Acceso a Centros · confirmar, asignar y emitir», tableros 2.2 y 2.4).
/// Todo o nada (2.4, «Error»): si una asignación no se puede hacer, no se guarda ninguna. Cada asignación nace pendiente de
/// confirmar por el Tenant TCE, como en <c>AsignarTrabajadorContratoAccesoCommand</c>. Devuelve los Ids en el orden pedido.
/// </summary>
/// <param name="CentroId">El Centro que la pantalla mostró para el contrato: tiene que seguir siendo el suyo.</param>
[AreaDelEncargo("AutorizacionesLectura")]
public record AsignarTrabajadoresContratoAccesoCommand(Guid ContratoAccesoId, Guid CentroId, IReadOnlyList<Guid> TrabajadorIds)
    : ICommand<IReadOnlyList<Guid>>;

public class AsignarTrabajadoresContratoAccesoCommandValidator : AbstractValidator<AsignarTrabajadoresContratoAccesoCommand>
{
    /// <summary>Tope de una selección: más que los Trabajadores que cabe esperar en un contrato, para que una petición no crezca sin límite.</summary>
    public const int MaximoPorPeticion = 200;

    public AsignarTrabajadoresContratoAccesoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.TrabajadorIds).Cascade(CascadeMode.Stop).NotEmpty()
            .Must(ids => ids.Count <= MaximoPorPeticion).WithMessage($"Como mucho {MaximoPorPeticion} Trabajadores a la vez.")
            .Must(ids => ids.Distinct().Count() == ids.Count).WithMessage("Un Trabajador repetido en la selección.");
        RuleForEach(c => c.TrabajadorIds).NotEmpty();
    }
}

/// <summary>
/// Autoridad en <see cref="AutoridadDecisionTenantTec"/> antes de leer nada y otra vez antes de confirmar.
/// Lo demás, con el mismo criterio que el singular, en
/// <see cref="AsignacionTrabajadoresTec"/>: todas o ninguna, con los Trabajadores bloqueados hasta el COMMIT.
/// </summary>
public class AsignarTrabajadoresContratoAccesoCommandHandler(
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
    : IRequestHandler<AsignarTrabajadoresContratoAccesoCommand, Result<IReadOnlyList<Guid>>>
{
    public async Task<Result<IReadOnlyList<Guid>>> Handle(AsignarTrabajadoresContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        var autoridad = await ComprobarAutoridadAsync(cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo<IReadOnlyList<Guid>>(autoridad.Error);

        if (tenantActual.TenantId is not { } tenantPropio)
            return Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.ContratoNoEncontrado);

        return await AsignacionTrabajadoresTec.AsignarAsync(
            autoridad.Valor, ComprobarAutoridadAsync, tenantPropio, request.ContratoAccesoId, request.CentroId, request.TrabajadorIds, contratosVinculados,
            trabajadoresContext, repositorio, unitOfWork, descarteCambios, bloqueo, reloj, cancellationToken);
    }

    private Task<Result<Guid>> ComprobarAutoridadAsync(CancellationToken cancellationToken) =>
        AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);
}
