using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Vehiculos;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Vehiculos.Commands.EditarVehiculo;

[AreaDelEncargo("Vehiculos")]
public record EditarVehiculoCommand(
    Guid Id, string Nombre, string Modelo, string NumeroPlaca, Guid Version = default) : ICommand;

public class EditarVehiculoCommandValidator : AbstractValidator<EditarVehiculoCommand>
{
    public EditarVehiculoCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();

        RuleFor(c => c.Nombre)
            .NotEmpty().WithMessage("El nombre es obligatorio.")
            .MaximumLength(Vehiculo.LongitudMaximaNombre);

        RuleFor(c => c.Modelo)
            .NotEmpty().WithMessage("El modelo es obligatorio.")
            .MaximumLength(Vehiculo.LongitudMaximaModelo);

        RuleFor(c => c.NumeroPlaca)
            .NotEmpty().WithMessage("El número de placa es obligatorio.")
            .MaximumLength(Vehiculo.LongitudMaximaNumeroPlaca);
    }
}

public class EditarVehiculoCommandHandler(IVehiculoRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork)
    : IRequestHandler<EditarVehiculoCommand, Result>
{
    public async Task<Result> Handle(EditarVehiculoCommand request, CancellationToken cancellationToken)
    {
        var vehiculo = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (vehiculo is null || !await alcanceDatos.VehiculoVisibleAsync(vehiculo.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Vehiculo.NoEncontrado", "No encontramos este vehículo."));

        if (ConcurrenciaOptimista.Verificar(vehiculo, request.Version, "este vehículo") is { } conflicto)
            return Result.Fallo(conflicto);

        if (await MatriculaDuplicada.ComprobarAsync(
                repositorio, alcanceDatos, request.NumeroPlaca, request.Id, cancellationToken) is { } duplicada)
            return Result.Fallo(duplicada);

        vehiculo.Actualizar(request.Nombre, request.Modelo, request.NumeroPlaca);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (IdentidadDuplicadaException choque) when (choque.Identidad == IdentidadUnica.MatriculaVehiculo)
        {
            return Result.Fallo(await MatriculaDuplicada.TrasChoqueAsync(
                repositorio, alcanceDatos, request.NumeroPlaca, cancellationToken));
        }

        return Result.Exito();
    }
}
