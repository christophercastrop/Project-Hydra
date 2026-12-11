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

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;

/// <summary>
/// Revocación global: el Tenant TEC retira el consentimiento único y, desde ese instante, ningún Tenant TCE lee sus
/// Documentos (C1 en las funciones <c>app_inbound_*</c>). Es definitiva para esa fila: volver a consentir es dar otro
/// consentimiento. Las copias que un Tenant TCE ya guardó se quedan. Revoca solo el consentimiento que vio quien lo pide
/// (<paramref name="ConsentimientoId"/>) y solo si sigue sin revocar en el Tenant activo: una petición hecha sobre C1 no
/// revoca un C2 concedido después.
/// </summary>
/// <param name="ConsentimientoId">El consentimiento que la pantalla mostraba como vigente.</param>
[AreaDelEncargo("AutorizacionesLectura")]
public record RevocarConsentimientoLecturaCommand(Guid ConsentimientoId) : ICommand;

public class RevocarConsentimientoLecturaCommandValidator : AbstractValidator<RevocarConsentimientoLecturaCommand>
{
    public RevocarConsentimientoLecturaCommandValidator()
    {
        RuleFor(c => c.ConsentimientoId).NotEmpty();
    }
}

/// <summary>
/// Solo una cuenta Administrador del propio Tenant TEC, como dar el consentimiento (B9-2, Chris, 2026-12-03). Las
/// revocaciones por Tenant TCE no cambian.
/// </summary>
public class RevocarConsentimientoLecturaCommandHandler(
    IConsentimientoLecturaRepository repositorio,
    ICurrentUserService currentUserService,
    TimeProvider reloj,
    IUnitOfWork unitOfWork,
    IAutorizacionInbound autorizacionInbound,
    IDescarteCambiosPendientes descarteCambios,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant)
    : IRequestHandler<RevocarConsentimientoLecturaCommand, Result>
{
    public async Task<Result> Handle(RevocarConsentimientoLecturaCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService)
            || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorConCuentaPropiaAsync(
                currentUserService, tenantActual, administradorDelTenant, cancellationToken))
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia);

        var consentimiento = await repositorio.ObtenerConsentimientoSinRevocarAsync(cancellationToken);
        if (consentimiento is null)
            return Result.Fallo(ConsentimientoLecturaErrores.SinConsentimiento);
        // Ningún consentimiento tiene Id vacío: una petición que no identifica la decisión vista tampoco cierra nada.
        if (consentimiento.Id != request.ConsentimientoId)
            return Result.Fallo(ConsentimientoLecturaErrores.DecisionCambiada);

        try
        {
            consentimiento.Revocar(usuarioId, reloj.GetUtcNow().UtcDateTime);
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
            // Dos revocaciones a la vez: el token de concurrencia o el disparador que no deja cerrar dos veces paran la segunda.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(ConsentimientoLecturaErrores.SinConsentimiento);
        }

        return Result.Exito();
    }
}
