using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Proyectos;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Proyectos.Commands.CerrarProyecto;

/// <summary>
/// Cierra a mano una obra o un evento y da de baja, en el mismo guardado, a todos sus técnicos activos con la fecha de
/// cierre (o su alta, si entraron después) y el motivo <see cref="MotivoBajaProyectoTecnico.CierreDelProyecto"/>
/// (decisión del 2026-12-25). Las bajas anteriores no se reescriben, y la Asignación del Trabajador al Centro no cambia.
///
/// <para>
/// La autoridad es la del Proyecto: alcanza a todos sus técnicos, también a los que quien cierra no tiene en su cartera,
/// porque un Proyecto cerrado no conserva técnicos activos. No se nombra a ninguno. <see cref="ReabrirProyecto.ReabrirProyectoCommand"/>
/// deshace estas bajas.
/// </para>
/// </summary>
[AreaDelEncargo("Proyectos")]
public record CerrarProyectoCommand(Guid Id, DateOnly FechaCierre, Guid Version = default) : ICommand;

public class CerrarProyectoCommandValidator : AbstractValidator<CerrarProyectoCommand>
{
    public CerrarProyectoCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
    }
}

public class CerrarProyectoCommandHandler(
    IProyectoRepository repositorio, IProyectoTecnicoRepository tecnicos, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork)
    : IRequestHandler<CerrarProyectoCommand, Result>
{
    public async Task<Result> Handle(CerrarProyectoCommand request, CancellationToken cancellationToken)
    {
        var proyecto = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (proyecto is null || !await ProyectoAutorizacion.VisibleAsync(proyecto.ClienteId, alcanceDatos, cancellationToken))
            return Result.Fallo(Error.Crear("Proyecto.NoEncontrado", "El proyecto no existe o no tienes acceso."));

        if (ConcurrenciaOptimista.Verificar(proyecto, request.Version, "este proyecto") is { } conflicto)
            return Result.Fallo(conflicto);

        if (!proyecto.EstaAbierto)
            return Result.Fallo(Error.Crear("Proyecto.YaCerrado", "Este proyecto ya está cerrado."));

        try
        {
            proyecto.Cerrar(request.FechaCierre);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(Error.Crear("Proyecto.FechaCierreInvalida", ex.Message));
        }

        foreach (var tecnico in await tecnicos.ObtenerActivosDeProyectoAsync(proyecto.Id, cancellationToken))
            tecnico.DarDeBajaPorCierre(request.FechaCierre, MotivoBajaProyectoTecnico.CierreDelProyecto);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
