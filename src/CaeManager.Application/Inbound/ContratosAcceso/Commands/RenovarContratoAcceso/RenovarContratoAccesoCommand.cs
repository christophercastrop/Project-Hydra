using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;

/// <summary>
/// Renovar amplía la vigencia del contrato sin cambiar de estado (duda 3, DECISION_LOG 2026-11-14): fin nuevo posterior
/// al actual, solo en un contrato Activo o Suspendido. Deja el fin anterior y el nuevo, quién y cuándo, en el historial de
/// vigencia (B-05).
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record RenovarContratoAccesoCommand(Guid Id, DateOnly NuevaFechaFin, Guid Version) : ICommand, IComandoInbound;

public class RenovarContratoAccesoCommandValidator : AbstractValidator<RenovarContratoAccesoCommand>
{
    public RenovarContratoAccesoCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
    }
}

public class RenovarContratoAccesoCommandHandler(
    IContratoAccesoRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, TimeProvider reloj, IAutorizacionInbound autorizacionInbound,
    IContratosAccesoQueryContext consultas, ITenantActual tenantActual, ITransaccionDeComando transaccion, IInvalidadorAlcance invalidador)
    : IRequestHandler<RenovarContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(RenovarContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (tenantActual.TenantId is not { } tenant || tenant == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId || usuarioId == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.SinUsuario);
        return await transaccion.EjecutarAsync(ct => RenovarAsync(request, tenant, usuarioId, ct), cancellationToken);
    }

    private async Task<Result> RenovarAsync(RenovarContratoAccesoCommand request, Guid tenant, Guid usuarioId,
        CancellationToken cancellationToken)
    {
        var contrato = await ContratoAccesoAutorizacion.ReleerParaTransicionAsync(request.Id, repositorio,
            alcanceDatos, invalidador, cancellationToken);
        if (contrato is null || contrato.TenantId != tenant || tenantActual.TenantId != tenant
            || !await consultas.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, cancellationToken))
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        if (await currentUserService.ObtenerUsuarioActualIdAsync() != usuarioId
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        // Única fuente del código contractual: el validador no rechaza la versión vacía, porque su ValidationException se saltaría este código.
        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);

        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);

        try
        {
            var ahora = reloj.GetUtcNow().UtcDateTime;
            contrato.Renovar(request.NuevaFechaFin, usuarioId, ahora);
            await ContratoGeneral.PropagarAsync(contrato, OrigenCambioVigencia.Renovacion, usuarioId, ahora, repositorio, cancellationToken);
        }
        catch (ParticipacionPosteriorAlNuevoFinException)
        {
            return Result.Fallo(ContratoAccesoErrores.FinAnteriorAUnaParticipacion);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(Error.Crear("ContratoAcceso.FechaFinInvalida", ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida(ex.Message));
        }

        if (await ContratoGeneral.GuardarAsync(contrato, unitOfWork, cancellationToken) is { } choque)
            return Result.Fallo(choque);

        return Result.Exito();
    }
}
