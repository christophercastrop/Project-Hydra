using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Commands.ConfirmarIntencionConversacion;

[AreaDelEncargo("Comunicaciones")]
public record ConfirmarIntencionConversacionCommand(Guid ConversacionId, IntencionCae Intencion) : ICommand;

public class ConfirmarIntencionConversacionCommandValidator : AbstractValidator<ConfirmarIntencionConversacionCommand>
{
    public ConfirmarIntencionConversacionCommandValidator()
    {
        RuleFor(c => c.ConversacionId).NotEmpty();
        RuleFor(c => c.Intencion).IsInEnum();
    }
}

public class ConfirmarIntencionConversacionCommandHandler(
    IConversacionRepository conversaciones, IIntencionConversacionRepository intenciones,
    IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork)
    : IRequestHandler<ConfirmarIntencionConversacionCommand, Result>
{
    public async Task<Result> Handle(ConfirmarIntencionConversacionCommand request, CancellationToken cancellationToken)
    {
        // Con las anclas de la base: la conversación que el circuito ya rastree puede ser de antes de una reasignación. Si
        // cambia de aquí al guardado, quien confirma puede haber perdido el acceso: por eso se compara su versión.
        var carga = await alcanceDatos.CargarActualAsync(
            conversaciones, request.ConversacionId,
            Error.Crear("Conversacion.NoEncontrada", "No encontramos esta conversación."), cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo(carga.Error);
        var intencion = await intenciones.ObtenerPorConversacionIdAsync(request.ConversacionId, cancellationToken);
        if (intencion is null)
            return Result.Fallo(Error.Crear("IntencionConversacion.NoEncontrada", "Esta conversación todavía no tiene una propuesta de intención."));
        intencion.Confirmar(request.Intencion);
        conversaciones.ExigirMismaVersionAlGuardar(carga.Valor);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
