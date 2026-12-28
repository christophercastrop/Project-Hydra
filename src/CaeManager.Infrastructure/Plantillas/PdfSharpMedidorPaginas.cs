using CaeManager.Application.Common;
using PdfSharp.Pdf.IO;

namespace CaeManager.Infrastructure.Plantillas;

/// <summary>
/// El tamaño de cada página con PDFsharp, que es con lo que se estampa después: el de la imagen no sirve, porque el PNG no
/// lleva una resolución fiable y desplazaba los campos respecto al PDF. Solo corre en el proceso aparte.
/// </summary>
internal static class PdfSharpMedidorPaginas
{
    public static IReadOnlyList<TamanoPaginaPdf> Medir(byte[] contenidoPdf)
    {
        // El pre-escaneo evita abrir un PDF que ya dice pasarse; si se abstiene, decide el recuento de abajo.
        if (LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(contenidoPdf) > HerramientasPdf.ProtocoloLecturaPdf.MaximoPaginas)
            throw new InvalidDataException("El PDF de la plantilla declara demasiadas páginas.");

        using var flujo = new MemoryStream(contenidoPdf);
        using var documento = PdfReader.Open(flujo, PdfDocumentOpenMode.Import);
        if (documento.PageCount is < 1 or > HerramientasPdf.ProtocoloLecturaPdf.MaximoPaginas)
            throw new InvalidDataException("El PDF de la plantilla no tiene páginas o tiene demasiadas.");

        var paginas = new TamanoPaginaPdf[documento.PageCount];
        for (var i = 0; i < paginas.Length; i++)
            paginas[i] = new TamanoPaginaPdf(documento.Pages[i].Width.Point, documento.Pages[i].Height.Point);
        return paginas;
    }
}
