using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;

[AreaDelEncargo("ContratosAcceso")]
public record AnularParticipacionContratoAccesoCommand(Guid ContratoAccesoId, Guid ParticipacionId, Guid Version)
    : ICommand, IComandoInbound;

public class AnularParticipacionContratoAccesoCommandValidator : AbstractValidator<AnularParticipacionContratoAccesoCommand>
{
    public AnularParticipacionContratoAccesoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.ParticipacionId).NotEmpty();
    }
}

public class AnularParticipacionContratoAccesoCommandHandler(
    IContratoAccesoRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, ITenantActual tenantActual, TimeProvider reloj, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<AnularParticipacionContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(AnularParticipacionContratoAccesoCommand request, CancellationToken cancellationToken)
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
            contrato.AnularParticipacionPorId(request.ParticipacionId, usuario, reloj.GetUtcNow().UtcDateTime);
        }
        catch (ArgumentException)
        {
            return Result.Fallo(ContratoAccesoErrores.SinUsuario);
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida(ex.Message));
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
