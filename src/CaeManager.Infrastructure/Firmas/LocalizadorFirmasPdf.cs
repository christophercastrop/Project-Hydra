using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.HerramientasPdf;
using Microsoft.Extensions.Logging;
using PdfSharp.Pdf.IO;

namespace CaeManager.Infrastructure.Firmas;

/// <summary>Lo que hace falta de una firma para comprobarla sobre los bytes del PDF, sin el PDF abierto.</summary>
/// <param name="ContenidoCms"><c>null</c> si el rango o el /Contents no permiten comprobar la firma.</param>
public sealed record FirmaSituadaPdf(int[] ByteRange, byte[]? ContenidoCms, string SubFilter, AlcanceFirmaPdf Alcance);

/// <summary>Sitúa las firmas de un PDF. Es lo único de verificar una firma que pide abrirlo.</summary>
public interface ILocalizadorFirmasPdf
{
    Task<Result<IReadOnlyList<FirmaSituadaPdf>>> LocalizarAsync(byte[] contenidoPdf, CancellationToken cancellationToken);
}

/// <summary>El del proceso web: abre el PDF en el proceso aparte, con <see cref="PdfSharpLocalizadorFirmas"/>.</summary>
public sealed class LocalizadorFirmasPdfEnProcesoAparte(LectorPdfEnProcesoAparte lector) : ILocalizadorFirmasPdf
{
    public Task<Result<IReadOnlyList<FirmaSituadaPdf>>> LocalizarAsync(byte[] contenidoPdf, CancellationToken cancellationToken) =>
        lector.LeerAsync(contenidoPdf, ProtocoloProcesoHerramientasPdf.OperacionLocalizarFirmas, ProtocoloLecturaPdf.MaximoBytesFirmas,
            respuesta => ProtocoloLecturaPdf.LeerFirmas(respuesta, contenidoPdf.Length), "localizar las firmas de un PDF", cancellationToken);
}

/// <summary>El motor: abre el PDF con PDFsharp donde se le llame. Fuera de los tests, solo en el proceso aparte.</summary>
public sealed class PdfSharpLocalizadorFirmas(ILogger<PdfSharpLocalizadorFirmas> logger)
{
    /// <summary>
    /// REC-186: el PDF lo subió o renovó un Tenant, nunca lo genera TALVEG, y abrirlo paga el árbol de páginas completo.
    /// Mismo umbral que los demás lectores (ver <c>PdfSharpClasificadorDocumentoService</c>).
    /// </summary>
    private const int MaximoPaginasDocumento = ProtocoloLecturaPdf.MaximoPaginas;

    public Result<IReadOnlyList<FirmaSituadaPdf>> Localizar(byte[] contenidoPdf)
    {
        // Antes de abrir, y fuera del try/catch: el código distinto es la prueba de que el rechazo ocurrió aquí y no tras
        // un PdfReaderException capturado.
        if (LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(contenidoPdf) is { } paginasDeclaradas &&
            paginasDeclaradas > MaximoPaginasDocumento)
        {
            logger.LogWarning(
                "PDF rechazado antes de abrir para verificar firmas: declara {PaginasDeclaradas} páginas, por encima del máximo de {MaximoPaginas} ({Bytes} bytes).",
                paginasDeclaradas, MaximoPaginasDocumento, contenidoPdf.Length);

            return Fallo("VerificadorFirmaPdf.DemasiadasPaginas");
        }

        try
        {
            using var flujo = new MemoryStream(contenidoPdf);
            using var documento = PdfReader.Open(flujo, PdfDocumentOpenMode.Import);
            return Result.Exito<IReadOnlyList<FirmaSituadaPdf>>(VerificadorFirmaPdfService.LocalizarFirmas(contenidoPdf, documento)
                .Select(firma => new FirmaSituadaPdf(firma.ByteRange, firma.ContenidoCms, firma.SubFilter, firma.Alcance))
                .ToList());
        }
        catch (VerificadorFirmaPdfService.CamposDeFirmaSinRecorrerException)
        {
            // Las que sí se vieron no se entregan: quien las recibiera las tomaría por todas las del documento.
            logger.LogWarning("PDF rechazado al localizar sus firmas: su formulario pasa de los topes ({Bytes} bytes).", contenidoPdf.Length);
            return Fallo("VerificadorFirmaPdf.DemasiadosCampos");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogError("No se pudo leer el PDF para verificar firmas ({Bytes} bytes). {Diagnostico}", contenidoPdf.Length, DiagnosticoExcepcion.Describir(ex));
            return Fallo("VerificadorFirmaPdf.ArchivoInvalido");
        }
    }

    private static Result<IReadOnlyList<FirmaSituadaPdf>> Fallo(string codigo) =>
        Result.Fallo<IReadOnlyList<FirmaSituadaPdf>>(Error.Crear(codigo, ProtocoloLecturaPdf.MensajeDe(codigo)));
}
