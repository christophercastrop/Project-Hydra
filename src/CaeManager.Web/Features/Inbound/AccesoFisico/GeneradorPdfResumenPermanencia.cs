using CaeManager.Web.Exportacion;

namespace CaeManager.Web.Features.Inbound.AccesoFisico;

/// <summary>
/// El PDF del resumen de permanencia: título, subtítulo, una tabla de columnas fijas que continúa en páginas nuevas y las
/// notas bajo la tabla. <see cref="PdfDeListado"/> mide los nombres y las notas con la misma fuente con la que los dibuja.
/// </summary>
public static class GeneradorPdfResumenPermanencia
{
    // Las notas (definiciones y filtros) van bajo la tabla: el PDF debe explicarse solo.
    public static byte[] Generar(
        string titulo, string subtitulo, string[] cabeceras, double[] anchoColumnas, IReadOnlyList<string[]> filas,
        IReadOnlyList<string>? notas = null) =>
        PdfDeListado.Generar(titulo, subtitulo, cabeceras, anchoColumnas, filas, notas, ajustarPrimeraColumnaYPie: true);
}
