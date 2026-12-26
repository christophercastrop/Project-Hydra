using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Vehiculos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Vehiculos.Commands.CrearVehiculo;

/// <summary>
/// Un vehículo pertenece a una Empresa o a una Subcontrata, nunca ambas
/// (ver <see cref="Vehiculo.DeEmpresa"/>/<see cref="Vehiculo.DeSubcontrata"/>) —
/// exactamente uno de EmpresaId/SubcontrataId debe venir informado.
/// </summary>
[AreaDelEncargo("Vehiculos")]
public record CrearVehiculoCommand(
    Guid? EmpresaId,
    Guid? SubcontrataId,
    string Nombre,
    string Modelo,
    string NumeroPlaca) : ICommand<Guid>;

public class CrearVehiculoCommandValidator : AbstractValidator<CrearVehiculoCommand>
{
    public CrearVehiculoCommandValidator()
    {
        RuleFor(c => c)
            .Must(c => (c.EmpresaId is not null) ^ (c.SubcontrataId is not null))
            .WithMessage("Selecciona una empresa o una subcontrata (no ambas).");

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

public class CrearVehiculoCommandHandler(
    IVehiculoRepository repositorio, IEmpresasQueryContext empresasContext, IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork, ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<CrearVehiculoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearVehiculoCommand request, CancellationToken cancellationToken)
    {
        // Bajo el mismo candado que la baja de su Empresa (BajaDeEmpresa): la que se lee activa aquí sigue activa al confirmar.
        var vehiculoId = Guid.Empty;
        Result resultado;
        try
        {
            resultado = await empresaPropia.SerializarAsync(async ct =>
            {
                invalidadorAlcance.Invalidar();
                var alta = await CrearAsync(request, ct);
                if (alta.EsExitoso)
                    vehiculoId = alta.Valor;
                return alta;
            }, cancellationToken);
        }
        catch (IdentidadDuplicadaException choque) when (choque.Identidad == IdentidadUnica.MatriculaVehiculo)
        {
            // Fuera del candado: la transacción del alta ya está deshecha y se puede volver a consultar.
            return Result.Fallo<Guid>(await MatriculaDuplicada.TrasChoqueAsync(
                repositorio, alcanceDatos, request.NumeroPlaca, cancellationToken));
        }

        return resultado.EsExitoso ? Result.Exito(vehiculoId) : Result.Fallo<Guid>(resultado.Error);
    }

    private async Task<Result<Guid>> CrearAsync(CrearVehiculoCommand request, CancellationToken cancellationToken)
    {
        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md —, y
        // Asignación de Cartera: un Vehículo nuevo es una escritura sobre la Empresa o Subcontrata a la que
        // pertenece, así que fuera del alcance de gestión «no existe» (mismo criterio que CrearTrabajador).
        if (request.EmpresaId is { } empresaId
            && (!await empresasContext.Empresas.AnyAsync(e => e.Id == empresaId, cancellationToken)
                || !await alcanceDatos.EmpresaParaGestionVisibleAsync(empresaId, cancellationToken)))
            return Result.Fallo<Guid>(Error.Crear("Vehiculo.EmpresaNoEncontrada", "No encontramos esta empresa."));

        if (request.SubcontrataId is { } subcontrataId
            && (!await empresasContext.Empresas.AnyAsync(e => e.Id == subcontrataId, cancellationToken)
                || !await alcanceDatos.SubcontrataParaGestionVisibleAsync(subcontrataId, cancellationToken)))
            return Result.Fallo<Guid>(Error.Crear("Vehiculo.SubcontrataNoEncontrada", "No encontramos esta subcontrata."));

        if (await MatriculaDuplicada.ComprobarAsync(
                repositorio, alcanceDatos, request.NumeroPlaca, excluirId: null, cancellationToken) is { } duplicada)
            return Result.Fallo<Guid>(duplicada);

        var vehiculo = request.EmpresaId is not null
            ? Vehiculo.DeEmpresa(request.EmpresaId.Value, request.Nombre, request.Modelo, request.NumeroPlaca)
            : Vehiculo.DeSubcontrata(request.SubcontrataId!.Value, request.Nombre, request.Modelo, request.NumeroPlaca);

        repositorio.Agregar(vehiculo);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito(vehiculo.Id);
    }
}
