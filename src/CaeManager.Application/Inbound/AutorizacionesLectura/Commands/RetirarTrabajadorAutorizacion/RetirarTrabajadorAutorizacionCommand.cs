using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.AutorizacionesLectura.Commands.RetirarTrabajadorAutorizacion;

/// <summary>Retira un Trabajador de una autorización sin revocar: borra su fila, que no tiene UPDATE.</summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record RetirarTrabajadorAutorizacionCommand(Guid AutorizacionId, Guid TrabajadorId, Guid Version = default) : ICommand;

public class RetirarTrabajadorAutorizacionCommandValidator : AbstractValidator<RetirarTrabajadorAutorizacionCommand>
{
    public RetirarTrabajadorAutorizacionCommandValidator()
    {
        RuleFor(c => c.AutorizacionId).NotEmpty();
        RuleFor(c => c.TrabajadorId).NotEmpty();
    }
}

public class RetirarTrabajadorAutorizacionCommandHandler(
    IAutorizacionLecturaRepository repositorio, ICurrentUserService currentUserService, IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual, IAdministradorDelTenantPropietario administradorDelTenant)
    : IRequestHandler<RetirarTrabajadorAutorizacionCommand, Result>
{
    public async Task<Result> Handle(RetirarTrabajadorAutorizacionCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);

        // Recortar la lectura es retirarla: solo una cuenta Administrador del propio Tenant (B9-2).
        if (!await AutorizacionLecturaAutoridad.EsAdministradorConCuentaPropiaAsync(
                currentUserService, tenantActual, administradorDelTenant, cancellationToken))
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia);

        var autorizacion = await repositorio.ObtenerPorIdAsync(request.AutorizacionId, cancellationToken);
        if (autorizacion is null)
            return Result.Fallo(AutorizacionLecturaAutoridad.NoEncontrada);

        if (ConcurrenciaOptimista.Verificar(autorizacion, request.Version, "esta autorización de lectura") is { } conflicto)
            return Result.Fallo(conflicto);

        if (autorizacion.EstaRevocada)
            return Result.Fallo(AutorizacionLecturaAutoridad.Revocada);

        var fila = (await repositorio.ObtenerTrabajadoresAsync(autorizacion.Id, cancellationToken))
            .FirstOrDefault(t => t.TrabajadorId == request.TrabajadorId);
        if (fila is null)
            return Result.Fallo(AutorizacionLecturaAutoridad.TrabajadorNoEncontrado);

        autorizacion.RetirarTrabajador(fila);
        repositorio.RetirarTrabajador(fila);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
