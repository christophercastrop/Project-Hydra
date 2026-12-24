using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Puestos;
using FluentValidation;

namespace CaeManager.Application.Inbound.Puestos;

/// <summary>Lo que se escribe de un puesto propio, igual al crearlo que al editarlo.</summary>
/// <param name="CodigoCno">Ocupación CNO-11 a cuatro cifras; opcional.</param>
/// <param name="TipoDocumentoIds">Todos los documentos que se piden: al editar, el que falte deja de pedirse.</param>
public sealed record DatosPuesto(string Nombre, string? CodigoCno, IReadOnlyList<Guid> TipoDocumentoIds)
{
    public const int MaximoDocumentos = 100;

    internal async Task<(IReadOnlyList<TipoDocumento> Tipos, Error? Error)> CargarTiposAsync(
        ITipoDocumentoRepository tipos, CancellationToken cancellationToken)
    {
        var cargados = new List<TipoDocumento>();
        foreach (var id in TipoDocumentoIds.Distinct())
        {
            if (await tipos.ObtenerPorIdAsync(id, cancellationToken) is not { } tipo)
                return ([], PuestosErrores.TipoDocumentoNoEncontrado);
            cargados.Add(tipo);
        }

        return (cargados, null);
    }
}

public class DatosPuestoValidator : AbstractValidator<DatosPuesto>
{
    public DatosPuestoValidator()
    {
        RuleFor(d => d.Nombre).NotEmpty().WithMessage("El nombre es obligatorio.")
            .MaximumLength(PuestoClienteEmpresarial.LongitudMaximaNombre);
        RuleFor(d => d.CodigoCno).Must(PuestoClienteEmpresarial.EsCnoValido)
            .WithMessage("El código de ocupación (CNO-11) tiene cuatro cifras.");
        RuleFor(d => d.TipoDocumentoIds).NotNull()
            .Must(ids => ids is null || ids.Count <= DatosPuesto.MaximoDocumentos)
            .WithMessage($"Como mucho {DatosPuesto.MaximoDocumentos} documentos por puesto.");
    }
}
