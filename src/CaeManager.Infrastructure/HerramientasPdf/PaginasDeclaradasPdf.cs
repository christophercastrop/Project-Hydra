using PdfSharp.Pdf;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Cuántas páginas dice tener un PDF en la raíz de su árbol (<c>/Count</c>, ISO 32000-1, 7.7.3.2), para compararlas con las que
/// el lector encuentra: a un archivo dañado o cortado le pueden faltar, y PDFsharp entrega las que hay sin avisar. Cero si no
/// se declara. El lector de palabras hace lo mismo con PdfPig (<c>PdfPigExtractorPalabrasPdf</c>).
/// </summary>
internal static class PaginasDeclaradasPdf
{
    public static int Leer(PdfDocument documento) =>
        documento.Internals.Catalog.Elements.GetDictionary("/Pages")?.Elements.GetInteger("/Count") ?? 0;

    /// <summary>
    /// Si declara más páginas de las que se encuentran. Hay que contar <c>Pages</c>: hasta que se recorren, <c>PageCount</c>
    /// repite lo declarado.
    /// </summary>
    public static bool Faltan(PdfDocument documento)
    {
        var declaradas = Leer(documento);
        return documento.Pages.Count < declaradas;
    }
}
