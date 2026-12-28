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
/// Un nombre nuevo se compara y se guarda bajo el candado de Empresa propia, el mismo del alta, la restauración y las
/// importaciones de Centros (ver <see cref="CentroPropio"/>). El Centro y la cartera se leen después de esperarlo.
///
/// Si el nombre es el que el Centro ya tiene, ni se compara ni se espera el candado: quien ya tiene dos Centros iguales puede
/// corregir lo demás, y una importación en curso no retiene la edición. Lo decide la fila recién leída; si otra operación la
/// cambia antes de guardar, su versión ya no coincide y no se guarda nada.
/// </remarks>
public class EditarCentroCommandHandler(
    ICentroRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    IEmpresasQueryContext empresasContext, ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<EditarCentroCommand, Result>
{
    public async Task<Result> Handle(EditarCentroCommand request, CancellationToken cancellationToken)
    {
        invalidadorAlcance.Invalidar();
        if (await ObtenerGestionableAsync(request.Id, cancellationToken) is not { } actual)
            return Result.Fallo(NoEncontrado);
        if (CentroPropio.ConservaElNombre(actual, request.Nombre))
            return await EditarAsync(request, actual, cancellationToken);

        return await empresaPropia.SerializarConRecuperacionAsync(async ct =>
        {
            invalidadorAlcance.Invalidar();
            return await ObtenerGestionableAsync(request.Id, ct) is { } centro
                ? await EditarAsync(request, centro, ct)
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
        EditarCentroCommand request, Centro centro, CancellationToken cancellationToken)
    {
        if (ConcurrenciaOptimista.Verificar(centro, request.Version, "este centro") is { } conflicto)
            return Result.Fallo(conflicto);

        if (!CentroPropio.ConservaElNombre(centro, request.Nombre)
            && await CentroPropio.NombreOcupadoAsync(repositorio, centro, request.Nombre, cancellationToken))
            return Result.Fallo(await CentroPropio.TitularAsync(empresasContext, centro, cancellationToken) is null
                ? Error.Crear("Centro.NombreDuplicado", "Este Cliente ya tiene un centro con este nombre.")
                : CentroPropio.NombreDuplicado);

        centro.Actualizar(request.Nombre, request.CodigoCentro, request.Direccion, request.Contacto, request.ContratoVigenteHasta);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
