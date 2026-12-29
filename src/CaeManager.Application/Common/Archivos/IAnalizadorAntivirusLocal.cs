namespace CaeManager.Application.Common.Archivos;

public enum ResultadoAntivirus
{
    Indisponible = 0,
    Deteccion,
    Limpio
}

/// <summary>
/// Motor local sin envío a terceros. Lee hasta el final para declarar limpio, sin cerrar ni retener el flujo.
/// El adaptador debe acotar el tiempo y dejar de leer antes de devolver el control, también al cancelar.
/// </summary>
public interface IAnalizadorAntivirusLocal
{
    Task<ResultadoAntivirus> AnalizarAsync(Stream contenido, CancellationToken cancellationToken);
}

/// <summary>Una caída permite reintentar. Una detección rechaza el contenido.</summary>
public sealed class AnalisisAntivirusException(ResultadoAntivirus resultado)
    : IOException(resultado == ResultadoAntivirus.Deteccion
        ? "El antivirus ha rechazado el archivo."
        : "No se pudo completar el análisis antivirus.")
{
    public ResultadoAntivirus Resultado { get; } = resultado;
}
