using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Commands.CambiarEstadoConversacion;

[AreaDelEncargo("Comunicaciones")]
public record CambiarEstadoConversacionCommand(Guid ConversacionId, EstadoConversacion NuevoEstado) : ICommand;

public class CambiarEstadoConversacionCommandValidator : AbstractValidator<CambiarEstadoConversacionCommand>
{
    public CambiarEstadoConversacionCommandValidator()
    {
        RuleFor(c => c.ConversacionId).NotEmpty().WithMessage("El cambio de estado debe indicar una conversación.");
        RuleFor(c => c.NuevoEstado).IsInEnum();
    }
}

public class CambiarEstadoConversacionCommandHandler(
    IConversacionRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork)
    : IRequestHandler<CambiarEstadoConversacionCommand, Result>
{
    public async Task<Result> Handle(CambiarEstadoConversacionCommand request, CancellationToken cancellationToken)
    {
        // Ver AsignarEjecutivoConversacionCommandHandler (hallazgo N-3).
        var carga = await alcanceDatos.CargarParaModificarAsync(
            repositorio, request.ConversacionId, PuertaEnvioConversacion.NoEncontrada, cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo(carga.Error);
        var conversacion = carga.Valor;

        if (conversacion.Estado == EstadoConversacion.Cerrada && request.NuevoEstado == EstadoConversacion.Abierta
            && conversacion.ConexionIntegracionId is { } conexionId && conversacion.HiloExternoId is { } hiloId)
        {
            var activa = await repositorio.ObtenerPorHiloExternoAsync(conexionId, hiloId, cancellationToken);
            if (activa is not null)
                return Result.Fallo(Error.Crear("Conversacion.TieneContinuacionActiva", "Este hilo ya tiene una continuación activa."));
        }

        // La máquina de estados vive en el dominio (TransicionesEstadoConversacion): una transición no permitida vuelve
        // como fallo legible y no llega a guardarse.
        var cambio = conversacion.CambiarEstado(request.NuevoEstado);
        if (cambio.EsFallido)
            return cambio;

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
