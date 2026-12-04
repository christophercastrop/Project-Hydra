namespace CaeManager.Application.Common;

/// <summary>
/// Ámbito de lote para <see cref="VentanaSaludOperativa"/>: mientras está abierto, las peticiones que una petición de lote envía
/// por MediatR (una fila de una importación masiva, por ejemplo) no cuentan en la ventana de salud. Las registra igual
/// <see cref="LoggingBehavior{TRequest,TResponse}"/> en el log, la traza y la métrica de duración; solo deja de contarlas en las
/// alertas por tasa, porque la petición que abrió el lote ya cuenta una vez, como cualquier otra, al terminar.
/// <para>
/// Motivo (IN-34, parte 2): cada fila de una importación es un alta enviada por el pipeline completo, y un rechazo de negocio por
/// fila (CIF de una Empresa que no se puede elegir, razón social repetida) es un <c>Result</c> fallido. Sin este ámbito, un fichero
/// con un 20 % de filas rechazadas dispararía la alerta crítica de tasa de error, que es para fallos del sistema. Una excepción
/// inesperada dentro del lote sube hasta la petición de lote y cuenta allí.
/// </para>
/// <para>
/// Mismo marco que <see cref="AmbitoPeticionInbound"/>: al liberar el resultado de <see cref="Abrir"/> el marco deja de valer
/// también para cualquier tarea que lo hubiera copiado, y se restaura el anterior. Solo lo abre código del servidor; ningún dato
/// de la petición lo decide.
/// </para>
/// </summary>
public static class AmbitoLoteDeSalud
{
    private static readonly AsyncLocal<Marco?> Actual = new();

    /// <summary>Si el flujo actual está dentro de un lote todavía abierto.</summary>
    public static bool Activo => Actual.Value is { Vigente: true };

    /// <summary>Abre el ámbito de lote hasta liberar el resultado.</summary>
    public static IDisposable Abrir()
    {
        var anterior = Actual.Value;
        var marco = new Marco();
        Actual.Value = marco;
        return new Cierre(marco, anterior);
    }

    private sealed class Marco
    {
        public bool Vigente { get; set; } = true;
    }

    private sealed class Cierre(Marco marco, Marco? anterior) : IDisposable
    {
        public void Dispose()
        {
            marco.Vigente = false;
            Actual.Value = anterior;
        }
    }
}
