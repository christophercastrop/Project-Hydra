using CaeManager.Web.Exportacion;

namespace CaeManager.Web.Reportes;

/// <summary>
/// Generador de PDF genérico para cualquier informe tabular de Reportes
/// (antes GeneradorPdfReporteDocumentos, específico de vigencia documental
/// — generalizado para servir también "Asignaciones activas"). El dibujo de
/// la tabla es el común de <see cref="PdfDeListado"/>, que comparte con el
/// resumen de permanencia. El volumen esperado (decenas/cientos de filas) no
/// justifica una librería de layout de tablas completa — ver
/// Project-Hydra-Negocio/tecnico/ARCHITECTURE.md sobre por qué no se usa
/// QuestPDF (licencia por ingresos de la empresa, no del software).
/// </summary>
public static class GeneradorPdfInforme
{
    public static byte[] Generar(
        string titulo, string subtitulo, string[] cabeceras, double[] anchoColumnas, IReadOnlyList<string[]> filas) =>
        PdfDeListado.Generar(titulo, subtitulo, cabeceras, anchoColumnas, filas,
            lineasPie: null, ajustarPrimeraColumnaYPie: false, ajustarTabla: true);
}
