using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Centros.Commands.EditarCentro;

[AreaDelEncargo("Centros")]
public record EditarCentroCommand(
    Guid Id,
    string Nombre,
    string? CodigoCentro,
    string? Direccion,
    string? Contacto,
    DateOnly? ContratoVigenteHasta,
    Guid Version = default) : ICommand;

public class EditarCentroCommandValidator : AbstractValidator<EditarCentroCommand>
{
    public EditarCentroCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();

        RuleFor(c => c.Nombre)
            .NotEmpty().WithMessage("El nombre es obligatorio.")
            .MaximumLength(Centro.LongitudMaximaNombre).WithMessage($"El nombre no puede superar {Centro.LongitudMaximaNombre} caracteres.");

        RuleFor(c => c.CodigoCentro).MaximumLength(Centro.LongitudMaximaCodigo);
        RuleFor(c => c.Direccion).MaximumLength(Centro.LongitudMaximaDireccion);
        RuleFor(c => c.Contacto).MaximumLength(Centro.LongitudMaximaContacto);
    }
}

/// <remarks>
/// El nombre de un Centro propio se compara y se guarda bajo el candado de Empresa propia, el mismo de su alta (ver
/// <see cref="CentroPropio"/>): el Centro y la cartera se releen después de esperarlo. Para los demás Centros no hay candado.
/// </remarks>
public class EditarCentroCommandHandler(
    ICentroRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    IEmpresasQueryContext empresasContext, ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<EditarCentroCommand, Result>
{
    public async Task<Result> Handle(EditarCentroCommand request, CancellationToken cancellationToken)
    {
        if (await ObtenerGestionableAsync(request.Id, cancellationToken) is not { } centro)
            return Result.Fallo(NoEncontrado);

        if (await CentroPropio.TitularAsync(empresasContext, centro, cancellationToken) is null)
            return await EditarAsync(request, centro, esPropio: false, cancellationToken);

        return await empresaPropia.SerializarAsync(async ct =>
        {
            invalidadorAlcance.Invalidar();
            return await ObtenerGestionableAsync(request.Id, ct) is { } actual
                ? await EditarAsync(request, actual, esPropio: true, ct)
                : Result.Fallo(NoEncontrado);
        }, cancellationToken);
    }

    private static Error NoEncontrado => Error.Crear("Centro.NoEncontrado", "No encontramos este centro.");

    // Alcance de gestión, no de lectura — ver IAlcanceDatosService.ObtenerCentroIdsParaGestionAsync.
    private async Task<Centro?> ObtenerGestionableAsync(Guid id, CancellationToken cancellationToken) =>
        await repositorio.ObtenerPorIdAsync(id, cancellationToken) is { } centro
        && await alcanceDatos.CentroParaGestionVisibleAsync(centro.Id, cancellationToken)
            ? centro
            : null;

    private async Task<Result> EditarAsync(
        EditarCentroCommand request, Centro centro, bool esPropio, CancellationToken cancellationToken)
    {
        if (ConcurrenciaOptimista.Verificar(centro, request.Version, "este centro") is { } conflicto)
            return Result.Fallo(conflicto);

        if (esPropio)
        {
            if (await CentroPropio.NombreOcupadoAsync(repositorio, centro, request.Nombre, cancellationToken))
                return Result.Fallo(CentroPropio.NombreDuplicado);
        }
        else if (await repositorio.ExisteConNombreEnClienteAsync(centro.ClienteId, request.Nombre, request.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Centro.NombreDuplicado", "Este Cliente ya tiene un centro con este nombre."));

        centro.Actualizar(request.Nombre, request.CodigoCentro, request.Direccion, request.Contacto, request.ContratoVigenteHasta);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
