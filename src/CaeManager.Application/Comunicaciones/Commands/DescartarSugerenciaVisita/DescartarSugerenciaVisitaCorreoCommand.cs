using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaVisita;

/// <summary>
/// El Gestor decide que la sugerencia no aplica (falso positivo, o ya se gestionó a mano) — la retira de la Bandeja sin crear ninguna Visita.
///
/// Asignación de Cartera: solo se descarta si quien mira alcanza la Conversación del mensaje que la
/// originó, el mismo criterio con el que <c>ObtenerConversacionPorIdQuery</c> la enseña junto al botón
/// «Descartar», y lo decide con lo guardado en la base, no con lo que el circuito tuviera cargado. Fuera de
/// alcance responde igual que una sugerencia que no existe, para no delatarla.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record DescartarSugerenciaVisitaCorreoCommand(Guid Id) : ICommand;

public class DescartarSugerenciaVisitaCorreoCommandHandler(
    ISugerenciaVisitaCorreoRepository repositorio, IComunicacionesQueryContext comunicacionesContext,
    IConversacionRepository conversaciones, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork)
    : IRequestHandler<DescartarSugerenciaVisitaCorreoCommand, Result>
{
    private static readonly Error NoEncontrada =
        Error.Crear("SugerenciaVisitaCorreo.NoEncontrada", "No encontramos esta sugerencia.");

    public async Task<Result> Handle(DescartarSugerenciaVisitaCorreoCommand request, CancellationToken cancellationToken)
    {
        var origen = await (
            from s in comunicacionesContext.SugerenciasVisitaCorreo
            join m in comunicacionesContext.Mensajes on s.MensajeId equals m.Id
            where s.Id == request.Id
            select new { m.Id, m.ConversacionId })
            .FirstOrDefaultAsync(cancellationToken);

        if (origen is null)
            return Result.Fallo(NoEncontrada);

        // Con las anclas guardadas: la Conversación que el circuito ya tenga cargada puede ser de antes de una reasignación. Si
        // cambia de aquí al guardado, quien descarta puede haber perdido el acceso: por eso se compara su versión.
        var carga = await alcanceDatos.CargarActualDelMensajeAsync(
            conversaciones, origen.ConversacionId, origen.Id, NoEncontrada, cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo(carga.Error);

        var sugerencia = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (sugerencia is null)
            return Result.Fallo(NoEncontrada);

        sugerencia.Resolver(ResolucionSugerencia.Descartada, await currentUserService.ObtenerUsuarioActualIdAsync());
        conversaciones.ExigirMismaVersionAlGuardar(carga.Valor);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
