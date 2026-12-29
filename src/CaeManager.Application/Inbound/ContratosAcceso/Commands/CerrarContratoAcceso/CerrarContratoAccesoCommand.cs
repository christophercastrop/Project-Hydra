using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Eventos;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;

/// <summary>
/// Finaliza el contrato con su cierre real, desde Activo o desde Suspendido ya empezado (DECISION_LOG 2026-12-06):
/// <c>ContratoAcceso.Finalizar</c>, con el día de negocio de Europe/Madrid como «hoy». Un Suspendido finalizado no
/// recupera el acceso que la suspensión le retiró (conserva el estado Suspendido con el cierre real, que se muestra
/// Finalizado). Un Suspendido que aún no ha empezado responde <c>ContratoAcceso.TransicionNoPermitida</c>: su baja es
/// Eliminar. Conserva el nombre de M1; un Finalizado no se reabre (D-21). El hecho <c>ContratoAccesoFinalizado</c> es el
/// mismo desde los dos estados, y la cascada a asignaciones y subcontratas que cuelgue de él llega con B-18.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record CerrarContratoAccesoCommand(Guid Id, DateOnly FechaCierre, Guid Version) : ICommand, IComandoInbound;

public class CerrarContratoAccesoCommandValidator : AbstractValidator<CerrarContratoAccesoCommand>
{
    public CerrarContratoAccesoCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
    }
}

public class CerrarContratoAccesoCommandHandler(
    IContratoAccesoRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound,
    IBandejaSalidaEventos bandejaSalida, TimeProvider reloj, ITransaccionDeComando transaccion, IInvalidadorAlcance invalidador,
    IContratosAccesoQueryContext consultas)
    : IRequestHandler<CerrarContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(CerrarContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        return await transaccion.EjecutarAsync(ct => FinalizarAsync(request, ct), cancellationToken);
    }

    private async Task<Result> FinalizarAsync(CerrarContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        var contrato = await ContratoAccesoAutorizacion.ReleerParaTransicionAsync(
            request.Id, repositorio, alcanceDatos, invalidador, cancellationToken, paraTerminar: consultas);
        if (contrato is null)
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);

        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);

        // «Ya cerrado» es solo el Finalizado (también el que cerró la versión anterior durante el relevo:
        // ContratoAcceso.EstadoEfectivo). Un Cancelado o un Rechazado no se finalizó nunca, aunque la versión anterior le
        // haya escrito un cierre real: es una transición no permitida, que Finalizar rechaza.
        if (contrato.EstadoEfectivo == EstadoContratoAcceso.Finalizado)
            return Result.Fallo(Error.Crear("ContratoAcceso.YaCerrado", "Este contrato de acceso ya está cerrado."));

        try
        {
            contrato.Finalizar(request.FechaCierre, DiaDeNegocio.Hoy(reloj));
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(Error.Crear("ContratoAcceso.FechaCierreInvalida", ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida(ex.Message));
        }

        // El hecho va en el mismo guardado que el cierre (bandeja de salida, IN-41): se confirman los dos o ninguno.
        bandejaSalida.Registrar(new ContratoAccesoFinalizado(
            contrato.Id, contrato.CentroId, contrato.EmpresaContratistaId, contrato.FechaCierreReal ?? request.FechaCierre));

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
