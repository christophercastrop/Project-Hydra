using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Configuracion.Commands.ActualizarEstadoAutomatizacion;

[AreaDelEncargo("Configuracion")]
public record ActualizarEstadoAutomatizacionCommand(string TrabajoId, bool Activo) : ICommand;

public class ActualizarEstadoAutomatizacionCommandValidator : AbstractValidator<ActualizarEstadoAutomatizacionCommand>
{
    public ActualizarEstadoAutomatizacionCommandValidator()
    {
        RuleFor(c => c.TrabajoId).NotEmpty();
    }
}

/// <summary>
/// Solo el Administrador (<see cref="AutoridadAjustesDelTenant"/>): apagar un trabajo lo apaga para todo el Tenant.
/// La guarda va antes que el catálogo, para no contestar distinto a quien no puede cambiar nada.
/// </summary>
public class ActualizarEstadoAutomatizacionCommandHandler(
    ICurrentUserService currentUserService,
    IEstadoAutomatizacionRepository repositorio,
    IUnitOfWork unitOfWork)
    : IRequestHandler<ActualizarEstadoAutomatizacionCommand, Result>
{
    public async Task<Result> Handle(ActualizarEstadoAutomatizacionCommand request, CancellationToken cancellationToken)
    {
        if (!await AutoridadAjustesDelTenant.PuedeEditarAsync(currentUserService))
            return Result.Fallo(AutoridadAjustesDelTenant.SoloAdministrador);

        var definicion = CatalogoAutomatizaciones.Trabajos.FirstOrDefault(t => t.Id == request.TrabajoId);
        if (definicion is null)
            return Result.Fallo(Error.Crear("Automatizacion.NoEncontrada", "No reconocemos este trabajo."));

        if (!definicion.Conmutable)
            return Result.Fallo(Error.Crear(
                "Automatizacion.NoConmutable", $"«{definicion.Nombre}» es global para todas las organizaciones y no se puede apagar por separado."));

        var estado = await repositorio.ObtenerPorTrabajoAsync(request.TrabajoId, cancellationToken);
        if (estado is null)
        {
            estado = new EstadoAutomatizacion(request.TrabajoId);
            repositorio.Agregar(estado);
        }

        estado.CambiarActivo(request.Activo);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
