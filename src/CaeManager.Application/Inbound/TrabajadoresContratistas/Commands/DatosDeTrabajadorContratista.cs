using CaeManager.Domain.Trabajadores;
using FluentValidation;

namespace CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;

/// <summary>Las reglas de forma que comparten el alta y la corrección. La base repite las suyas.</summary>
internal static class DatosDeTrabajadorContratista
{
    // El mismo tope que comprueban las funciones de la base.
    public const int MaximoDestinos = 100;

    public static DatosTrabajadorContratista Normalizar(string nombre, string apellidos, string dni, string? puesto) =>
        new(nombre.Trim(), apellidos.Trim(),
            CriterioDocumentoIdentidadTrabajador.Clasificar(dni).Normalizado ?? dni,
            string.IsNullOrWhiteSpace(puesto) ? null : puesto.Trim());

    public static void NombreDeTrabajadorContratista<T>(this IRuleBuilder<T, string> regla) =>
        regla.NotEmpty().WithMessage("El nombre es obligatorio.").MaximumLength(Trabajador.LongitudMaximaNombre);

    public static void ApellidosDeTrabajadorContratista<T>(this IRuleBuilder<T, string> regla) =>
        regla.NotEmpty().WithMessage("Los apellidos son obligatorios.").MaximumLength(Trabajador.LongitudMaximaApellidos);

    public static void DocumentoDeTrabajadorContratista<T>(this IRuleBuilder<T, string> regla) =>
        regla.NotEmpty().WithMessage("El documento de identidad es obligatorio.")
            .Custom((dni, contexto) =>
            {
                if (!string.IsNullOrWhiteSpace(dni)
                    && CriterioDocumentoIdentidadTrabajador.Clasificar(dni) is { EsValido: false, Error: { } error })
                    contexto.AddFailure(error);
            });

    public static void DestinosDeTrabajadorContratista<T>(this IRuleBuilder<T, IReadOnlyList<Guid>> regla) =>
        regla.NotNull()
            .Must(d => d is null || (d.Count <= MaximoDestinos && !d.Contains(Guid.Empty) && d.Distinct().Count() == d.Count))
            .WithMessage("Revisa los contratos elegidos.");
}