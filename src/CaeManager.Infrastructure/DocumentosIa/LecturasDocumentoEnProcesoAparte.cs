using CaeManager.Application.Common;
using CaeManager.Application.Trabajadores.Extraccion;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.HerramientasPdf;

namespace CaeManager.Infrastructure.DocumentosIa;

/// <summary><see cref="IExtractorTextoDigitalService"/> del proceso web: lee en el proceso aparte, con <see cref="PdfSharpExtractorTextoDigitalService"/>.</summary>
public sealed class ExtractorTextoDigitalEnProcesoAparte(LectorPdfEnProcesoAparte lector) : IExtractorTextoDigitalService
{
    public Task<Result<IReadOnlyList<string>>> ExtraerTextoPorPaginaAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default) =>
        lector.LeerAsync(contenidoPdf, ProtocoloProcesoHerramientasPdf.OperacionLeerTexto, ProtocoloLecturaPdf.MaximoBytesTexto,
            ProtocoloLecturaPdf.LeerTexto, "extraer el texto digital de un PDF", cancellationToken);
}

/// <summary>
/// <see cref="IClasificadorDocumentoService"/> del proceso web: una imagen suelta se reconoce por la extensión, sin abrirla,
/// y un PDF se clasifica en el proceso aparte, con <see cref="PdfSharpClasificadorDocumentoService"/>.
/// </summary>
public sealed class ClasificadorDocumentoEnProcesoAparte(LectorPdfEnProcesoAparte lector) : IClasificadorDocumentoService
{
    public Task<Result<ClasificacionDocumentoDto>> ClasificarAsync(
        byte[] contenido, string nombreArchivo, CancellationToken cancellationToken = default) =>
        ImagenSuelta.Clasificar(nombreArchivo) is { } imagen
            ? Task.FromResult(Result.Exito(imagen))
            : lector.LeerAsync(contenido, ProtocoloProcesoHerramientasPdf.OperacionClasificar, ProtocoloLecturaPdf.MaximoBytesClasificacion,
                ProtocoloLecturaPdf.LeerClasificacion, "clasificar un PDF", cancellationToken);
}

/// <summary>Una imagen suelta se reconoce por la extensión, sin abrirla.</summary>
internal static class ImagenSuelta
{
    private static readonly string[] Extensiones = [".jpg", ".jpeg", ".png", ".tif", ".tiff", ".heic", ".bmp", ".gif"];

    /// <returns><c>null</c> si no lo es y hay que mirar dentro.</returns>
    public static ClasificacionDocumentoDto? Clasificar(string nombreArchivo) =>
        Extensiones.Any(ext => nombreArchivo.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            ? new ClasificacionDocumentoDto(TipoContenidoDocumento.Imagen, TotalPaginas: 1, PaginasConTextoDigital: [false])
            : null;
}

/// <summary>
/// <see cref="IExtractorPalabrasPdf"/> del proceso web: lee en el proceso aparte, con <see cref="PdfPigExtractorPalabrasPdf"/>.
/// Lo usan la detección de Trabajadores y las sugerencias de Dividir PDF.
/// </summary>
public sealed class ExtractorPalabrasPdfEnProcesoAparte(LectorPdfEnProcesoAparte lector) : IExtractorPalabrasPdf
{
    public Task<Result<IReadOnlyList<PaginaPdf>>> ExtraerPalabrasAsync(byte[] contenidoPdf, long tamanoMaximoBytes, CancellationToken cancellationToken)
    {
        const string demasiadoGrande = "ExtractorPalabrasPdf.ArchivoDemasiadoGrande";
        return contenidoPdf.Length > tamanoMaximoBytes
            ? Task.FromResult(Result.Fallo<IReadOnlyList<PaginaPdf>>(Error.Crear(demasiadoGrande, ProtocoloLecturaPdf.MensajeDe(demasiadoGrande))))
            : lector.LeerAsync(contenidoPdf, ProtocoloProcesoHerramientasPdf.OperacionLeerPalabras, ProtocoloLecturaPdf.MaximoBytesPalabras,
                ProtocoloLecturaPdf.LeerPalabras, "leer las palabras de un PDF", cancellationToken);
    }
}
