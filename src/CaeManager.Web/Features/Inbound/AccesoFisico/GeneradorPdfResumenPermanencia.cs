using CaeManager.Web.Reportes;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace CaeManager.Web.Features.Inbound.AccesoFisico;

/// <summary>
/// El PDF del resumen de permanencia: título, subtítulo y una tabla de columnas fijas que continúa en páginas nuevas.
/// Es propio de Inbound y no reutiliza <c>GeneradorPdfInforme</c> porque este vive en el módulo de Reportes (Outbound)
/// y Inbound -> Outbound es una lista cerrada (ADR-013 § 4.3); solo se lee la constante del nombre de la fuente, que el
/// compilador inserta en el sitio de uso y no crea dependencia. La fuente embebida la registra Program.cs.
/// </summary>
// shortcut: duplica el dibujado de tabla de GeneradorPdfInforme (no ajusta texto a varias líneas); unificarlo cuando el generador suba al Núcleo.
public static class GeneradorPdfResumenPermanencia
{
    private const double Margen = 40;
    private const double AltoFila = 20;

    // shortcut: parte las notas por palabras a 105 caracteres (A4 con 9 pt), sin medir el texto; medir con XGraphics si hay notas muy anchas.
    private static IEnumerable<string> Partir(string nota)
    {
        var linea = new System.Text.StringBuilder();
        foreach (var palabra in nota.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (linea.Length > 0 && linea.Length + 1 + palabra.Length > 105)
            {
                yield return linea.ToString();
                linea.Clear();
            }
            if (linea.Length > 0)
                linea.Append(' ');
            linea.Append(palabra);
        }
        if (linea.Length > 0)
            yield return linea.ToString();
    }

    public static byte[] Generar(
        string titulo, string subtitulo, string[] cabeceras, double[] anchoColumnas, IReadOnlyList<string[]> filas,
        IReadOnlyList<string>? notas = null)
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

        // Las notas (definiciones y filtros) van bajo la tabla: el PDF debe explicarse solo.
        y += 6;
        foreach (var linea in (notas ?? []).SelectMany(Partir))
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
