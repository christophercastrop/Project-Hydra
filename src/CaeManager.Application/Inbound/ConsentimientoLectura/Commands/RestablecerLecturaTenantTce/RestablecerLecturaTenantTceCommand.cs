using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;

/// <summary>
/// El Tenant TEC devuelve la lectura de sus Documentos a un Tenant TCE cuya lectura había revocado: cierra la revocación
/// que vio quien lo pide (<paramref name="RevocacionId"/>), solo si sigue vigente y una sola vez: una petición hecha sobre
/// R1 no cierra un R2 escrito después para el mismo Tenant TCE. Que el Tenant TCE vuelva a leer depende además del
/// consentimiento vigente y del contrato aceptado. Revocar de nuevo es otra fila.
/// </summary>
/// <param name="RevocacionId">La revocación que la pantalla mostraba como vigente para ese Tenant TCE.</param>
/// <remarks>
/// Sin validador a propósito: <c>ValidationBehavior</c> corre antes del handler, y rechazar ahí un id vacío respondería a
/// una cuenta sin autoridad del Tenant TEC algo distinto de la denegación. El handler trata el id vacío después de la
/// autoridad.
/// </remarks>
[AreaDelEncargo("AutorizacionesLectura")]
public record RestablecerLecturaTenantTceCommand(Guid TenantTceId, Guid RevocacionId) : ICommand;

/// <summary>
/// Solo una cuenta Administrador del propio Tenant TEC (B9-2, Chris, 2026-12-03). Restablecer solo cierra una
/// revocación que el propio Tenant ya escribió (el filtro de Tenant y RLS no dejan ver las de otro), así que no repite
/// la comprobación de contrato vinculado de la revocación: un Tenant TCE que ya no tiene contratos tampoco lee, y su
/// revocación se puede cerrar igual.
/// </summary>
/// <remarks>
/// Respuestas, después de capacidad y autoridad: <see cref="ConsentimientoLecturaErrores.SinRevocacion"/> si la
/// revocación vista no existe en el Tenant activo o es de otro Tenant TCE; <see cref="ConsentimientoLecturaErrores.DecisionCambiada"/>
/// si el id viene vacío, si la vista ya se restableció (haya o no otra vigente después) o si otra petición la restablece
/// entre la lectura y el guardado. La de otro Tenant no existe para el filtro de Tenant ni para RLS, así que responde
/// igual que un id inventado y no revela que exista.
/// </remarks>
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

        // Ninguna revocación tiene Id vacío: una petición que no identifica la decisión vista no cierra nada.
        if (request.RevocacionId == Guid.Empty)
            return Result.Fallo(ConsentimientoLecturaErrores.DecisionCambiada);

        var revocacion = await repositorio.ObtenerRevocacionAsync(request.RevocacionId, cancellationToken);
        if (revocacion is null || revocacion.TenantTceId != request.TenantTceId)
            return Result.Fallo(ConsentimientoLecturaErrores.SinRevocacion);
        if (!revocacion.EstaVigente)
            return Result.Fallo(ConsentimientoLecturaErrores.DecisionCambiada);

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
        catch (DbUpdateException excepcion) when (ConsentimientoLecturaErrores.EsCierreYaHecho(excepcion))
        {
            // Otra petición restableció la fila vista después de leerla aquí: el disparador que no deja cerrar dos veces (o
            // un UPDATE sin fila) para este. La decisión vista cambió.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(ConsentimientoLecturaErrores.DecisionCambiada);
        }

        return Result.Exito();
    }
}
