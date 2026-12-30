using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Commands.ResolverRespuestaSugerida;

public enum AccionRespuestaSugerida
{
    Insertar = 0,
    Confirmar = 1,
    Descartar = 2
}

[AreaDelEncargo("Comunicaciones")]
public record ResolverRespuestaSugeridaCommand(Guid RespuestaSugeridaId, AccionRespuestaSugerida Accion) : ICommand;

public class ResolverRespuestaSugeridaCommandValidator : AbstractValidator<ResolverRespuestaSugeridaCommand>
{
    public ResolverRespuestaSugeridaCommandValidator()
    {
        RuleFor(c => c.RespuestaSugeridaId).NotEmpty().WithMessage("Indica la respuesta sugerida.");
        RuleFor(c => c.Accion).IsInEnum().WithMessage("Esa acción no existe.");
    }
}

/// <summary>
/// Una persona inserta, confirma o descarta la respuesta sugerida. Solo escribe el estado: ni edita el texto ni envía nada.
/// Quién puede lo decide <see cref="AutorizacionEscrituraBehavior{TRequest,TResponse}"/>; aquí va el alcance de la
/// conversación dueña, con las anclas que tiene en la base y la misma respuesta que si la sugerencia no existiera. Si la
/// conversación cambia antes de guardar, es un conflicto: quien resuelve puede haber perdido el acceso.
/// </summary>
public class ResolverRespuestaSugeridaCommandHandler(
    IConversacionRepository conversaciones,
    IRespuestaSugeridaRepository respuestas,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork,
    IComunicacionesQueryContext comunicaciones,
    RellenoMacroRespuesta? relleno = null)
    : IRequestHandler<ResolverRespuestaSugeridaCommand, Result>
{
    public async Task<Result> Handle(ResolverRespuestaSugeridaCommand request, CancellationToken cancellationToken)
    {
        var noEncontrada = Error.Crear("Sugerencia.NoEncontrada", "No encontramos esta respuesta sugerida.");

        var respuesta = await respuestas.ObtenerPorIdAsync(request.RespuestaSugeridaId, cancellationToken);
        if (respuesta is null)
            return Result.Fallo(noEncontrada);

        var carga = await alcanceDatos.CargarActualAsync(conversaciones, respuesta.ConversacionId, noEncontrada, cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo(carga.Error);

        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } autorId)
            return Result.Fallo(Error.Crear("Sugerencia.SinAutor", "No pudimos identificar quién resuelve la sugerencia."));

        if (request.Accion != AccionRespuestaSugerida.Descartar &&
            !await comunicaciones.VigentesAsync(respuesta, relleno, cancellationToken))
            return Result.Fallo(OrigenContenidoEnvio.SugerenciaNoUtilizable);

        var resultado = request.Accion switch
        {
            AccionRespuestaSugerida.Insertar => respuesta.Insertar(),
            AccionRespuestaSugerida.Confirmar => respuesta.Confirmar(autorId, DateTime.UtcNow),
            AccionRespuestaSugerida.Descartar => respuesta.Descartar(),
            _ => Result.Fallo(RespuestaSugerida.ErrorTransicionNoPermitida)
        };
        if (resultado.EsFallido)
            return resultado;
        conversaciones.ExigirMismaVersionAlGuardar(carga.Valor);

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
