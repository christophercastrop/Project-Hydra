using CaeManager.Web.Reportes;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace CaeManager.Web.Exportacion;

/// <summary>
/// El PDF de un listado: título y subtítulo en la primera página, una tabla de columnas fijas cuya cabecera se repite en
/// cada página nueva y, si las hay, líneas de pie en gris bajo la tabla. Es el único dibujo de tabla en PDF: lo usan los
/// informes de Reportes (<c>GeneradorPdfInforme</c>) y el resumen de permanencia (<c>GeneradorPdfResumenPermanencia</c>).
/// Vive en el Núcleo porque Inbound -> Outbound es una lista cerrada (ADR-013 § 4.3) y Reportes es Outbound; de Reportes
/// solo lee la constante del nombre de la fuente, que el compilador inserta en el sitio de uso y no crea dependencia. La
/// fuente embebida la registra Program.cs.
/// </summary>
// shortcut: no ajusta el texto de una celda a varias líneas; medirlo con XGraphics si aparecen celdas más anchas que su columna.
public static class PdfDeListado
{
    private const double Margen = 40;
    private const double AltoFila = 20;

    public static byte[] Generar(
        string titulo, string subtitulo, string[] cabeceras, double[] anchoColumnas, IReadOnlyList<string[]> filas,
        IEnumerable<string>? lineasPie = null)
    {
        using var documento = new PdfDocument();
        var fuenteTitulo = new XFont(EmbeddedFontResolver.NombreFuente, 16, XFontStyleEx.Bold);
        var fuenteSubtitulo = new XFont(EmbeddedFontResolver.NombreFuente, 9, XFontStyleEx.Regular);
        var fuenteCabecera = new XFont(EmbeddedFontResolver.NombreFuente, 9, XFontStyleEx.Bold);
        var fuenteCelda = new XFont(EmbeddedFontResolver.NombreFuente, 9, XFontStyleEx.Regular);

        PdfPage? pagina = null;
        XGraphics? graficos = null;
        double y = 0;

        void NuevaPagina(bool conTitulo)
        {
            graficos?.Dispose();
            pagina = documento.AddPage();
            graficos = XGraphics.FromPdfPage(pagina);
            y = Margen;
            if (conTitulo)
            {
                graficos.DrawString(titulo, fuenteTitulo, XBrushes.Black, new XPoint(Margen, y));
                y += 22;
                graficos.DrawString(subtitulo, fuenteSubtitulo, XBrushes.Gray, new XPoint(Margen, y));
                y += 20;
            }

            var x = Margen;
            for (var i = 0; i < cabeceras.Length; i++)
            {
                graficos.DrawString(cabeceras[i], fuenteCabecera, XBrushes.Black, new XPoint(x, y));
                x += anchoColumnas[i];
            }
            y += 4;
            graficos.DrawLine(XPens.Gray, Margen, y, pagina.Width.Point - Margen, y);
            y += AltoFila - 8;
        }

        NuevaPagina(conTitulo: true);
        foreach (var fila in filas)
        {
            if (y + AltoFila > pagina!.Height.Point - Margen)
                NuevaPagina(conTitulo: false);

            var x = Margen;
            for (var i = 0; i < fila.Length; i++)
            {
                graficos!.DrawString(fila[i], fuenteCelda, XBrushes.Black, new XPoint(x, y));
                x += anchoColumnas[i];
            }
            y += AltoFila;
        }

        y += 6;
        foreach (var linea in lineasPie ?? [])
        {
            if (y + AltoFila > pagina!.Height.Point - Margen)
                NuevaPagina(conTitulo: false);
            graficos!.DrawString(linea, fuenteSubtitulo, XBrushes.Gray, new XPoint(Margen, y));
            y += 12;
        }

        graficos?.Dispose();
        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }
}
