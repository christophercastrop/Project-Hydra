using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.CambiarSuspensionContratoAcceso;

public enum AccionSuspensionContrato
{
    Suspender = 1,
    Reanudar = 2,
}

/// <summary>La acción es explícita. Reintentar una orden nunca invierte el cambio anterior.</summary>
[AreaDelEncargo("ContratosAcceso")]
public record CambiarSuspensionContratoAccesoCommand(Guid Id, AccionSuspensionContrato Accion, Guid Version)
    : ICommand, IComandoInbound;

public class CambiarSuspensionContratoAccesoCommandValidator : AbstractValidator<CambiarSuspensionContratoAccesoCommand>
{
    public CambiarSuspensionContratoAccesoCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
        RuleFor(c => c.Accion).IsInEnum();
    }
}

public class CambiarSuspensionContratoAccesoCommandHandler(
    IContratoAccesoRepository repositorio, IContratosAccesoQueryContext consultas, IAlcanceDatosService alcance,
    IUnitOfWork unidad, ICurrentUserService usuario, IAutorizacionInbound autorizacion, IInvalidadorAlcance invalidador,
    ITransaccionDeComando transaccion)
    : IRequestHandler<CambiarSuspensionContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(CambiarSuspensionContratoAccesoCommand request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        return await transaccion.EjecutarAsync(dentro => AplicarAsync(request, dentro), ct);
    }

    private async Task<Result> AplicarAsync(CambiarSuspensionContratoAccesoCommand request, CancellationToken ct)
    {
        invalidador.Invalidar();
        var previo = await repositorio.ReleerPorIdAsync(request.Id, ct);
        if (previo is null || !await GestionableAsync(previo, ct))
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);

        // Las entradas toman el mismo cerrojo en modo compartido antes de evaluar la aptitud.
        // Durante la espera pueden cambiar la cartera, el contrato o la vigencia del Centro.
        await repositorio.BloquearVigenciaDelCentroAsync(previo.CentroId, ct);
        invalidador.Invalidar();
        var contrato = await repositorio.ReleerPorIdAsync(request.Id, ct);
        if (contrato is null || contrato.CentroId != previo.CentroId || !await GestionableAsync(contrato, ct))
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);

        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);
        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);
        if (await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.SinUsuario);

        if (request.Accion == AccionSuspensionContrato.Reanudar
            && !await consultas.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, ct))
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);

        try
        {
            switch (request.Accion)
            {
                case AccionSuspensionContrato.Suspender: contrato.Suspender(); break;
                case AccionSuspensionContrato.Reanudar: contrato.Reanudar(); break;
                default: return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida("La acción de suspensión no es válida."));
            }
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida(ex.Message));
        }

        await unidad.SaveChangesAsync(ct);
        return Result.Exito();
    }

    private async Task<bool> GestionableAsync(ContratoAcceso contrato, CancellationToken ct) =>
        await ContratoAccesoAutorizacion.GestionableAsync(contrato.ClienteEmpresarialId, alcance, ct)
        && (await alcance.ObtenerCentroIdsVisiblesAsync(ct) is not { } centros || centros.Contains(contrato.CentroId));
}
