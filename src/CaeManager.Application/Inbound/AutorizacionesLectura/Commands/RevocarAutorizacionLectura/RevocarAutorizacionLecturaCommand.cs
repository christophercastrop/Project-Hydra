using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.AutorizacionesLectura.Commands.RevocarAutorizacionLectura;

/// <summary>
/// Revoca la autorización, de forma definitiva: corta desde ese instante la lectura del Tenant destinatario (funciones <c>app_inbound_*</c>), y las copias que
/// ese Tenant ya guardó se quedan. Volver a autorizar es conceder otra.
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record RevocarAutorizacionLecturaCommand(Guid AutorizacionId, Guid Version = default) : ICommand;

public class RevocarAutorizacionLecturaCommandValidator : AbstractValidator<RevocarAutorizacionLecturaCommand>
{
    public RevocarAutorizacionLecturaCommandValidator()
    {
        RuleFor(c => c.AutorizacionId).NotEmpty();
    }
}

public class RevocarAutorizacionLecturaCommandHandler(
    IAutorizacionLecturaRepository repositorio, ICurrentUserService currentUserService, TimeProvider reloj, IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual, IAdministradorDelTenantPropietario administradorDelTenant)
    : IRequestHandler<RevocarAutorizacionLecturaCommand, Result>
{
    public async Task<Result> Handle(RevocarAutorizacionLecturaCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService)
            || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);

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

        autorizacion.Revocar(usuarioId, reloj.GetUtcNow().UtcDateTime);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
