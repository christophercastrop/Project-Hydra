using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;

/// <summary>
/// El Tenant TEC devuelve la lectura de sus Documentos a un Tenant TCE cuya lectura había revocado: cierra la revocación
/// vigente, una sola vez. Que el Tenant TCE vuelva a leer depende además del consentimiento vigente y del contrato
/// aceptado. Revocar de nuevo es otra fila.
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record RestablecerLecturaTenantTceCommand(Guid TenantTceId) : ICommand;

public class RestablecerLecturaTenantTceCommandValidator : AbstractValidator<RestablecerLecturaTenantTceCommand>
{
    public RestablecerLecturaTenantTceCommandValidator()
    {
        RuleFor(c => c.TenantTceId).NotEmpty();
    }
}

/// <summary>
/// Solo una cuenta Administrador del propio Tenant TEC (B9-2, Chris, 2026-12-03). Restablecer solo cierra una
/// revocación que el propio Tenant ya escribió (el filtro de Tenant y RLS no dejan ver las de otro), así que no repite
/// la comprobación de contrato vinculado de la revocación: un Tenant TCE que ya no tiene contratos tampoco lee, y su
/// revocación se puede cerrar igual.
/// </summary>
public class RestablecerLecturaTenantTceCommandHandler(
    IConsentimientoLecturaRepository repositorio,
    ICurrentUserService currentUserService,
    TimeProvider reloj,
    IUnitOfWork unitOfWork,
    IAutorizacionInbound autorizacionInbound,
    IDescarteCambiosPendientes descarteCambios,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant)
    : IRequestHandler<RestablecerLecturaTenantTceCommand, Result>
{
    public async Task<Result> Handle(RestablecerLecturaTenantTceCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService)
            || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorConCuentaPropiaAsync(
                currentUserService, tenantActual, administradorDelTenant, cancellationToken))
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia);

        var revocacion = await repositorio.ObtenerRevocacionVigenteAsync(request.TenantTceId, cancellationToken);
        if (revocacion is null)
            return Result.Fallo(ConsentimientoLecturaErrores.SinRevocacion);

        try
        {
            revocacion.Restablecer(usuarioId, reloj.GetUtcNow().UtcDateTime);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(ConsentimientoLecturaErrores.Invalido(ex.Message));
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (ConsentimientoLecturaErrores.EsCarrera(excepcion))
        {
            // Dos restablecimientos a la vez: el token de concurrencia o el disparador que no deja cerrar dos veces paran el
            // segundo.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(ConsentimientoLecturaErrores.SinRevocacion);
        }

        return Result.Exito();
    }
}
