using System.Globalization;
using System.Resources;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Documentos;

internal static class EdicionDocumento
{
    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Documentos.Recursos.ErroresDocumento", typeof(EdicionDocumento).Assembly);

    /// <summary>
    /// El error de una emisión posterior al día de negocio de hoy, o <c>null</c> si no lo es: la misma regla y el mismo
    /// texto que los validadores de Crear y Renovar, para los Commands cuya fecha no pasa por ellos.
    /// </summary>
    public static Error? EmisionFutura(DateOnly fechaEmision) =>
        fechaEmision > DiaDeNegocio.Hoy()
            ? Error.Crear("Documento.EmisionFutura", Textos.GetString("EmisionFutura")!)
            : null;

    /// <summary>
    /// El error de un Documento que vencería antes de emitirse, o <c>null</c> si las fechas son coherentes. Se comprueba
    /// con la vigencia ya resuelta, así que cubre la fecha escrita, la leída por la IA y la que ya tenía el Documento.
    /// </summary>
    public static Error? VencimientoAnteriorALaEmision(VigenciaDocumento vigencia, DateOnly fechaEmision) =>
        vigencia.FechaVencimiento is { } vencimiento && vencimiento < fechaEmision
            ? Error.Crear("Documento.VencimientoAnteriorALaEmision", string.Format(
                CultureInfo.CurrentCulture, Textos.GetString("VencimientoAnteriorALaEmision")!,
                vencimiento.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                fechaEmision.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)))
            : null;

    // La aceptación puede confirmarse mientras la edición espera el bloqueo del original.
    public static async Task<Error?> GuardarAsync(IUnitOfWork unidad, CancellationToken ct)
    {
        try
        {
            await unidad.SaveChangesAsync(ct);
            return null;
        }
        catch (DocumentoValidadoException)
        {
            return Error.Crear("Documento.EnUso", Textos.GetString("EnUso")!);
        }
    }
}
