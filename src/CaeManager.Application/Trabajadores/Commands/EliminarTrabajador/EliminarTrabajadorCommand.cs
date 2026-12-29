using CaeManager.Application.Asignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Trabajadores;
using MediatR;

namespace CaeManager.Application.Trabajadores.Commands.EliminarTrabajador;

[AreaDelEncargo("Trabajadores")]
public record EliminarTrabajadorCommand(Guid Id) : ICommand;

public class EliminarTrabajadorCommandHandler(
    ITrabajadorRepository repositorio,
    IAsignacionRepository asignaciones,
    IBajaDeTecnicosDeTrabajador tecnicos,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService,
    ITransaccionDeComando transaccion, ICandadoTrabajador candado)
    : IRequestHandler<EliminarTrabajadorCommand, Result>
{
    public Task<Result> Handle(EliminarTrabajadorCommand request, CancellationToken cancellationToken) =>
        transaccion.EjecutarConcesionAsync(ct => EliminarAsync(request, ct), cancellationToken);

    private async Task<Result> EliminarAsync(EliminarTrabajadorCommand request, CancellationToken cancellationToken)
    {
        if (!await candado.TomarAsync([request.Id], cancellationToken))
            return Result.Fallo(ErroresGuardadoSimultaneo.OtroGuardadoEnCurso);

        var trabajador = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (trabajador is null || !await alcanceDatos.TrabajadorVisibleAsync(trabajador.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Trabajador.NoEncontrado", "No encontramos este trabajador."));

        // Auditoría Módulo 5, hallazgo crítico 7/9 — ver EliminarCentroCommand.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("Trabajador.SinIdentidad", "No se pudo confirmar tu identidad. Vuelve a iniciar sesión e inténtalo de nuevo."));

        trabajador.MarcarComoEliminado(usuarioId.Value);
        await CierreDeAsignaciones.PorTrabajadorEliminadoAsync(asignaciones, tecnicos, trabajador.Id, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
