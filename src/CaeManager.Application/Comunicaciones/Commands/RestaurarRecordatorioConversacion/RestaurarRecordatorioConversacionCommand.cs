using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Commands.RestaurarRecordatorioConversacion;

[AreaDelEncargo("Comunicaciones")]
public record RestaurarRecordatorioConversacionCommand(Guid ConversacionId, Guid PropuestaId) : ICommand;

public class RestaurarRecordatorioConversacionCommandValidator : AbstractValidator<RestaurarRecordatorioConversacionCommand>
{
    public RestaurarRecordatorioConversacionCommandValidator()
    {
        RuleFor(c => c.ConversacionId).NotEmpty().WithMessage("El recordatorio debe pertenecer a una conversación.");
        RuleFor(c => c.PropuestaId).NotEmpty().WithMessage("Falta el recordatorio que se restaura.");
    }
}

/// <summary>
/// «Deshacer» tras descartar el recordatorio propuesto: vuelve a Pendiente si la conversación sigue en la misma espera
/// (<see cref="PropuestaRecordatorioConversacion.Restaurar"/>). Mismo alcance que descartarlo
/// (<see cref="AlcanceDatosServiceExtensions.ConversacionVisibleAsync"/>); el rol lo decide
/// <see cref="AutorizacionEscrituraBehavior{TRequest,TResponse}"/>.
/// </summary>
public class RestaurarRecordatorioConversacionCommandHandler(
    IConversacionRepository conversaciones,
    IPropuestaRecordatorioConversacionRepository propuestas,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios)
    : IRequestHandler<RestaurarRecordatorioConversacionCommand, Result>
{
    public async Task<Result> Handle(RestaurarRecordatorioConversacionCommand request, CancellationToken cancellationToken)
    {
        var propuesta = await propuestas.ObtenerPorIdAsync(request.PropuestaId, cancellationToken);

        // La última lectura antes de guardar: aquí no se modifica la conversación, así que su token Version no frena una
        // reasignación. El de la propuesta solo frena que dos personas la resuelvan a la vez.
        var guardada = await alcanceDatos.ObtenerAnclaVisibleAsync(conversaciones, request.ConversacionId, cancellationToken);
        if (guardada is null)
            return Result.Fallo(PuertaEnvioConversacion.NoEncontrada);
        if (propuesta is null || propuesta.ConversacionId != request.ConversacionId)
            return Result.Fallo(Error.Crear("Recordatorio.NoEncontrado", "No encontramos este recordatorio."));

        var restauracion = propuesta.Restaurar(guardada.Estado, guardada.EstadoDesdeUtc);
        if (restauracion.EsFallido)
            return restauracion;

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            descarteCambios.DescartarCambiosPendientes();
            throw;
        }

        return Result.Exito();
    }
}
