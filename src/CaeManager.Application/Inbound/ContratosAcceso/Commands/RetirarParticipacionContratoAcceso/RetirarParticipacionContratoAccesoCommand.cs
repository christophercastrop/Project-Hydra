using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;

[AreaDelEncargo("ContratosAcceso")]
public record RetirarParticipacionContratoAccesoCommand(
    Guid ContratoAccesoId, Guid ParticipacionId, DateOnly FechaRetirada, Guid Version)
    : ICommand, IComandoInbound;

public class RetirarParticipacionContratoAccesoCommandValidator : AbstractValidator<RetirarParticipacionContratoAccesoCommand>
{
    public RetirarParticipacionContratoAccesoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.ParticipacionId).NotEmpty();
        RuleFor(c => c.FechaRetirada).NotEmpty();
    }
}

public class RetirarParticipacionContratoAccesoCommandHandler(
    IContratoAccesoRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, ITenantActual tenantActual, TimeProvider reloj, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<RetirarParticipacionContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(RetirarParticipacionContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var contrato = await repositorio.ObtenerConParticipacionesPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || tenantActual.TenantId is not { } tenantId || contrato.TenantId != tenantId
            || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);

        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);

        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);

        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuario)
            return Result.Fallo(ContratoAccesoErrores.SinUsuario);

        try
        {
            contrato.RetirarParticipacionPorId(request.ParticipacionId, request.FechaRetirada, usuario, reloj.GetUtcNow().UtcDateTime);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(Error.Crear("ContratoAcceso.FechaRetiradaInvalida", ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida(ex.Message));
        }

        // Al guardar FechaRetirada, avisar_retirada_participacion_inbound publica
        // RecalcularCumplimientoInbound en esta misma transacción, también durante el relevo.
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
