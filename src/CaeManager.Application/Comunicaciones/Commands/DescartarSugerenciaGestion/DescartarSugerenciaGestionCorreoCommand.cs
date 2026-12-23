using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaGestion;

/// <summary>
/// El Gestor decide que este ítem no aplica (falso positivo, o ya se gestionó a mano) — lo retira
/// de la Bandeja sin crear ninguna Gestion. <paramref name="Id"/> es el ítem
/// (DetalleSugerenciaGestionCorreo), no la sugerencia completa: un correo puede sugerir varios
/// ítems a la vez, y descartar uno no afecta al resto.
///
/// Asignación de Cartera: el ítem solo se descarta si quien mira alcanza la Conversación del
/// mensaje que lo originó, el mismo criterio con el que <c>ObtenerConversacionPorIdQuery</c> se
/// lo enseña. Fuera de alcance responde igual que un ítem que no existe, para no delatarlo.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record DescartarSugerenciaGestionCorreoCommand(Guid Id) : ICommand;

public class DescartarSugerenciaGestionCorreoCommandHandler(
    IDetalleSugerenciaGestionCorreoRepository repositorio, IComunicacionesQueryContext comunicacionesContext,
    IConversacionRepository conversaciones, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork, IDescarteCambiosPendientes descarteCambios)
    : IRequestHandler<DescartarSugerenciaGestionCorreoCommand, Result>
{
    private static readonly Error NoEncontrada =
        Error.Crear("SugerenciaGestionCorreo.NoEncontrada", "No encontramos esta sugerencia.");

    public async Task<Result> Handle(DescartarSugerenciaGestionCorreoCommand request, CancellationToken cancellationToken)
    {
        var origen = await (
            from detalle in comunicacionesContext.DetallesSugerenciaGestionCorreo
            where detalle.Id == request.Id
            join sugerencia in comunicacionesContext.SugerenciasGestionCorreo on detalle.SugerenciaGestionCorreoId equals sugerencia.Id
            join mensaje in comunicacionesContext.Mensajes on sugerencia.MensajeId equals mensaje.Id
            select new { mensaje.Id, mensaje.ConversacionId })
            .FirstOrDefaultAsync(cancellationToken);

        if (origen is null)
            return Result.Fallo(NoEncontrada);

        // Con las anclas guardadas y comparando la versión al guardar, como descartar una sugerencia de Visita: si el hilo se
        // reasigna entre medias, quien descarta puede haber perdido el acceso.
        var carga = await alcanceDatos.CargarActualDelMensajeAsync(
            conversaciones, origen.ConversacionId, origen.Id, NoEncontrada, cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo(carga.Error);

        var detalleSugerido = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (detalleSugerido is null)
            return Result.Fallo(NoEncontrada);

        detalleSugerido.Resolver(ResolucionSugerencia.Descartada, await currentUserService.ObtenerUsuarioActualIdAsync());
        conversaciones.ExigirMismaVersionAlGuardar(carga.Valor);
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
