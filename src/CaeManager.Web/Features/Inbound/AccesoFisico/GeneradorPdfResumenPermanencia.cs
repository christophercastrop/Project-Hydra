using CaeManager.Web.Exportacion;

namespace CaeManager.Web.Features.Inbound.AccesoFisico;

/// <summary>
/// El PDF del resumen de permanencia: título, subtítulo, una tabla de columnas fijas que continúa en páginas nuevas y las
/// notas bajo la tabla. El dibujo es el común de <see cref="PdfDeListado"/> (Núcleo), el mismo de los informes de Reportes;
/// aquí solo se parten las notas en líneas.
/// </summary>
public static class GeneradorPdfResumenPermanencia
{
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

    // Las notas (definiciones y filtros) van bajo la tabla: el PDF debe explicarse solo.
    public static byte[] Generar(
        string titulo, string subtitulo, string[] cabeceras, double[] anchoColumnas, IReadOnlyList<string[]> filas,
        IReadOnlyList<string>? notas = null) =>
        PdfDeListado.Generar(titulo, subtitulo, cabeceras, anchoColumnas, filas, (notas ?? []).SelectMany(Partir));
}
