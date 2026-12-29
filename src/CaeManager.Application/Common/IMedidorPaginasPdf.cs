using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>Ancho y alto en puntos, en el sistema de <c>XGraphics</c> con el que se estampa sobre la página.</summary>
public readonly record struct TamanoPaginaPdf(double AnchoPuntos, double AltoPuntos);

/// <summary>
/// Abre el PDF de una plantilla, en un proceso aparte, y devuelve el tamaño de cada página. Sirve también para comprobar que
/// se puede abrir antes de guardarlo: si no, <see cref="ErroresPlantillaPdf.ArchivoNoValido"/>, o
/// <see cref="ErroresPlantillaPdf.TiempoAgotado"/> si no dio tiempo.
/// </summary>
public interface IMedidorPaginasPdf
{
    Task<Result<IReadOnlyList<TamanoPaginaPdf>>> MedirAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default);
}

/// <summary>Los fallos al abrir el PDF de una plantilla.</summary>
public static class ErroresPlantillaPdf
{
    /// <summary>Está dañado o agota la memoria del proceso que lo abre. Repetirlo da lo mismo.</summary>
    public const string ArchivoNoValido = "Plantilla.ArchivoNoValido";

    /// <summary>Abrirlo pasó del tiempo máximo. Depende también de lo ocupado que esté el servidor: se puede volver a intentar.</summary>
    public const string TiempoAgotado = "Plantilla.TiempoAgotado";

    public const string CamposInexistentes = "Plantilla.CamposAcroFormInexistentes";

    public const string MensajeArchivoNoValido =
        "No hemos podido abrir el PDF de esta plantilla: está dañado o es demasiado complejo. Usa otro archivo.";

    public const string MensajeTiempoAgotado =
        "Abrir el PDF de esta plantilla ha tardado demasiado. Inténtalo de nuevo en unos minutos; si vuelve a pasar, usa otro archivo.";
}
