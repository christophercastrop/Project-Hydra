using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;

/// <summary>
/// El Tenant TEC deja de dar lectura de sus Documentos a un Tenant TCE concreto, aunque el consentimiento siga vigente
/// (C2). La revocación no se liga al consentimiento: sobrevive a una revocación global y a un consentimiento nuevo
/// (Chris, 2026-12-02). Volver a dar lectura es <c>RestablecerLecturaTenantTceCommand</c>.
/// </summary>
/// <param name="TenantTceId">El Tenant TCE. Solo uno con algún contrato de acceso vinculado con el Tenant activo.</param>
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
/// Solo el Administrador del Tenant TEC. El rol se mira antes de leer nada, para que quien no puede revocar tampoco
/// pueda sondear con qué Tenants hay contratos. El Tenant TCE tiene que aparecer en
/// <see cref="ILectorContratosVinculadosTec"/>: no se revoca a un Tenant arbitrario, y el propio Tenant nunca aparece
/// (lo repite el CHECK <c>CK_RevocacionesLecturaTce_TceAjeno</c>).
/// </summary>
public class RevocarLecturaTenantTceCommandHandler(
    IConsentimientoLecturaRepository repositorio,
    ILectorContratosVinculadosTec contratosVinculados,
    ICurrentUserService currentUserService,
    TimeProvider reloj,
    IUnitOfWork unitOfWork,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<RevocarLecturaTenantTceCommand, Result>
{
    public async Task<Result> Handle(RevocarLecturaTenantTceCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService)
            || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);

        var vinculados = await contratosVinculados.ContratosVinculadosAsync(cancellationToken);
        if (!vinculados.Any(c => c.TenantTceId == request.TenantTceId))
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
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
