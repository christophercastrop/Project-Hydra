using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Commands.AplicarMacro;

[AreaDelEncargo("Comunicaciones")]
public record AplicarMacroCommand(Guid ConversacionId, Guid MacroId) : ICommand<string>;

public class AplicarMacroCommandHandler(
    IConversacionRepository conversaciones,
    RellenoMacroRespuesta relleno,
    IAlcanceDatosService alcanceDatos,
    IEventoConversacionRepository eventos,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios) : IRequestHandler<AplicarMacroCommand, Result<string>>
{
    public async Task<Result<string>> Handle(AplicarMacroCommand request, CancellationToken cancellationToken)
    {
        // El alcance se decide con las anclas de la base, y con esos mismos datos se rellena la macro. Su versión se compara al
        // guardar: si otra persona reasigna el hilo entre medias, ni se registra la plantilla ni se devuelve el texto.
        var carga = await alcanceDatos.CargarActualAsync(
            conversaciones, request.ConversacionId,
            Error.Crear("Conversacion.NoEncontrada", "No encontramos esta conversación."), cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo<string>(carga.Error);
        var conversacion = carga.Valor;

        var cuerpo = await relleno.RellenarAsync(conversacion, request.MacroId, cancellationToken);
        if (cuerpo.EsFallido)
            return cuerpo;

        eventos.Agregar(new EventoConversacion(conversacion.Id, TipoEventoConversacion.PlantillaAplicada, request.MacroId, DateTime.UtcNow));
        conversaciones.ExigirMismaVersionAlGuardar(conversacion);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // El evento no puede quedar pendiente: el siguiente comando del circuito lo guardaría.
            descarteCambios.DescartarCambiosPendientes();
            throw;
        }

        return cuerpo;
    }
}
