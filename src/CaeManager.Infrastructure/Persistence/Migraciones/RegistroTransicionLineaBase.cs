using CaeManager.Application.Common;

namespace CaeManager.Infrastructure.Persistence.Migraciones;

/// <summary>
/// Texto del registro y de la alerta crítica cuando se aborta la transición de línea base (M9): recuentos,
/// Ids de migración y diagnóstico depurado, nunca el mensaje de la excepción.
/// </summary>
public static class RegistroTransicionLineaBase
{
    public const string MensajeAbortada =
        "Transición de línea base abortada: el historial de migraciones no coincide con los estados admitidos.";

    public static string ComponerAlerta(TransicionLineaBaseAbortadaException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var esperadas = TransicionLineaBaseCompactada.IdsHistoriaPrevia.Count;
        var diagnostico = DiagnosticoExcepcion.Describir(ex).TrimEnd();
        return $"{MensajeAbortada} Se esperaban {esperadas} migraciones previas, faltan {ex.Faltan.Count} y sobran {ex.Sobran.Count}."
            + $" Faltan: [{string.Join(", ", ex.Faltan)}]. Sobran: [{string.Join(", ", ex.Sobran)}]. Diagnostico={diagnostico}";
    }
}