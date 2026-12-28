using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>Ancho y alto en puntos, en el sistema de <c>XGraphics</c> con el que se estampa sobre la página.</summary>
public readonly record struct TamanoPaginaPdf(double AnchoPuntos, double AltoPuntos);

/// <summary>
/// Abre el PDF de una plantilla, en un proceso aparte, y devuelve el tamaño de cada página. Sirve también para comprobar que
/// se puede abrir antes de guardarlo: si no, <see cref="ErroresPlantillaPdf.ArchivoNoValido"/>.
/// </summary>
public interface IMedidorPaginasPdf
{
    Task<Result<IReadOnlyList<TamanoPaginaPdf>>> MedirAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default);
}

/// <summary>El fallo de una plantilla cuyo PDF no se puede abrir: está dañado o agota el proceso que lo abre. Repetirlo da lo mismo.</summary>
public static class ErroresPlantillaPdf
{
    public const string ArchivoNoValido = "Plantilla.ArchivoNoValido";

    public const string CamposInexistentes = "Plantilla.CamposAcroFormInexistentes";

    public const string MensajeArchivoNoValido =
        "No hemos podido abrir el PDF de esta plantilla: está dañado o es demasiado complejo. Usa otro archivo.";
}
