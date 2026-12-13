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

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;

/// <summary>
/// El Tenant TEC deja de dar lectura de sus Documentos a un Tenant TCE concreto, aunque el consentimiento siga vigente
/// (C2). La revocación no se liga al consentimiento: sobrevive a una revocación global y a un consentimiento nuevo
/// (Chris, 2026-12-02). Volver a dar lectura es <c>RestablecerLecturaTenantTceCommand</c>.
/// </summary>
/// <param name="TenantTceId">El Tenant TCE con contrato visible o con una confirmación o asignación registrada
/// en el Tenant TEC, incluso si la confirmación fue sustituida o la asignación retirada.</param>
[AreaDelEncargo("AutorizacionesLectura")]
public record RevocarLecturaTenantTceCommand(Guid TenantTceId) : ICommand;

public class RevocarLecturaTenantTceCommandValidator : AbstractValidator<RevocarLecturaTenantTceCommand>
{
    public RevocarLecturaTenantTceCommandValidator()
    {
        RuleFor(c => c.TenantTceId).NotEmpty();
    }
}

/// <summary>
/// Solo una cuenta Administrador del propio Tenant TEC (B9-2, Chris, 2026-12-03). La autoridad se mira antes de leer
/// nada, para que quien no puede revocar tampoco pueda sondear con qué Tenants hay contratos; sin Tenant resuelto ya
/// falla ahí. El Tenant TCE tiene que aparecer en
/// <see cref="ILectorContratosVinculadosTec"/> o, si la función ya no lo lista (por ejemplo, porque su línea Inbound
/// caducó), tener una confirmación del par o una asignación de Trabajador en las tablas propias del Tenant TEC
/// (<see cref="IConsentimientoLecturaRepository.TieneRelacionPropiaConTenantTceAsync"/>): así se puede revocar a quien
/// leyó y volvería a leer al renovar su línea, sin abrir la revocación a un Tenant arbitrario. El propio Tenant se
/// rechaza antes de leer nada (lo repite el CHECK <c>CK_RevocacionesLecturaTce_TceAjeno</c>).
/// </summary>
public class RevocarLecturaTenantTceCommandHandler(
    IConsentimientoLecturaRepository repositorio,
    ILectorContratosVinculadosTec contratosVinculados,
    ICurrentUserService currentUserService,
    TimeProvider reloj,
    IUnitOfWork unitOfWork,
    IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual,
    IDescarteCambiosPendientes descarteCambios,
    IAdministradorDelTenantPropietario administradorDelTenant)
    : IRequestHandler<RevocarLecturaTenantTceCommand, Result>
{
    public async Task<Result> Handle(RevocarLecturaTenantTceCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService)
            || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorConCuentaPropiaAsync(
                currentUserService, tenantActual, administradorDelTenant, cancellationToken))
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia);

        // El propio Tenant nunca es un Tenant TCE ajeno (también lo para el CHECK CK_RevocacionesLecturaTce_TceAjeno), y sin
        // Tenant resuelto no se revoca nada. Sin Tenant ya falló antes la cuenta propia (B9-2); la rama se queda como
        // defensa en profundidad, con el mismo error, para no decir más de lo que ya dice la lista.
        if (tenantActual.TenantId is not { } tenantPropio || request.TenantTceId == tenantPropio)
            return Result.Fallo(ConsentimientoLecturaErrores.SinContratoVinculado);

        var vinculados = await contratosVinculados.ContratosVinculadosAsync(cancellationToken);
        if (!vinculados.Any(c => c.TenantTceId == request.TenantTceId)
            && !await repositorio.TieneRelacionPropiaConTenantTceAsync(request.TenantTceId, cancellationToken))
            return Result.Fallo(ConsentimientoLecturaErrores.SinContratoVinculado);

        // El índice único filtrado (una revocación vigente por par) cierra la carrera entre dos revocaciones.
        if (await repositorio.ObtenerRevocacionVigenteAsync(request.TenantTceId, cancellationToken) is not null)
            return Result.Fallo(ConsentimientoLecturaErrores.LecturaYaRevocada);

        RevocacionLecturaTenantTce revocacion;
        try
        {
            revocacion = RevocacionLecturaTenantTce.Revocar(request.TenantTceId, usuarioId, reloj.GetUtcNow().UtcDateTime);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(ConsentimientoLecturaErrores.Invalido(ex.Message));
        }

        repositorio.AgregarRevocacion(revocacion);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (ConsentimientoLecturaErrores.EsCarrera(excepcion))
        {
            // Dos revocaciones a la vez: el índice único filtrado IX_RevocacionesLecturaTce_UnaVigentePorPar deja pasar una.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(ConsentimientoLecturaErrores.LecturaYaRevocada);
        }

        return Result.Exito();
    }
}
