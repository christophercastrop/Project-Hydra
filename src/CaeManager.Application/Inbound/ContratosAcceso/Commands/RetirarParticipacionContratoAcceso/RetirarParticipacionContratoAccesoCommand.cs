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
    ICurrentUserService currentUserService, ITenantActual tenantActual, TimeProvider reloj, IAutorizacionInbound autorizacionInbound,
    ITransaccionDeComando transaccion, IInvalidadorAlcance invalidador, IContratosAccesoQueryContext consultas)
    : IRequestHandler<RetirarParticipacionContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(RetirarParticipacionContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (tenantActual.TenantId is not { } tenantId)
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuario)
            return Result.Fallo(ContratoAccesoErrores.SinUsuario);

        return await transaccion.EjecutarAsync(ct => RetirarAsync(request, tenantId, usuario, ct), cancellationToken);
    }

    private async Task<Result> RetirarAsync(RetirarParticipacionContratoAccesoCommand request,
        Guid tenantId, Guid usuario, CancellationToken cancellationToken)
    {
        var contrato = await ContratoAccesoAutorizacion.ReleerParaTransicionAsync(request.ContratoAccesoId,
            repositorio, alcanceDatos, invalidador, cancellationToken, conParticipaciones: true, paraTerminar: consultas);
        if (contrato is null || contrato.TenantId != tenantId || tenantActual.TenantId != tenantId)
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        if (await currentUserService.ObtenerUsuarioActualIdAsync() != usuario
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);

        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);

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
